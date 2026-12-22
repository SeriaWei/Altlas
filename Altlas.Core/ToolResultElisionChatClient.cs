using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Altlas.Core.TokenCounting;

namespace Altlas.Core;

/// <summary>
/// Last-resort deterministic guard that keeps a single model request inside the context
/// window. It runs on every request, after the async summarization layer, and replaces
/// old tool results with short placeholders; if that is not enough it also truncates
/// large text, reasoning and tool-call arguments, and finally drops oldest messages.
/// This is what guarantees a hard ceiling when the summarizer is unavailable, slow,
/// returns an unusable summary, or the turn grows faster than compaction can keep up.
///
/// Only the copy sent to the provider is changed; the session keeps the full results.
/// The most recent tool results are preferred for retention, but even the newest result
/// is truncated if it alone is larger than the remaining budget.
/// </summary>
public sealed class ToolResultElisionChatClient : DelegatingChatClient
{
    private const int KeepRecentResults = 6;
    private const int MinElideChars = 512;
    private const double BudgetRatio = 0.9;
    private const string ElidedMarker = "[earlier tool result elided during context compaction";

    private readonly SessionManager _session;

    public ToolResultElisionChatClient(IChatClient innerClient, SessionManager session)
        : base(innerClient)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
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
    /// Returns a request-sized copy of the messages. The budget includes the fixed
    /// per-request overhead (instructions and tool schemas), which the old check ignored.
    /// </summary>
    internal List<ChatMessage> Elide(IEnumerable<ChatMessage> messages)
    {
        var list = messages as List<ChatMessage> ?? messages.ToList();
        var maxContext = _session.MaxContextTokens;
        if (maxContext <= 0)
            return list;

        var hardBudget = (int)(maxContext * BudgetRatio);
        if (hardBudget <= 0)
            return list;

        var counter = _session.TokenCounter;
        var calibration = counter.Calibration;
        if (calibration <= 0)
            calibration = 1.0;

        // Work in raw units so per-message rounding cannot accumulate across edits. The
        // fixed overhead is stored as a calibrated count, so convert it back to raw too.
        var rawBudget = (int)(hardBudget / calibration);
        var overheadRaw = (int)Math.Ceiling(_session.FixedOverheadTokens / calibration);
        rawBudget = Math.Max(1, rawBudget - overheadRaw);

        var raw = counter.CountRawMessages(list);
        if (raw <= rawBudget)
            return list;

        var copy = list.ToList();
        ElideToolResults(copy, rawBudget, ref raw, counter);
        if (raw <= rawBudget)
            return copy;

        ShrinkContentsToFit(copy, rawBudget, ref raw, counter);
        if (raw <= rawBudget)
            return copy;

        DropOldestMessages(copy, rawBudget, ref raw, counter);
        return copy;
    }

    private static void ElideToolResults(
        List<ChatMessage> copy,
        int rawBudget,
        ref int raw,
        ITokenCounter counter)
    {
        var slots = new List<(int Message, int Content)>();
        for (var m = 0; m < copy.Count; m++)
        {
            var contents = copy[m].Contents;
            for (var c = 0; c < contents.Count; c++)
            {
                if (contents[c] is FunctionResultContent)
                    slots.Add((m, c));
            }
        }

        if (slots.Count == 0)
            return;

        var keep = KeepRecentResults;

        while (raw > rawBudget)
        {
            var candidates = slots.Take(Math.Max(0, slots.Count - keep)).ToList();

            foreach (var (m, c) in candidates)
            {
                if (raw <= rawBudget)
                    break;

                if (c >= copy[m].Contents.Count)
                    continue;

                if (copy[m].Contents[c] is not FunctionResultContent content)
                    continue;

                var text = content.Result?.ToString() ?? string.Empty;
                if (text.Length < MinElideChars ||
                    text.StartsWith(ElidedMarker, StringComparison.Ordinal))
                {
                    continue;
                }

                ReplaceContent(
                    copy,
                    m,
                    c,
                    new FunctionResultContent(
                        content.CallId,
                        $"{ElidedMarker}; original {text.Length:N0} chars]"),
                    ref raw,
                    counter);
            }

            if (raw <= rawBudget || keep <= 1)
                break;

            // Whether or not a candidate was large enough, shrink the protected window
            // so the next pass can reach more recent results, down to the newest one.
            keep = Math.Max(1, keep / 2);
        }
    }

    /// <summary>
    /// Shrinks the largest remaining content pieces until the request fits. Oldest
    /// messages and tool payloads are trimmed before recent answers and the final turn.
    /// </summary>
    private static void ShrinkContentsToFit(
        List<ChatMessage> copy,
        int rawBudget,
        ref int raw,
        ITokenCounter counter)
    {
        while (raw > rawBudget)
        {
            if (!TryFindShrinkTarget(copy, counter, out var messageIndex, out var contentIndex,
                    out var content, out var contentTokens))
            {
                break;
            }

            var excess = raw - rawBudget;
            var targetTokens = Math.Max(1, contentTokens - Math.Max(1, excess));

            // Always make meaningful progress even when only a few tokens are over.
            if (targetTokens >= contentTokens)
                targetTokens = Math.Max(1, contentTokens / 2);

            var replacement = TruncateContent(content, targetTokens, contentTokens);
            if (replacement is null)
                break;

            var before = raw;
            ReplaceContent(copy, messageIndex, contentIndex, replacement, ref raw, counter);
            if (raw >= before)
                break; // Defensive: never spin on a content type that cannot shrink.
        }
    }

