using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Drops the server-side conversation id that Responses-API providers return.
/// </summary>
/// <remarks>
/// The agent keeps chat history locally through a <c>ChatHistoryProvider</c>. Agent Framework
/// rejects a response that also carries a <see cref="ChatResponse.ConversationId"/>, because
/// that id means the server is managing history. Clearing it here keeps history local.
/// </remarks>
public sealed class LocalHistoryChatClient : DelegatingChatClient
{
    public LocalHistoryChatClient(IChatClient innerClient)
        : base(innerClient)
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var response = await base.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
        response.ConversationId = null;
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var update in base
            .GetStreamingResponseAsync(messages, options, ct)
            .ConfigureAwait(false))
        {
            update.ConversationId = null;
            yield return update;
        }
    }
}
