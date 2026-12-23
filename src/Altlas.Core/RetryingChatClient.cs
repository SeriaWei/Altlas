using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>What caused a retry; decides the wording of its notice.</summary>
public enum RetryReason
{
    /// <summary>The provider answered HTTP 429.</summary>
    RateLimited,

    /// <summary>The model answered the results of tool calls with no text and no tool call.</summary>
    EmptyReply,
}

/// <summary>
/// Details of one retry, handed to the UI right before the delay elapses so the user sees
/// what is happening instead of a silent pause. Rate-limit and empty-reply retries share
/// this shape, so both show the same countdown.
/// </summary>
/// <param name="Attempt">1-based retry number (1 = first retry after the failed request).</param>
/// <param name="MaxRetries">Total retries configured for this kind of retry.</param>
/// <param name="Delay">How long the client will wait before the next attempt.</param>
/// <param name="Detail">Provider message behind the 429, when one could be extracted.</param>
/// <param name="Reason">What triggered the retry.</param>
public sealed record RetryInfo(
    int Attempt,
    int MaxRetries,
    TimeSpan Delay,
    string? Detail,
    RetryReason Reason = RetryReason.RateLimited)
{
    /// <summary>
    /// One-line status shown by both front ends, e.g.
    /// "Rate limited (HTTP 429) — retry 2/5 in 10s: quota_exceeded_error: 8".
    /// The countdown ticks whole seconds, so no decimal point is ever shown.
    /// </summary>
    /// <param name="remaining">
    /// Seconds still to wait; pass a shrinking value to render a live countdown
    /// ("... in 4s" redrawn every tick) instead of the static wait.
    /// </param>
    public string ToNotice(TimeSpan? remaining = null)
    {
        var seconds = remaining is { } left && left > TimeSpan.Zero
            ? Math.Ceiling(left.TotalSeconds)
            : Delay.TotalSeconds;

        var shown = seconds >= 10
            ? seconds.ToString("0", CultureInfo.InvariantCulture)
            : seconds.ToString("0.#", CultureInfo.InvariantCulture);

        if (Reason == RetryReason.EmptyReply)
            return $"Empty reply after tool results \u2014 retry {Attempt}/{MaxRetries} in {shown}s";

        var notice = $"Rate limited (HTTP 429) \u2014 retry {Attempt}/{MaxRetries} in {shown}s";
        return string.IsNullOrWhiteSpace(Detail) ? notice : $"{notice}: {Detail}";
    }
}

/// <summary>
/// Wraps an <see cref="IChatClient"/> and retries requests that fail with HTTP 429
/// (Too Many Requests). Retries use exponential backoff and honour a Retry-After
/// header when the provider supplies one.
/// </summary>
public sealed class RetryingChatClient : DelegatingChatClient
{
    /// <summary>Number of retries performed after the initial attempt.</summary>
    public const int DefaultMaxRetries = 5;