    private static bool TryFindShrinkTarget(
        List<ChatMessage> copy,
        ITokenCounter counter,
        out int messageIndex,
        out int contentIndex,
        out AIContent content,
        out int contentTokens)
    {
        const int minShrinkTokens = 12;

        // Priority order: old tool results first, then tool-call arguments and reasoning,
        // then text. Within a priority the oldest message is shrunk first, preserving the
        // freshest context.
        foreach (var wanted in new[] { ContentKind.ToolResult, ContentKind.ToolCall, ContentKind.Text })
        {
            for (var m = 0; m < copy.Count; m++)
            {
                var contents = copy[m].Contents;
                for (var c = 0; c < contents.Count; c++)
                {
                    var candidate = contents[c];
                    if (KindOf(candidate) != wanted)
                        continue;

                    if (candidate is FunctionCallContent call && IsTruncatedCall(call))
                        continue;

                    var tokens = RawContentTokens(counter, candidate);
                    if (tokens < minShrinkTokens)
                        continue;

                    messageIndex = m;
                    contentIndex = c;
                    content = candidate;
                    contentTokens = tokens;
                    return true;
                }
            }
        }

        messageIndex = -1;
        contentIndex = -1;
        content = null!;
        contentTokens = 0;
        return false;
    }

    private static AIContent? TruncateContent(AIContent content, int targetTokens, int currentTokens)
    {
        switch (content)
        {
            case FunctionResultContent result:
            {
                var text = result.Result?.ToString() ?? string.Empty;
                var maxChars = TargetChars(text.Length, targetTokens, currentTokens);
                return new FunctionResultContent(
                    result.CallId, TruncateToChars(text, maxChars, "tool result"));
            }

            case FunctionCallContent call:
            {
                return new FunctionCallContent(
                    call.CallId,
                    call.Name,
                    new Dictionary<string, object?>
                    {
                        ["_truncated"] = "[arguments omitted]",
                    });
            }

            case TextContent text:
            {
                var value = text.Text ?? string.Empty;
                var maxChars = TargetChars(value.Length, targetTokens, currentTokens);
                return new TextContent(TruncateToChars(value, maxChars, "text"));
            }

            case TextReasoningContent reasoning:
            {
                var value = reasoning.Text ?? string.Empty;
                var maxChars = TargetChars(value.Length, targetTokens, currentTokens);
                return new TextReasoningContent(TruncateToChars(value, maxChars, "reasoning"));
            }

            case DataContent:
                return new TextContent("[binary content omitted during context compaction]");

            default:
                return null;
        }
    }

    private static int TargetChars(int currentChars, int targetTokens, int currentTokens)
    {
        if (currentTokens <= 0 || currentChars <= 0)
            return 0;

        var ratio = currentChars / (double)currentTokens;
        return Math.Max(0, (int)(targetTokens * ratio));
    }

    private static string TruncateToChars(string text, int maxChars, string label)
    {
        if (text.Length <= maxChars)
            return text;

        if (maxChars <= 0)
            return string.Empty;

        var marker = $"\n...[{label} truncated {text.Length:N0} chars]...\n";
        if (maxChars <= marker.Length + 16)
            return text[..Math.Min(text.Length, maxChars)];

        var keep = maxChars - marker.Length;
        var head = keep * 2 / 3;
        var tail = keep - head;
        return string.Concat(text.AsSpan(0, head), marker, text.AsSpan(text.Length - tail));
    }

    private static void DropOldestMessages(
        List<ChatMessage> copy,
        int rawBudget,
        ref int raw,
        ITokenCounter counter)
    {
        while (raw > rawBudget && copy.Count > 0)
        {
            var dropCount = 1;

            if (copy[0].Role == ChatRole.Assistant &&
                copy[0].Contents.Any(c => c is FunctionCallContent))
            {
                // Drop the call together with its results so no orphaned result remains.
                while (dropCount < copy.Count && copy[dropCount].Role == ChatRole.Tool)
                    dropCount++;
            }
            else if (copy[0].Role == ChatRole.Tool)
            {
                while (dropCount < copy.Count && copy[dropCount].Role == ChatRole.Tool)
                    dropCount++;
            }

            var removed = 0;
            for (var i = 0; i < dropCount; i++)
                removed += counter.CountRawMessage(copy[i]);

            copy.RemoveRange(0, dropCount);
            raw -= removed;
            if (copy.Count == 0)
                raw = 0;
        }
    }

    private static void ReplaceContent(
        List<ChatMessage> messages,
        int messageIndex,
        int contentIndex,
        AIContent replacement,
        ref int raw,
        ITokenCounter counter)
    {
        var message = messages[messageIndex];
        var before = counter.CountRawMessage(message);
        var contents = message.Contents.ToList();
        contents[contentIndex] = replacement;
        messages[messageIndex] = new ChatMessage(message.Role, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties,
            RawRepresentation = message.RawRepresentation,
        };
        raw += counter.CountRawMessage(messages[messageIndex]) - before;
    }

    private enum ContentKind
    {
        ToolResult,
        ToolCall,
        Text,
    }

    private static ContentKind? KindOf(AIContent content) => content switch
    {
        FunctionResultContent => ContentKind.ToolResult,
        FunctionCallContent => ContentKind.ToolCall,
        TextContent or TextReasoningContent => ContentKind.Text,
        _ => null,
    };

    private static bool IsTruncatedCall(FunctionCallContent call)
        => call.Arguments is { Count: 1 } arguments
            && arguments.ContainsKey("_truncated");

    private static int RawContentTokens(ITokenCounter counter, AIContent content)
    {
        // Count through the shared message walk so the number matches what the token
        // counter actually bills. Subtract the per-message framing (4) so ranking compares
        // content cost rather than identical framing noise.
        var message = new ChatMessage(ChatRole.Assistant, [content]);
        return Math.Max(0, counter.CountRawMessage(message) - 4);
    }
}
