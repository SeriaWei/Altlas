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
    public void IncrementalRawCount_MatchesFullRecount()
    {
        // Elide updates its running total from raw per-message deltas instead of
        // recounting the whole list (a full BPE pass per elided result is quadratic).
        // That optimisation is only safe if the deltas add up exactly.
        var session = new SessionManager(maxContextTokens: 400);
        var counter = session.TokenCounter;

        var messages = new List<ChatMessage>();
        for (var i = 0; i < 8; i++)
        {
            messages.Add(new ChatMessage(
                ChatRole.Tool,
                new AIContent[] { new FunctionResultContent($"c{i}", new string('x', 1_000)) }));
        }

        var incremental = counter.CountRawMessages(messages);
        foreach (var message in messages.ToList())
        {
            var index = messages.IndexOf(message);
            var before = counter.CountRawMessage(messages[index]);
            messages[index] = new ChatMessage(
                message.Role,
                new AIContent[]
                {
                    new FunctionResultContent(
                        ((FunctionResultContent)message.Contents[0]).CallId,
                        "[earlier tool result elided during context compaction; original 1,000 chars]"),
                });

            incremental += counter.CountRawMessage(messages[index]) - before;
        }

        Assert.Equal(counter.CountRawMessages(messages), incremental);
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
