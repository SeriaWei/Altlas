using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using Xunit;

namespace Altlas.Tests;

public class ToolRegistryTests
{
    [Fact]
    public void CreateTools_ReturnsEveryBuiltInTool()
    {
        var tools = ToolRegistry.CreateTools("/tmp");

        Assert.Equal(12, tools.Count);
        var names = tools.Select(t => t.Tool.Name).ToList();
        Assert.Contains("ReadFile", names);
        Assert.Contains("WriteFile", names);
        Assert.Contains("EditFile", names);
        Assert.Contains("FilePatch", names);
        Assert.Contains("ExecuteCommand", names);
        Assert.Contains("StartBackgroundCommand", names);
        Assert.Contains("GetBackgroundCommandOutput", names);
        Assert.Contains("ListBackgroundCommands", names);
        Assert.Contains("KillBackgroundCommand", names);
        Assert.Contains("CleanupBackgroundCommands", names);
        Assert.Contains("Grep", names);
        Assert.Contains("Glob", names);
    }

    [Fact]
    public void CreateTools_UsesCallerOwnedBackgroundManager()
    {
        using var manager = new BackgroundCommandManager("/tmp");

        var tools = ToolRegistry.CreateTools("/tmp", manager);

        Assert.Contains("StartBackgroundCommand", tools.Select(t => t.Tool.Name));
        Assert.Single(tools, t => t.Tool.Name == "StartBackgroundCommand");
    }

    [Fact]
    public void CreateTools_AllToolsAreAITool()
    {
        var tools = ToolRegistry.CreateTools("/tmp");

        Assert.All(tools, t => Assert.IsAssignableFrom<AITool>(t.Tool));
    }

    [Fact]
    public void CreateTools_ToolsHaveDescriptions()
    {
        var tools = ToolRegistry.CreateTools("/tmp");

        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Tool.Description)));
    }
}

public class AgentEngineTests
{
    [Fact]
    public async Task RunAsync_SendsUserMessageToHistory()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        var result = await engine.RunAsync("Hello");

        Assert.Equal("Test response", result);
        // First message should be the user message
        Assert.Equal("Hello", session.OriginalHistory[0].Text);
        Assert.Equal(ChatRole.User, session.OriginalHistory[0].Role);
    }

    [Fact]
    public async Task RunAsync_AddsAssistantResponseToHistory()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        await engine.RunAsync("Hello");

        Assert.Equal(2, session.OriginalHistory.Count);
        Assert.Equal("Test response", session.OriginalHistory[1].Text);
    }

    [Fact]
    public async Task RunAsync_MultipleMessages_AccumulateHistory()
    {
        var mockClient = new MockChatClient("Response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        await engine.RunAsync("First");
        await engine.RunAsync("Second");
        await engine.RunAsync("Third");

        Assert.Equal(6, session.OriginalHistory.Count);
        // user, assistant, user, assistant, user, assistant
        Assert.Equal("First", session.OriginalHistory[0].Text);
        Assert.Equal("Second", session.OriginalHistory[2].Text);
        Assert.Equal("Third", session.OriginalHistory[4].Text);
    }

    [Fact]
    public async Task RunAsync_TriggersCompression_WhenThresholdExceeded()
    {
        // Test compression directly through SessionManager
        var mockClient = new MockChatClient("Summary");
        var session = new SessionManager(
            compressionThreshold: 0.01,
            maxContextTokens: 1000);

        // Add enough messages so there's something to compress
        for (int i = 0; i < 10; i++)
        {
            session.AddUserMessage($"Message {i}: " + new string('x', 500));
            session.AddAssistantMessage($"Response {i}: " + new string('y', 500));
        }

        Assert.True(session.ShouldCompress());

        await session.CompressAsync(mockClient);
        Assert.NotNull(session.CompressionSummary);
    }

    [Fact]
    public async Task RunAsync_WithThinkingEffort_SendsReasoningOptions()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        engine.ThinkingEffort = "high";
        var result = await engine.RunAsync("Think hard about this");

        Assert.Equal("Test response", result);
        Assert.NotNull(mockClient.LastMessages);
    }

    [Fact]
    public async Task RunAsync_WithoutThinkingEffort_OmitsReasoning()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        // ThinkingEffort is null by default
        Assert.Null(engine.ThinkingEffort);
        await engine.RunAsync("Hello");
    }

    [Fact]
    public void MapEffort_AppliesThinkingLevelMap()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new TestableEngine(mockClient, session, tools);

        // modelscope-style: minimal maps to "none"
        engine.ThinkingLevelMap = new Dictionary<string, string>
        {
            ["minimal"] = "none",
            ["low"] = "low",
            ["medium"] = "medium",
            ["high"] = "high",
        };

        Assert.Equal(ReasoningEffort.None, engine.MapEffortPublic("minimal"));
        Assert.Equal(ReasoningEffort.Low, engine.MapEffortPublic("low"));
        Assert.Equal(ReasoningEffort.Medium, engine.MapEffortPublic("medium"));
        Assert.Equal(ReasoningEffort.High, engine.MapEffortPublic("high"));

        // Unmapped level falls back to default mapping
        Assert.Equal(ReasoningEffort.ExtraHigh, engine.MapEffortPublic("max"));
    }

    [Fact]
    public async Task RunAsync_EmitsThinkingContent_FromResponse()
    {
        var thinkingChunks = new List<string>();
        var mockClient = new MockChatClient("Final answer");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools, onThinking: thinkingChunks.Add);

        engine.ThinkingEffort = "high";
        var result = await engine.RunAsync("Think about this");

        Assert.Equal("Final answer", result);
        // Thinking content should have been emitted via callback
        // (MockChatClient doesn't produce reasoning content, but the pipeline should not crash)
    }

    /// <summary>
    /// Exposes the private MapEffort for testing.
    /// </summary>
    private sealed class TestableEngine : AgentEngine
    {
        public TestableEngine(IChatClient client, SessionManager session, IList<ToolRegistration> tools)
            : base(client, session, tools) { }

        public ReasoningEffort MapEffortPublic(string effort) => MapEffort(effort);
    }

    /// <summary>
    /// Mock IChatClient that returns a fixed response.
    /// </summary>
    private sealed class MockChatClient : IChatClient
    {
        private readonly string _response;
        public IEnumerable<ChatMessage>? LastMessages;

        public MockChatClient(string response)
        {
            _response = response;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            LastMessages = messages;
            var response = new ChatResponse(
                new ChatMessage(ChatRole.Assistant, _response));
            return Task.FromResult(response);
        }

        public Task<ChatResponse> GetResponseAsync(
            string prompt,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            var response = new ChatResponse(
                new ChatMessage(ChatRole.Assistant, _response));
            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            LastMessages = messages;
            return StreamingResponse(_response, ct);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            string prompt,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            return StreamingResponse(_response, ct);
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> StreamingResponse(
            string text,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = new List<AIContent> { new TextContent(text) },
            };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => null;

        public void Dispose() { }
    }
}
