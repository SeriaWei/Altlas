using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Wraps an IChatClient and surfaces reasoning/thinking content from both
/// streaming and non-streaming responses via a callback.
/// </summary>
public sealed class ThinkingRevealChatClient : DelegatingChatClient
{
    private readonly Action<string>? _onThinking;

    public ThinkingRevealChatClient(IChatClient innerClient, Action<string>? onThinking)
        : base(innerClient)
    {
        _onThinking = onThinking;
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
}
