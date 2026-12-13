using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Turns tool calls that a provider returned as text back into real
/// <see cref="FunctionCallContent"/> before the agent framework sees them.
/// <para>
/// This client sits directly above the provider client, below the function-invoking layer
/// that MAF puts inside <c>ChatClientAgent</c>. Calls recovered here therefore go through
/// the normal path: they are invoked, their results are added to the conversation, and the
/// loop continues instead of ending the turn with the markup on screen. See
/// <see cref="TextToolCallParser"/> for what is (and is not) recognized.
/// </para>
/// <para>
/// When the request offers no tools, or the text contains no markup naming one of them,
/// responses pass through untouched.
/// </para>
/// </summary>
public sealed class TextToolCallChatClient : DelegatingChatClient
{
    public TextToolCallChatClient(IChatClient innerClient)
        : base(innerClient)
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var response = await base.GetResponseAsync(messages, options, ct).ConfigureAwait(false);

        var tools = BuildToolLookup(options);
        if (tools.Count == 0)
            return response;

        for (var i = 0; i < response.Messages.Count; i++)
        {
            var replacement = Rewrite(response.Messages[i], tools);
            if (replacement is not null)
                response.Messages[i] = replacement;
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var tools = BuildToolLookup(options);
        if (tools.Count == 0)
        {
            await foreach (var update in base
                .GetStreamingResponseAsync(messages, options, ct)
                .ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        // Text is buffered only as far as it might still be part of a markup tag, so an
        // ordinary answer keeps streaming chunk by chunk.
        var pending = new StringBuilder();

        await foreach (var update in base
            .GetStreamingResponseAsync(messages, options, ct)
            .ConfigureAwait(false))
        {
            var contents = update.Contents ?? [];
            if (contents.Count == 0)
            {
                // Nothing to rewrite (e.g. an update that only carries a finish reason).
                yield return update;
                continue;
            }

            var others = new List<AIContent>(contents.Count);
            var sawText = false;

            foreach (var content in contents)
            {
                if (content is TextContent text && !string.IsNullOrEmpty(text.Text))
                {
                    pending.Append(text.Text);
                    sawText = true;
                }
                else
                {
                    others.Add(content);
                }
            }

            if (sawText)
            {
                var ready = Drain(pending, tools, final: false);
                if (ready.Count > 0)
                    yield return With(update, ready);
            }

            // Reasoning and structured tool calls keep their original order.
            if (others.Count > 0)
                yield return With(update, others);
        }

        if (pending.Length > 0)
        {
            var ready = Drain(pending, tools, final: true);
            if (ready.Count > 0)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = ready,
                };
            }
        }
    }

    /// <summary>
    /// Emits everything in <paramref name="pending"/> that is not (yet) part of a tool-call
    /// block. On the final pass, a block that never closed is emitted as plain text instead
    /// of being dropped.
    /// </summary>
    private static List<AIContent> Drain(
        StringBuilder pending,
        IReadOnlyDictionary<string, JsonElement> tools,
        bool final)
    {
        var output = new List<AIContent>();

        while (pending.Length > 0)
        {
            var text = pending.ToString();
            var parsed = TextToolCallParser.Parse(text, tools);

            if (parsed.Calls.Count > 0)
            {
                if (!string.IsNullOrEmpty(parsed.Text))
                    output.Add(new TextContent(parsed.Text));

                output.AddRange(parsed.Calls);
                pending.Remove(0, parsed.Consumed);
                continue;
            }

            // The wrapper's closing tag can arrive in its own chunk after the invocations
            // were already converted; it is never part of the answer.
            var dropped = TextToolCallParser.SkipLeadingCloseWrapper(text);
            if (dropped > 0)
            {
                pending.Remove(0, dropped);
                continue;
            }

            if (final)
            {
                output.Add(new TextContent(text));
                pending.Clear();
                break;
            }

            var safe = TextToolCallParser.SafeTextLength(text);
            if (safe <= 0)
                break;

            output.Add(new TextContent(text[..safe]));
            pending.Remove(0, safe);
        }

        return output;
    }

    /// <summary>
    /// Rewrites one assistant message. Returns null when the message has no text, no
    /// markup, or markup that could not be turned into a call for an offered tool.
    /// </summary>
    private static ChatMessage? Rewrite(
        ChatMessage message,
        IReadOnlyDictionary<string, JsonElement> tools)
    {
        if (message.Role != ChatRole.Assistant)
            return null;

        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        if (string.IsNullOrEmpty(text) || !TextToolCallParser.HasMarkup(text))
            return null;

        var parsed = TextToolCallParser.Parse(text, tools);
        if (parsed.Calls.Count == 0)
            return null;

        var contents = new List<AIContent>(message.Contents.Count + parsed.Calls.Count);
        if (!string.IsNullOrEmpty(parsed.Text))
            contents.Add(new TextContent(parsed.Text));

        foreach (var content in message.Contents)
        {
            if (content is not TextContent)
                contents.Add(content);
        }

        contents.AddRange(parsed.Calls);

        return new ChatMessage(ChatRole.Assistant, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties,
            RawRepresentation = message.RawRepresentation,
        };
    }

    private static ChatResponseUpdate With(ChatResponseUpdate update, List<AIContent> contents) =>
        new()
        {
            Role = update.Role,
            AuthorName = update.AuthorName,
            MessageId = update.MessageId,
            Contents = contents,
            CreatedAt = update.CreatedAt,
            FinishReason = update.FinishReason,
            AdditionalProperties = update.AdditionalProperties,
            RawRepresentation = update.RawRepresentation,
        };

    /// <summary>
    /// Tool name to JSON schema for the request. Only tools offered here can be recovered:
    /// a call the framework cannot execute would fail the run instead of ending it.
    /// </summary>
    private static Dictionary<string, JsonElement> BuildToolLookup(ChatOptions? options)
    {
        var lookup = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (options?.Tools is null)
            return lookup;

        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction function && !string.IsNullOrEmpty(function.Name))
                lookup[function.Name] = function.JsonSchema;
        }

        return lookup;
    }
}
