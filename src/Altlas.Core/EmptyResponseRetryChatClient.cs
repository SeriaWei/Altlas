using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// Resends a request when the model answers the results of tool calls with nothing: no
/// text and no tool call. Such a reply ends the turn silently, so the identical request is
/// sent again after the same kind of backoff as a rate-limit retry, bounded by the same
/// retry limit. Each retry is reported as a <see cref="RetryInfo"/> with
/// <see cref="RetryReason.EmptyReply"/>, so the UI shows the same countdown. Requests whose
/// last message is not a tool result are passed through untouched.
/// </summary>
public sealed class EmptyResponseRetryChatClient : DelegatingChatClient
{
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;

    /// <summary>
    /// Optional callback invoked before each resend, carrying the delay about to be applied.
    /// May fire on a worker thread.
    /// </summary>
    public Action<RetryInfo>? OnRetry { get; set; }

    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="maxRetries">Maximum number of resends after the empty reply; 0 disables resending.</param>
    /// <param name="baseDelay">Initial backoff delay; doubles on each subsequent resend.</param>
    /// <param name="wait">Delay implementation; tests inject a no-op to avoid waiting.</param>
    public EmptyResponseRetryChatClient(
        IChatClient innerClient,
        int maxRetries = RetryingChatClient.DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        Func<TimeSpan, CancellationToken, Task>? wait = null)
        : base(innerClient)
    {
        if (maxRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries));

        _maxRetries = maxRetries;
        _baseDelay = baseDelay ?? RetryingChatClient.DefaultBaseDelay;
        _wait = wait ?? ((d, ct) => Task.Delay(d, ct));
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        // Materialise once so the same request can be sent again.
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        if (!FollowsToolResults(messageList))
            return await base.GetResponseAsync(messageList, options, ct).ConfigureAwait(false);

        for (var attempt = 0; ; attempt++)
        {
            var response = await base.GetResponseAsync(messageList, options, ct).ConfigureAwait(false);
            if (HasReply(response.Messages.SelectMany(m => m.Contents)))
                return response;

            if (attempt >= _maxRetries)
            {
                LogGaveUp(messageList.Count);
                return response;
            }

            await PrepareRetryAsync(attempt, messageList.Count, ct).ConfigureAwait(false);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        if (!FollowsToolResults(messageList))
        {
            await foreach (var update in base.GetStreamingResponseAsync(messageList, options, ct))
                yield return update;

            yield break;
        }

        for (var attempt = 0; ; attempt++)
        {
            // Updates are forwarded as they arrive; an empty stream only shows up at the end,
            // and it has nothing to show the user anyway.
            var hasReply = false;
            await foreach (var update in base.GetStreamingResponseAsync(messageList, options, ct))
            {
                hasReply |= HasReply(update.Contents);
                yield return update;
            }

            if (hasReply)
                yield break;

            if (attempt >= _maxRetries)
            {
                LogGaveUp(messageList.Count);
                yield break;
            }

            await PrepareRetryAsync(attempt, messageList.Count, ct).ConfigureAwait(false);
        }
    }

    /// <summary>True when the request is the continuation after tool calls ran.</summary>
    private static bool FollowsToolResults(IReadOnlyList<ChatMessage> messages) =>
        messages.Count > 0 && messages[^1].Role == ChatRole.Tool;

    /// <summary>A reply is any non-empty text or a tool call; reasoning alone does not count.</summary>
    private static bool HasReply(IEnumerable<AIContent> contents) =>
        contents.Any(c => c is FunctionCallContent || c is TextContent { Text.Length: > 0 });

    private async Task PrepareRetryAsync(int attempt, int messageCount, CancellationToken ct)
    {
        var delay = RetryingChatClient.Backoff(_baseDelay, attempt);
        var info = new RetryInfo(attempt + 1, _maxRetries, delay, null, RetryReason.EmptyReply);

        Log.Warning("model",
            $"Empty reply after tool results ({messageCount} message(s)): retry {info.Attempt}/{info.MaxRetries} in {delay.TotalSeconds:0.#}s");

        OnRetry?.Invoke(info);

        await _wait(delay, ct).ConfigureAwait(false);
    }

    private void LogGaveUp(int messageCount) =>
        Log.Warning("model",
            $"Empty reply after tool results ({messageCount} message(s)) persisted after {_maxRetries} retry(ies); accepting it");
}
