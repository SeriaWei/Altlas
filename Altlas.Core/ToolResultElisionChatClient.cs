using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Keeps a single model request inside the context window by replacing older tool
/// results with short placeholders. Tool output is the biggest source of accidental
/// context growth inside one turn, when the agent loop calls the model again before the
/// session-level compaction check gets a chance to run.
///
/// Only the copy sent to the provider is changed; the session keeps the full results.
/// The most recent results are never elided because the model is still reasoning about
/// them.
/// </summary>
public sealed class ToolResultElisionChatClient : DelegatingChatClient
{
    private const int KeepRecentResults = 6;
    private const int MinElideChars = 512;
    private const double BudgetRatio = 0.9;

    private readonly SessionManager _session;

    public ToolResultElisionChatClient(IChatClient innerClient, SessionManager session)
        : base(innerClient)
    {
        _session = session;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
        => base.GetResponseAsync(Elide(messages), options, ct);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var update in base
            .GetStreamingResponseAsync(Elide(messages), options, ct)
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>
    /// Returns a request-sized copy of the messages. When the request is over budget,
    /// the oldest tool results are replaced first, then progressively more recent ones;
    /// the newest results stay intact.
    /// </summary>
    internal List<ChatMessage> Elide(IEnumerable<ChatMessage> messages)
    {
        var list = messages as List<ChatMessage> ?? messages.ToList();

        var budget = (int)(_session.MaxContextTokens * BudgetRatio);
        if (budget <= 0 || SessionManager.EstimateTokens(list) <= budget)
            return list;

        var slots = new List<(int Message, int Content)>();
        for (var m = 0; m < list.Count; m++)
        {
            var contents = list[m].Contents;
            for (var c = 0; c < contents.Count; c++)
            {
                if (contents[c] is FunctionResultContent)
                    slots.Add((m, c));
            }
        }

        if (slots.Count <= 1)
            return list;

        var copy = list.ToList();
        var tokens = SessionManager.EstimateTokens(copy);
        var keep = KeepRecentResults;

        while (tokens > budget && slots.Count > 1)
        {
            var candidates = slots.Take(Math.Max(0, slots.Count - keep)).ToList();
            var elidedAny = false;

            foreach (var (m, c) in candidates)
            {
                if (tokens <= budget)
                    break;

                var content = (FunctionResultContent)copy[m].Contents[c];
                var text = content.Result?.ToString() ?? string.Empty;

                if (text.Length < MinElideChars ||
                    text.StartsWith("[earlier tool result elided", StringComparison.Ordinal))
                {
                    continue;
                }

                var contents = copy[m].Contents.ToList();
                contents[c] = new FunctionResultContent(
                    content.CallId,
                    $"[earlier tool result elided during context compaction; original {text.Length:N0} chars]");

                copy[m] = new ChatMessage(copy[m].Role, contents);
                tokens = SessionManager.EstimateTokens(copy);
                elidedAny = true;
            }

            if (!elidedAny || keep <= 1)
                break;

            // Still over budget: keep fewer recent results and elide the next oldest.
            keep = Math.Max(1, keep / 2);
        }

        return copy;
    }
}
