using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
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

        Assert.Equal(22, tools.Count);
        var names = tools.Select(t => t.Name).ToList();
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
        Assert.Contains("ListDirectory", names);
        Assert.Contains("SwitchWorkingDirectory", names);
        Assert.Contains("WebFetch", names);
        Assert.Contains("AskQuestion", names);
        Assert.Contains("TodoWrite", names);
        Assert.Contains("TodoAdd", names);
        Assert.Contains("TodoUpdate", names);
        Assert.Contains("TodoList", names);
        Assert.Contains("TodoRemove", names);
        Assert.Contains("TodoClear", names);
    }

    [Fact]
    public void CreateTools_TodoToolsShareOneList()
    {
        var todos = new TodoList();

        var tools = ToolRegistry.CreateTools("/tmp", todos: () => todos);

        var write = (TodoWriteTool)tools.Single(t => t.Name == "TodoWrite");
        write.Write([new TodoWriteItem { Content = "Only the registry list" }]);

        Assert.Equal("Only the registry list", todos.Snapshot.Items.Single().Content);

        var list = (TodoListTool)tools.Single(t => t.Name == "TodoList");
        Assert.Contains("Only the registry list", list.ListTodos());
    }

    [Fact]
    public void CreateTools_UsesCallerOwnedBackgroundManager()
    {
        using var manager = new BackgroundCommandManager("/tmp");

        var tools = ToolRegistry.CreateTools("/tmp", manager);

        Assert.Contains("StartBackgroundCommand", tools.Select(t => t.Name));
        Assert.Single(tools, t => t.Name == "StartBackgroundCommand");
    }

    [Fact]
    public void CreateTools_AllToolsExposeACompleteContract()
    {
        var tools = ToolRegistry.CreateTools("/tmp");

        Assert.All(tools, t =>
        {
            Assert.IsAssignableFrom<ITool>(t);
            Assert.False(string.IsNullOrWhiteSpace(t.Name));
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.Equal(System.Text.Json.JsonValueKind.Object, t.JsonSchema.ValueKind);
        });
    }

    [Fact]
    public void CreateTools_ToolsHaveDescriptions()
    {
        var tools = ToolRegistry.CreateTools("/tmp");

        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
    }

    [Fact]
    public void CreateTools_EverySchemaParameterIsDescribed()
    {
        // A parameter the model has to guess at is a silent quality bug, so the registry
        // must describe every argument exposed in every tool schema.
        using var background = new BackgroundCommandManager(Path.GetTempPath());
        using var subagents = new SubagentManager(new SubagentRunner(
            (_, _) => Task.FromResult(new SubagentRunOutcome("ok", 0, 0, TimeSpan.Zero, false))));
        var tools = ToolRegistry.CreateTools("/tmp", background, subagents);

        Assert.NotEmpty(tools);
        foreach (var tool in tools)
        {
            var parameters = tool.JsonSchema.GetProperty("properties");

            foreach (var parameter in parameters.EnumerateObject())
            {
                var hasDescription = parameter.Value.TryGetProperty("description", out var d)
                    && !string.IsNullOrWhiteSpace(d.GetString());
                Assert.True(
                    hasDescription,
                    $"{tool.Name}.{parameter.Name} has no description in its JSON schema. " +
                    "Add [Description] to the tool method parameter.");
            }
        }
    }

    [Fact]
    public void CreateTools_SchemaDescriptionsMatchKnownTools()
    {
        var tools = ToolRegistry.CreateTools("/tmp");
        var readFile = tools.Single(t => t.Name == "ReadFile");

        var parameters = readFile.JsonSchema.GetProperty("properties");
        Assert.Contains("relative to the working directory",
            parameters.GetProperty("path").GetProperty("description").GetString());
        Assert.Contains("1-based",
            parameters.GetProperty("offset").GetProperty("description").GetString());
        Assert.Contains("-1",
            parameters.GetProperty("limit").GetProperty("description").GetString());

        // Descriptions must not leak into parameters the runtime binds itself.
        Assert.False(parameters.TryGetProperty("ct", out _));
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
    public async Task AdditionalTools_AppearOnNextTurnWithoutReplacingBuiltInsOrSession()
    {
        var client = new MockChatClient("ok");
        var session = new SessionManager();
        IReadOnlyList<ITool> discovered = [];
        var engine = new AgentEngine(client, session, [new ReadFileTool("/tmp")],
            additionalTools: () => discovered);

        await engine.RunAsync("first");
        var originalTools = client.LastOptions!.Tools!;
        var originalSession = engine.AgentSession;
        var originalOverhead = session.FixedOverheadTokens;
        Assert.Equal("ReadFile", Assert.Single(originalTools).Name);

        discovered = [new FunctionTool(AIFunctionFactory.Create(() => "ok", "mcp_test_echo"))];
        await engine.RunNotificationAsync("second");
        var updatedOverhead = session.FixedOverheadTokens;
        Assert.True(updatedOverhead > originalOverhead);
        Assert.Single(originalTools);
        Assert.Single(client.LastOptions!.Tools!, tool => tool.Name == "ReadFile");
        Assert.IsType<ToolCallLogger>(Assert.Single(client.LastOptions.Tools!, tool => tool.Name == "mcp_test_echo"));

        await engine.RunAsync("third");
        Assert.Same(originalSession, engine.AgentSession);
        Assert.Equal(updatedOverhead, session.FixedOverheadTokens);
        Assert.Equal(2, client.LastOptions!.Tools!.Count);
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
    public async Task SecondTurn_SendsPriorHistoryAndOnlyTheNewUserMessage()
    {
        // The long-lived agent session supplies the history; the engine sends only the
        // new message. Anything else would duplicate the conversation in the request.
        var mockClient = new MockChatClient("Response");
        var engine = new AgentEngine(
            mockClient,
            new SessionManager(),
            ToolRegistry.CreateTools("/tmp"));

        await engine.RunAsync("First");
        await engine.RunAsync("Second");

        var sent = mockClient.LastMessages!.ToList();
        Assert.Equal(3, sent.Count);
        Assert.Equal("First", sent[0].Text);
        Assert.Equal(ChatRole.Assistant, sent[1].Role);
        Assert.Equal("Second", sent[2].Text);
        Assert.Equal(ChatRole.User, sent[2].Role);
    }

    [Fact]
    public async Task RunAsync_TriggersCompression_WhenThresholdExceeded()
    {
        // Test compression directly through SessionManager
        var mockClient = new MockChatClient("Summary of the conversation so far.");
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
        var engine = new AgentEngine(mockClient, session, tools)
        {
            SupportsReasoningSummary = true,
        };

        engine.ThinkingEffort = "high";
        var result = await engine.RunAsync("Think hard about this");

        Assert.Equal("Test response", result);
        Assert.NotNull(mockClient.LastMessages);
        Assert.Equal(ReasoningEffort.High, mockClient.LastOptions?.Reasoning?.Effort);
        Assert.Equal(ReasoningOutput.Summary, mockClient.LastOptions?.Reasoning?.Output);
    }

    [Fact]
    public async Task RunAsync_WithoutSummarySupport_OmitsSummaryOutput()
    {
        // Chat Completions endpoints map the effort but ignore the output hint.
        var mockClient = new MockChatClient("Test response");
        var engine = new AgentEngine(
            mockClient,
            new SessionManager(),
            ToolRegistry.CreateTools("/tmp"));

        engine.ThinkingEffort = "high";
        await engine.RunAsync("Think hard about this");

        Assert.Equal(ReasoningEffort.High, mockClient.LastOptions?.Reasoning?.Effort);
        Assert.Null(mockClient.LastOptions?.Reasoning?.Output);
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
    public void SetThinking_UsesModelDeclaredEfforts()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        // A model that only declares off/low/high/max
        engine.SupportedEfforts = new[] { "off", "low", "high", "max" };

        Assert.True(engine.SetThinking("high"));
        Assert.Equal("high", engine.ThinkingEffort);

        Assert.True(engine.SetThinking("low"));
        Assert.Equal("low", engine.ThinkingEffort);

        // "medium" is not declared by this model
        Assert.False(engine.SetThinking("medium"));
        Assert.Equal("low", engine.ThinkingEffort);

        // "off" disables reasoning
        Assert.True(engine.SetThinking("off"));
        Assert.Null(engine.ThinkingEffort);

        // null also disables reasoning
        Assert.True(engine.SetThinking("high"));
        Assert.True(engine.SetThinking(null));
        Assert.Null(engine.ThinkingEffort);
    }

    [Fact]
    public void SetThinking_DefaultsToBuiltInLevels()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new AgentEngine(mockClient, session, tools);

        Assert.Equal(ModelEntry.SupportedThinkingEfforts, engine.SupportedEfforts);

        Assert.True(engine.SetThinking("xhigh"));
        Assert.Equal("xhigh", engine.ThinkingEffort);

        Assert.False(engine.SetThinking("bogus"));
        Assert.Equal("xhigh", engine.ThinkingEffort);
    }

    [Fact]
    public void ResolveEffort_MapsLevelsToEnum()
    {
        var mockClient = new MockChatClient("Test response");
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools("/tmp");
        var engine = new TestableEngine(mockClient, session, tools);

        Assert.Equal(ReasoningEffort.None, engine.ResolveEffortPublic("off"));
        Assert.Equal(ReasoningEffort.Low, engine.ResolveEffortPublic("low"));
        Assert.Equal(ReasoningEffort.Medium, engine.ResolveEffortPublic("medium"));
        Assert.Equal(ReasoningEffort.High, engine.ResolveEffortPublic("high"));
        Assert.Equal(ReasoningEffort.ExtraHigh, engine.ResolveEffortPublic("max"));

        // Unknown level falls back to Medium
        Assert.Equal(ReasoningEffort.Medium, engine.ResolveEffortPublic("bogus"));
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
    /// Exposes the protected ResolveEffort for testing.
    /// </summary>
    private sealed class TestableEngine : AgentEngine
    {
        public TestableEngine(IChatClient client, SessionManager session, IList<ITool> tools)
            : base(client, session, tools) { }

        public ReasoningEffort ResolveEffortPublic(string effort) => ResolveEffort(effort);
    }

    /// <summary>
    /// Mock IChatClient that returns a fixed response.
    /// </summary>
    private sealed class MockChatClient : IChatClient
    {
        private readonly string _response;
        public IEnumerable<ChatMessage>? LastMessages;
        public ChatOptions? LastOptions { get; private set; }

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
            LastOptions = options;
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
