using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

public class ToolResultElisionTests
{
    [Fact]
    public async Task ElidesOldToolResults_ButKeepsTheNewest()
    {
        var session = new SessionManager(maxContextTokens: 400);
        var inner = new CapturingChatClient();
        var client = new ToolResultElisionChatClient(inner, session);

        var messages = new List<ChatMessage>();
        for (var i = 0; i < 8; i++)
        {
            messages.Add(new ChatMessage(
                ChatRole.Tool,
                new AIContent[] { new FunctionResultContent($"c{i}", new string('x', 1_000)) }));
        }

        await client.GetResponseAsync(messages);

        var sent = inner.LastMessages!;
        var results = sent
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>()
            .ToList();

        Assert.Equal(8, results.Count);
        Assert.Contains(results, r => r.Result?.ToString()?.Contains("elided") == true);
        Assert.Equal(new string('x', 1_000), results[^1].Result?.ToString());

        // The session's copy (the caller's list) must keep the full result.
        var original = (FunctionResultContent)messages[0].Contents[0];
        Assert.Equal(new string('x', 1_000), original.Result?.ToString());
    }

    [Fact]
    public async Task DoesNotTouchMessages_WhenUnderBudget()
    {
        var session = new SessionManager(maxContextTokens: 100_000);
        var inner = new CapturingChatClient();
        var client = new ToolResultElisionChatClient(inner, session);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, new AIContent[] { new FunctionResultContent("c1", "small result") }),
        };

        await client.GetResponseAsync(messages);

        Assert.Same(messages, inner.LastMessages);
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public IEnumerable<ChatMessage>? LastMessages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            LastMessages = messages;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
