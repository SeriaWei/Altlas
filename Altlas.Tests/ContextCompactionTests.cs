using System.Runtime.CompilerServices;
using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Regression coverage for context growth inside a single long tool loop: request-time
/// compaction must run before every model call, not only once before the turn starts,
/// and the deterministic guard must be able to fit content that summarization cannot.
/// </summary>
public class ContextCompactionTests
{
    [Fact]
    public async Task RequestCompaction_CompactsSingleLongToolLoop_WithoutAUserBoundary()
    {
        var session = new SessionManager(compressionThreshold: 0.5, maxContextTokens: 1000);
        var summarizer = new SummaryChatClient("Compacted summary of earlier work, with enough detail.");
        var client = new RequestCompactionChatClient(new CapturingChatClient(), session, summarizer);

        var messages = BuildSingleTurnToolLoop(rounds: 12, resultChars: 600);
        Assert.True(Estimate(session, messages) > 1000 * 0.9);

        var prepared = await client.PrepareAsync(messages);

        // The compacted request must start with the summary and retain a valid tail.
        Assert.Contains(prepared, m =>
            m.Role == ChatRole.System && m.Text!.StartsWith("[Conversation Summary]"));

        var summaryIndex = prepared.FindIndex(m =>
            m.Role == ChatRole.System && m.Text!.StartsWith("[Conversation Summary]"));
        var tail = prepared.Skip(summaryIndex + 1).ToList();
        Assert.NotEmpty(tail);
        Assert.NotEqual(ChatRole.Tool, tail[0].Role);
        Assert.True(Estimate(session, prepared) < Estimate(session, messages));
        Assert.True(summarizer.Calls > 0);
    }

