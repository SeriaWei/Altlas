using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using System.Runtime.CompilerServices;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Verifies that the engine streams answer text, records tool traffic into the session,
/// and survives cancellation.
/// </summary>
public class AgentStreamingTests
{
    [Fact]
    public async Task RunTurnAsync_StreamsEveryTextChunk()
    {
        var client = new StreamingChatClient(["Hello", " ", "world"]);
        var engine = new AgentEngine(client, new SessionManager(), ToolRegistry.CreateTools(Path.GetTempPath()));

        var chunks = new List<string>();
        engine = new AgentEngine(
            client,
            new SessionManager(),
            ToolRegistry.CreateTools(Path.GetTempPath()),
            onText: chunks.Add);

        var result = await engine.RunTurnAsync("hi");

        Assert.Equal("Hello world", result.Text);
        Assert.Equal(["Hello", " ", "world"], chunks);
    }

    [Fact]
    public async Task RunTurnAsync_RecordsStreamedTextInTranscript()
    {
        var client = new StreamingChatClient(["Hello", " ", "world"]);
        var session = new SessionManager();
        var engine = new AgentEngine(client, session, ToolRegistry.CreateTools(Path.GetTempPath()));

        await engine.RunTurnAsync("hi");

        Assert.Contains(session.Transcript, e =>
            e.Kind == TranscriptEventKind.User && e.Text == "hi");
        Assert.Contains(session.Transcript, e =>
            e.Kind == TranscriptEventKind.Assistant && e.Text == "Hello world");
    }

    [Fact]
    public async Task RunTurnAsync_RecordsToolCallsAndResultsInHistory()
    {
        var client = new ToolCallingChatClient();
        var session = new SessionManager();
        var tools = ToolRegistry.CreateTools(Path.GetTempPath());
        var engine = new AgentEngine(client, session, tools);

        var result = await engine.RunTurnAsync("use the tool");

        Assert.Equal(1, result.ToolCalls);

        // user, assistant(text), assistant(tool calls), tool results
        var history = session.OriginalHistory;
        Assert.True(history.Count >= 3, $"expected tool traffic in history, got {history.Count}");

        var callMessage = history.FirstOrDefault(m =>
            m.Role == ChatRole.Assistant && m.Contents.Any(c => c is FunctionCallContent));
        Assert.NotNull(callMessage);

        var resultMessage = history.FirstOrDefault(m => m.Role == ChatRole.Tool);
        Assert.NotNull(resultMessage);
        Assert.Contains(resultMessage!.Contents, c => c is FunctionResultContent);
    }

    [Fact]
    public async Task RunTurnAsync_DoesNotAddEmptyAssistantMessage()
    {
        var client = new ToolCallingChatClient(finishWithText: false);
        var session = new SessionManager();
        var engine = new AgentEngine(client, session, ToolRegistry.CreateTools(Path.GetTempPath()));

        await engine.RunTurnAsync("only tool calls");

        Assert.DoesNotContain(session.OriginalHistory, m => m.Role == ChatRole.Assistant && string.IsNullOrEmpty(SessionManager.Describe(m)) && !m.Contents.Any(c => c is FunctionCallContent));
    }

    [Fact]
    public async Task RunTurnAsync_StopsAtMaxTurns()
    {
        // A tool-calling loop would normally continue until the model stops. With a
        // turn limit, the next model request is rejected and the turn reports the limit.
        var client = new ToolCallingChatClient();
        var session = new SessionManager();
        var engine = new AgentEngine(client, session, ToolRegistry.CreateTools(Path.GetTempPath()))
        {
            MaxTurns = 1,
        };

        var result = await engine.RunTurnAsync("loop");

        Assert.True(result.LimitReached);
        Assert.Equal(1, result.Turns);
        Assert.Equal(1, result.ToolCalls);
    }

    [Fact]
    public async Task RunNotification_UsesSystemRole()
    {
        var client = new StreamingChatClient(["ack"]);
        var session = new SessionManager();
        var engine = new AgentEngine(client, session, ToolRegistry.CreateTools(Path.GetTempPath()));

        var result = await engine.RunNotificationAsync("[System notification] done");

        Assert.Equal("ack", result.Text);
        Assert.Contains(session.OriginalHistory, m =>
            m.Role == ChatRole.System && m.Text == "[System notification] done");
        Assert.DoesNotContain(session.OriginalHistory, m =>
            m.Role == ChatRole.User && m.Text == "[System notification] done");
    }

    [Fact]
    public async Task RunTurnAsync_ReportsCancelled()
    {
        var client = new HangingChatClient();
        var engine = new AgentEngine(client, new SessionManager(), ToolRegistry.CreateTools(Path.GetTempPath()));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        var result = await engine.RunTurnAsync("slow", cts.Token);

        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task RunAsync_StillReturnsPlainText()
    {
        var client = new StreamingChatClient(["one", "two"]);
        var engine = new AgentEngine(client, new SessionManager(), ToolRegistry.CreateTools(Path.GetTempPath()));

        var text = await engine.RunAsync("go");

        Assert.Equal("onetwo", text);
    }

    [Fact]
    public async Task Compression_ReportsSavings()
    {
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 200);
        for (var i = 0; i < 10; i++)
        {
            session.AddUserMessage($"message {i} " + new string('x', 400));
            session.AddAssistantMessage("answer " + new string('y', 400));
        }

        var report = await session.CompressAsync(
            new StreamingChatClient(["summary of the conversation so far"]));

        Assert.True(report.TokensSaved > 0);
        Assert.Equal(1, session.CompressionCount);
        Assert.True(session.IsCompressed);
        Assert.True(session.EstimatedTokens < 200 * 0.7 || report.TokensSaved > 0);
    }

    [Fact]
    public void TokenEstimate_CoversToolContent()
    {
        var session = new SessionManager();
        session.AddUserMessage("a".Substring(0, 1) + new string('a', 400));
        session.AddToolCalls(
            [new FunctionCallContent("c1", "Glob", new Dictionary<string, object?> { ["pattern"] = new string('p', 400) })],
            ["c1"]);

        var tokens = session.EstimatedTokens;

        Assert.True(tokens > 100, $"expected tool arguments to be counted, got {tokens}");
    }

    /// <summary>Streams the given text chunks as separate updates.</summary>
    private sealed class StreamingChatClient(string[] chunks) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Concat(chunks))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Emits one tool call, then (optionally) a final text answer.</summary>
    private sealed class ToolCallingChatClient(bool finishWithText = true) : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            _calls++;

            if (_calls == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_1", "Glob", new Dictionary<string, object?> { ["pattern"] = "*" }),
                ]);
                await Task.Yield();
            }
            else if (finishWithText)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "finished");
            }

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Never completes until cancelled.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "late")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}