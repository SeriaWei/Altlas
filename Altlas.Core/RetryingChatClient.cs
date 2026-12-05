using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Wraps an <see cref="IChatClient"/> and retries requests that fail with HTTP 429
/// (Too Many Requests). Retries use exponential backoff and honour a Retry-After
/// header when the provider supplies one.
/// </summary>
public sealed class RetryingChatClient : DelegatingChatClient
{
    /// <summary>Number of retries performed after the initial attempt.</summary>
    public const int DefaultMaxRetries = 3;

    /// <summary>Delay before the first retry. Later retries double this value.</summary>
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(2);

    private const int TooManyRequests = 429;

    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>
    /// Optional callback invoked before each retry with the 1-based retry number
    /// and the delay that is about to be applied.
    /// </summary>
    public Action<int, TimeSpan>? OnRetry { get; set; }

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
        OnRetry?.Invoke(attempt + 1, delay);
        await _delay(delay, ct).ConfigureAwait(false);
    }

    private TimeSpan GetDelay(int attempt, Exception ex)
    {
        if (GetRetryAfter(ex) is { } retryAfter)
            return retryAfter;

        // Exponential backoff: baseDelay * 2^attempt, capped at five minutes.
        var ticks = _baseDelay.Ticks * Math.Pow(2, attempt);
        return TimeSpan.FromTicks((long)Math.Min(ticks, TimeSpan.FromMinutes(5).Ticks));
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