    [Fact]
    public async Task RequestCompaction_RollsForward_OnLaterRequestsInTheSameRun()
    {
        var session = new SessionManager(compressionThreshold: 0.5, maxContextTokens: 1000);
        var summarizer = new SummaryChatClient("Rolling summary with enough characters to be accepted.");
        var client = new RequestCompactionChatClient(new CapturingChatClient(), session, summarizer);

        var messages = BuildSingleTurnToolLoop(rounds: 12, resultChars: 600);
        await client.PrepareAsync(messages);

        // Another tool round arrives. The already-covered prefix must be retained in the
        // rolling summary instead of being summarized again from scratch forever.
        var grown = messages.ToList();
        grown.Add(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("call_x", "Glob", new Dictionary<string, object?> { ["pattern"] = "*" })]));
        grown.Add(new ChatMessage(ChatRole.Tool,
            [new FunctionResultContent("call_x", new string('z', 600))]));

        var prepared = await client.PrepareAsync(grown);
        Assert.NotEmpty(prepared);
        Assert.True(Estimate(session, prepared) < Estimate(session, grown));
    }

    [Fact]
    public async Task SessionCompaction_WorksForHistoryWithOnlyOneUserTurn()
    {
        var session = new SessionManager(compressionThreshold: 0.5, maxContextTokens: 1000);
        var messages = BuildSingleTurnToolLoop(rounds: 12, resultChars: 600);
        session.Restore(messages, summary: null, compactionThrough: 0);

        var report = await session.CompressAsync(
            new SummaryChatClient("A detailed summary of the long single-turn tool work."));

        Assert.True(report.Performed);
        Assert.True(session.IsCompressed);
        Assert.NotEmpty(session.CompressedHistory);
        Assert.NotEqual(ChatRole.Tool, session.CompressedHistory[0].Role);
    }

    [Fact]
    public async Task Elision_TruncatesOversizedNewestToolResult_InsteadOfOverflowing()
    {
        var session = new SessionManager(maxContextTokens: 400);
        var inner = new CapturingChatClient();
        var client = new ToolResultElisionChatClient(inner, session);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "read a huge file"),
            new(ChatRole.Assistant,
                [new FunctionCallContent("call_1", "ReadFile",
                    new Dictionary<string, object?> { ["path"] = "big.txt" })]),
            new(ChatRole.Tool,
                [new FunctionResultContent("call_1", new string('x', 20_000))]),
        };

        await client.GetResponseAsync(messages);

        var sent = inner.LastMessages!.ToList();
        var result = sent.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.True(result.Result!.ToString()!.Length < 20_000);
        Assert.True(Estimate(session, sent) <= 400,
            $"request still over the window: {Estimate(session, sent)} tokens");

        // The caller/session copy must remain untouched.
        var original = (FunctionResultContent)messages[2].Contents[0];
        Assert.Equal(20_000, original.Result!.ToString()!.Length);
    }

    [Fact]
    public async Task Elision_HandlesLargeUserText_WhenThereAreNoToolResults()
    {
        var session = new SessionManager(maxContextTokens: 400);
        var inner = new CapturingChatClient();
        var client = new ToolResultElisionChatClient(inner, session);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "please summarize this: " + new string('q', 10_000)),
        };

        await client.GetResponseAsync(messages);

        var sent = inner.LastMessages!.ToList();
        Assert.True(Estimate(session, sent) <= 400,
            $"request still over the window: {Estimate(session, sent)} tokens");
    }

    [Fact]
    public async Task LongToolLoop_CompactsBeforeEachRequest_AndStaysInsideWindow()
    {
        const int rounds = 20;
        const int maxContext = 1200;

        var session = new SessionManager(compressionThreshold: 0.5, maxContextTokens: maxContext);
        var raw = new LoopingToolClient(rounds);
        var tool = AIFunctionFactory.Create(() => new string('r', 2000), "Glob");
        var engine = new AgentEngine(
            raw,
            session,
            new List<ITool> { new FunctionTool(tool) });

        var result = await engine.RunTurnAsync("keep working");

        Assert.Equal("done", result.Text);
        Assert.Equal(rounds, result.ToolCalls);
        Assert.True(raw.SummaryCalls > 0, "expected the long loop to trigger request compaction");
        Assert.Contains(raw.AgentRequests, request => request.Any(m =>
            m.Role == ChatRole.System && m.Text!.StartsWith("[Conversation Summary]")));

        foreach (var request in raw.AgentRequests)
        {
            var tokens = session.FixedOverheadTokens + session.TokenCounter.CountMessages(request);
            Assert.True(tokens <= maxContext,
                $"a model request exceeded the context window: {tokens} > {maxContext}");
        }
    }

    private static int Estimate(SessionManager session, IReadOnlyList<ChatMessage> messages)
        => session.FixedOverheadTokens + session.TokenCounter.CountMessages(messages);

    private static List<ChatMessage> BuildSingleTurnToolLoop(int rounds, int resultChars)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "work through the files"),
        };

        for (var i = 0; i < rounds; i++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"call_{i}", "Glob",
                    new Dictionary<string, object?> { ["pattern"] = "*.cs" })]));
            messages.Add(new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent($"call_{i}", new string('r', resultChars))]));
        }

        return messages;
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

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastMessages = messages;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SummaryChatClient(string summary) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>
    /// Summarizer path answers with a summary; the streaming agent path requests a tool
    /// for the configured number of rounds and then finishes. Records every agent request
    /// as the provider saw it.
    /// </summary>
    private sealed class LoopingToolClient(int rounds) : IChatClient
    {
        private int _requests;

        public List<IReadOnlyList<ChatMessage>> AgentRequests { get; } = new();
        public int SummaryCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
        {
            SummaryCalls++;
            var response = new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                "Summary of earlier tool calls and their results."));
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            AgentRequests.Add(messages.ToList());
            var request = ++_requests;

            if (request <= rounds)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent($"call_{request}", "Glob",
                        new Dictionary<string, object?> { ["pattern"] = "*" }),
                ]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
            }

            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