    /// <summary>Delay before the first retry. Later retries double this value.</summary>
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound for any single wait, so a large Retry-After cannot stall a turn.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    private const int TooManyRequests = 429;

    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>
    /// Optional callback invoked before each retry, carrying the retry number, the
    /// configured limit, the delay about to be applied, and the provider's message.
    /// May fire on a worker thread.
    /// </summary>
    public Action<RetryInfo>? OnRetry { get; set; }

    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="maxRetries">Maximum number of retries after the initial attempt.</param>
    /// <param name="baseDelay">Initial backoff delay; doubles on each subsequent retry.</param>
    /// <param name="delay">
    /// Delay implementation. Defaults to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>;
    /// tests can inject a no-op to avoid waiting.
    /// </param>
    public RetryingChatClient(
        IChatClient innerClient,
        int maxRetries = DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        : base(innerClient)
    {
        if (maxRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries));

        _maxRetries = maxRetries;
        _baseDelay = baseDelay ?? DefaultBaseDelay;
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        // Materialise once so a lazy enumerable can be re-sent after a retry.
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await base.GetResponseAsync(messageList, options, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ShouldRetry(attempt, ex, ct))
            {
                await DelayBeforeRetryAsync(attempt, ex, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The provider rejected the request outright. Without this the only trace
                // would be wherever the caller happens to catch it.
                Log.Error("model",
                    $"Request failed ({messageList.Count} message(s)): {ex.GetType().Name}",
                    ex);
                throw;
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        // A 429 is normally reported before the first update arrives. Once content
        // has been streamed we cannot replay the request without duplicating output,
        // so retries are only allowed while nothing has been emitted.
        var emitted = false;

        for (var attempt = 0; ; attempt++)
        {
            Exception? failure = null;
            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;

            try
            {
                enumerator = base.GetStreamingResponseAsync(messageList, options, ct)
                    .GetAsyncEnumerator(ct);
            }
            catch (Exception ex) when (ShouldRetry(attempt, ex, ct) && !emitted)
            {
                failure = ex;
            }

            if (failure is null)
            {
                try
                {
                    while (true)
                    {
                        ChatResponseUpdate update;

                        try
                        {
                            if (!await enumerator!.MoveNextAsync().ConfigureAwait(false))
                                yield break;

                            update = enumerator.Current;
                        }
                        catch (Exception ex) when (ShouldRetry(attempt, ex, ct) && !emitted)
                        {
                            failure = ex;
                            break;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // A streaming failure can arrive after part of the answer was
                            // emitted, so record how far it got: that is what tells a provider
                            // rejecting the request apart from one that killed a long answer.
                            Log.Error("model",
                                $"Streaming request failed ({messageList.Count} message(s), " +
                                $"{(emitted ? "part of the answer already streamed" : "nothing streamed yet")}): " +
                                $"{ex.GetType().Name}",
                                ex);
                            throw;
                        }

                        emitted = true;
                        yield return update;
                    }
                }
                finally
                {
                    if (enumerator is not null)
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }

            await DelayBeforeRetryAsync(attempt, failure!, ct).ConfigureAwait(false);
        }
    }

    private bool ShouldRetry(int attempt, Exception ex, CancellationToken ct) =>
        attempt < _maxRetries
        && !ct.IsCancellationRequested
        && IsRateLimited(ex);

    private async Task DelayBeforeRetryAsync(int attempt, Exception ex, CancellationToken ct)
    {
        var delay = GetDelay(attempt, ex);
        var info = new RetryInfo(attempt + 1, _maxRetries, delay, Summarize(ex));

        // A 429 storm is the single most common reason a run stalls, so the provider's own
        // message and the backoff being applied are always recorded.
        Log.Warning("model",
            "Rate limited (HTTP 429): retry {0}/{1} in {2:0.#}s | {3}",
            info.Attempt.ToString(),
            info.MaxRetries.ToString(),
            delay.TotalSeconds,
            info.Detail ?? ex.Message);

        OnRetry?.Invoke(info);

        await _delay(delay, ct).ConfigureAwait(false);
    }

    private TimeSpan GetDelay(int attempt, Exception ex)
    {
        var delay = GetRetryAfter(ex) is { } retryAfter
            ? retryAfter
            : Backoff(_baseDelay, attempt);

        // Neither a provider-supplied Retry-After nor our own backoff may outrun MaxDelay.
        return delay > MaxDelay ? MaxDelay : delay;
    }

    /// <summary>
    /// Exponential backoff: <paramref name="baseDelay"/> doubled per attempt, capped at
    /// <see cref="MaxDelay"/>. Shared with the empty-reply retry so both wait the same way.
    /// </summary>
    internal static TimeSpan Backoff(TimeSpan baseDelay, int attempt)
    {
        var ticks = baseDelay.Ticks * Math.Pow(2, attempt);
        return TimeSpan.FromTicks((long)Math.Min(ticks, MaxDelay.Ticks));
    }

    /// <summary>
    /// Best one-line explanation of the failure: the provider's own error from the
    /// response body when it has one, otherwise the exception message. Collapsed to a
    /// single line and capped in length, e.g. "quota_exceeded_error: 8".
    /// </summary>
    private static string? Summarize(Exception ex)
    {
        var detail = GetProviderError(ex) ?? ex.Message;
        if (string.IsNullOrWhiteSpace(detail))
            return null;

        // Providers may embed newlines or a full JSON body; collapse it to a single line.
        var line = string.Join(' ', detail
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Trim();

        if (line.Length == 0)
            return null;

        const int maxLength = 160;
        return line.Length <= maxLength ? line : line[..maxLength] + "\u2026";
    }

    /// <summary>
    /// Reads <c>error.message</c> (falling back to <c>error.code</c>/<c>error.type</c>)
    /// out of a 429 response body, which is where OpenAI-compatible providers put the
    /// reason for the rejection.
    /// </summary>
    private static string? GetProviderError(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is not ClientResultException clientException)
                continue;

            try
            {
                var content = clientException.GetRawResponse()?.Content;
                if (content is null)
                    continue;

                using var document = JsonDocument.Parse(content.ToString());
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("error", out var error)
                    || error.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var field in new[] { "message", "code", "type" })
                {
                    if (error.TryGetProperty(field, out var value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                    {
                        return value.GetString();
                    }
                }
            }
            catch (Exception)
            {
                // Not JSON, or the body was not buffered: fall back to the exception message.
            }
        }

        return null;
    }

    /// <summary>Returns true when the exception (or anything it wraps) is an HTTP 429.</summary>
    internal static bool IsRateLimited(Exception? ex)
    {
        if (ex is null)
            return false;

        if (ex is ClientResultException clientException)
            return clientException.Status == TooManyRequests;

        if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
            return true;

        if (ex is AggregateException aggregate)
            return aggregate.InnerExceptions.Any(IsRateLimited);

        return IsRateLimited(ex.InnerException);
    }

    /// <summary>Reads a Retry-After header from a 429 response when one is available.</summary>
    internal static TimeSpan? GetRetryAfter(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is not ClientResultException clientException)
                continue;

            var response = clientException.GetRawResponse();
            if (response is null || !response.Headers.TryGetValue("Retry-After", out var value))
                continue;

            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                && seconds > 0)
            {
                return TimeSpan.FromSeconds(seconds);
            }

            if (DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var retryAt))
            {
                var delta = retryAt - DateTimeOffset.UtcNow;
                if (delta > TimeSpan.Zero)
                    return delta;
            }
        }

        return null;
    }
}
