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
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, ct))
        {
            EmitReasoning(update);
            yield return update;
        }
    }

    private void EmitReasoningFromResponse(ChatResponse response)
    {
        if (_onThinking is null) return;

        if (response.AdditionalProperties is not null)
        {
            EmitFromProperties(response.AdditionalProperties);
        }

        foreach (var msg in response.Messages)
        {
            foreach (var content in msg.Contents)
            {
                if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                {
                    _onThinking?.Invoke(reasoning.Text);
                }
            }

            if (msg.AdditionalProperties is not null)
            {
                EmitFromProperties(msg.AdditionalProperties);
            }

            // Non-standard thinking fields (e.g. SenseNova's "reasoning") survive
            // deserialization in the raw response's JSON patch, but the M.E.AI
            // adapter only maps "reasoning_content" and drops the rest. Recover
            // them from the patch the adapter kept on RawRepresentation.
            if (msg.RawRepresentation is not null)
            {
                EmitFromRawPatch(msg.RawRepresentation, "message");
            }
        }
    }

    private void EmitReasoning(ChatResponseUpdate update)
    {
        if (_onThinking is null) return;

        if (update.Contents is not null)
        {
            foreach (var content in update.Contents)
            {
                if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                {
                    _onThinking?.Invoke(reasoning.Text);
                }
            }
        }

        if (update.AdditionalProperties is not null)
        {
            EmitFromProperties(update.AdditionalProperties);
        }

        if (update.RawRepresentation is not null)
        {
            EmitFromRawPatch(update.RawRepresentation, "delta");
        }
    }

    private void EmitFromProperties(System.Collections.Generic.IDictionary<string, object?> properties)
    {
        foreach (var prop in properties)
        {
            if (prop.Key.Contains("reasoning", StringComparison.OrdinalIgnoreCase) &&
                prop.Value is string s && !string.IsNullOrEmpty(s))
            {
                _onThinking?.Invoke(s);
            }
        }
    }

#pragma warning disable SCME0001 // System.ClientModel's JsonPatch is experimental.
    private void EmitFromRawPatch(object? rawRepresentation, string container)
    {
        switch (rawRepresentation)
        {
            case OpenAI.Chat.ChatCompletion completion:
                EmitFromPatch(completion.Patch, container);
                break;
            case OpenAI.Chat.StreamingChatCompletionUpdate update:
                EmitFromPatch(update.Patch, container);
                break;
        }
    }

    private void EmitFromPatch(JsonPatch patch, string container)
    {
        foreach (var field in _reasoningFields)
        {
            var path = System.Text.Encoding.UTF8.GetBytes($"$.choices[0].{container}.{field}");
            if (patch.TryGetValue(path, out string? text) && !string.IsNullOrEmpty(text))
            {
                _onThinking?.Invoke(text);
            }
        }
    }
#pragma warning restore SCME0001
}