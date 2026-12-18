using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Wraps an IChatClient and surfaces reasoning/thinking content from both
/// streaming and non-streaming responses via a callback.
/// </summary>
public sealed class ThinkingRevealChatClient : DelegatingChatClient
{
    /// <summary>
    /// Thinking field names understood out of the box, beyond OpenAI's
    /// "reasoning_content" (which the Microsoft.Extensions.AI OpenAI adapter maps
    /// natively). Some OpenAI-compatible endpoints use a different name - SenseNova,
    /// for example, returns thinking text as "reasoning" - and the adapter drops
    /// those fields silently. This client recovers them from the raw response.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultReasoningFields =
        new[] { "reasoning", "thinking" };

    private readonly Action<string>? _onThinking;
    private readonly IReadOnlyList<string> _reasoningFields;

    public ThinkingRevealChatClient(IChatClient innerClient, Action<string>? onThinking)
        : this(innerClient, onThinking, extraReasoningFields: null)
    {
    }

    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="onThinking">Callback invoked with each thinking chunk.</param>
    /// <param name="extraReasoningFields">
    /// Additional response field names that carry thinking text on this endpoint,
    /// combined with <see cref="DefaultReasoningFields"/>. Use for providers whose
    /// field name is not covered by the defaults.
    /// </param>
    public ThinkingRevealChatClient(
        IChatClient innerClient,
        Action<string>? onThinking,
        IEnumerable<string>? extraReasoningFields)
        : base(innerClient)
    {
        _onThinking = onThinking;
        _reasoningFields = extraReasoningFields is null
            ? DefaultReasoningFields
            : DefaultReasoningFields
                .Concat(extraReasoningFields.Where(f => !string.IsNullOrWhiteSpace(f)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var response = await base.GetResponseAsync(messages, options, ct);
        EmitReasoningFromResponse(response);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Reasoning belongs before the answer. Some providers leak the tail of the
        // reasoning (often just its final punctuation) after the first answer chunk;
        // forwarding that would reopen a tiny thinking block in the middle of the answer
        // and split the persisted transcript. Track the phase per model response: a new
        // call (for example the next step after a tool result) starts thinking fresh.
        var answerStarted = false;

        await foreach (var update in base.GetStreamingResponseAsync(messages, options, ct))
        {
            if (!answerStarted)
                EmitReasoning(update);

            if (StartsAnswer(update))
                answerStarted = true;

            yield return update;
        }
    }

    private static bool StartsAnswer(ChatResponseUpdate update)
    {
        if (update.Contents is null)
            return false;

        foreach (var content in update.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                case FunctionCallContent:
                    return true;
            }
        }

        return false;
    }

    private void EmitReasoningFromResponse(ChatResponse response)
    {
        if (_onThinking is null) return;

        // The same text can be reachable through several routes (a mapped
        // TextReasoningContent and the raw field it came from). Report each distinct
        // text once per response so the UI never shows a thinking block twice.
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        if (response.AdditionalProperties is not null)
        {
            EmitFromProperties(response.AdditionalProperties, emitted);
        }

        foreach (var msg in response.Messages)
        {
            foreach (var content in msg.Contents)
            {
                if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                {
                    Emit(reasoning.Text, emitted);
                }
            }

            if (msg.AdditionalProperties is not null)
            {
                EmitFromProperties(msg.AdditionalProperties, emitted);
            }

            // Non-standard thinking fields (e.g. SenseNova's "reasoning") survive
            // deserialization in the raw response's JSON patch, but the M.E.AI
            // adapter only maps "reasoning_content" and drops the rest. Recover
            // them from the patch the adapter kept on RawRepresentation.
            if (msg.RawRepresentation is not null)
            {
                EmitFromRawPatch(msg.RawRepresentation, "message", emitted);
            }
        }
    }

    private void EmitReasoning(ChatResponseUpdate update)
    {
        if (_onThinking is null) return;

        var emitted = new HashSet<string>(StringComparer.Ordinal);

        if (update.Contents is not null)
        {
            foreach (var content in update.Contents)
            {
                if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                {
                    Emit(reasoning.Text, emitted);
                }
            }
        }

        if (update.AdditionalProperties is not null)
        {
            EmitFromProperties(update.AdditionalProperties, emitted);
        }

        if (update.RawRepresentation is not null)
        {
            EmitFromRawPatch(update.RawRepresentation, "delta", emitted);
        }
    }

    /// <summary>Reports a thinking chunk unless the same chunk was already reported.</summary>
    private void Emit(string text, HashSet<string> emitted)
    {
        if (emitted.Add(text))
            _onThinking?.Invoke(text);
    }

    private void EmitFromProperties(
        System.Collections.Generic.IDictionary<string, object?> properties,
        HashSet<string> emitted)
    {
        foreach (var prop in properties)
        {
            if (prop.Key.Contains("reasoning", StringComparison.OrdinalIgnoreCase) &&
                prop.Value is string s && !string.IsNullOrEmpty(s))
            {
                Emit(s, emitted);
            }
        }
    }

#pragma warning disable SCME0001 // System.ClientModel's JsonPatch is experimental.
    private void EmitFromRawPatch(object? rawRepresentation, string container, HashSet<string> emitted)
    {
        switch (rawRepresentation)
        {
            case OpenAI.Chat.ChatCompletion completion:
                EmitFromPatch(completion.Patch, container, emitted);
                break;
            case OpenAI.Chat.StreamingChatCompletionUpdate update:
                EmitFromPatch(update.Patch, container, emitted);
                break;
        }
    }

    private void EmitFromPatch(JsonPatch patch, string container, HashSet<string> emitted)
    {
        foreach (var field in _reasoningFields)
        {
            var path = System.Text.Encoding.UTF8.GetBytes($"$.choices[0].{container}.{field}");
            if (patch.TryGetValue(path, out string? text) && !string.IsNullOrEmpty(text))
            {
                Emit(text, emitted);
            }
        }
    }
#pragma warning restore SCME0001
}