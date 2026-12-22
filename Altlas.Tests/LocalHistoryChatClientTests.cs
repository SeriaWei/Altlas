using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Verifies the Responses-API decorator strips the server-side conversation id from both
/// the non-streaming and streaming paths, so the agent keeps history local.
/// </summary>
public class LocalHistoryChatClientTests
{
    [Fact]
    public async Task GetResponseAsync_ClearsConversationId()
    {
        var client = new LocalHistoryChatClient(new ConversationIdChatClient());

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Null(response.ConversationId);
        Assert.Equal("ok", response.Text);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ClearsConversationIdOnEveryUpdate()
    {
        var client = new LocalHistoryChatClient(new ConversationIdChatClient());

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);

        Assert.NotEmpty(updates);
        Assert.All(updates, update => Assert.Null(update.ConversationId));
    }

    private sealed class ConversationIdChatClient : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("test");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ConversationId = "resp_123",
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok")
            {
                ConversationId = "resp_123",
            };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
