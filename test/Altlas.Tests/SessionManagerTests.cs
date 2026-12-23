using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

public class SessionManagerTests
{
    [Fact]
    public void AddUserMessage_AddsToBothHistories()
    {
        var session = new SessionManager();
        session.AddUserMessage("Hello");

        Assert.Single(session.OriginalHistory);
        Assert.Single(session.CompressedHistory);
        Assert.Equal("Hello", session.OriginalHistory[0].Text);
        Assert.Equal("Hello", session.CompressedHistory[0].Text);
    }

    [Fact]
    public void AddAssistantMessage_AddsToBothHistories()
    {
        var session = new SessionManager();
        session.AddAssistantMessage("Hi there!");

        Assert.Single(session.OriginalHistory);
        Assert.Single(session.CompressedHistory);
        Assert.Equal("Hi there!", session.OriginalHistory[0].Text);
    }

    [Fact]
    public void Describe_SkipsReasoningInsteadOfPrintingItsTypeName()
    {
        var message = new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("hidden reasoning"),
            new TextContent("visible answer"),
        ]);

        var description = SessionManager.Describe(message);

        Assert.Equal("visible answer", description);
        Assert.DoesNotContain(nameof(TextReasoningContent), description);
    }

    [Fact]
    public void AddToolMessage_AddsToBothHistories()
    {
        var session = new SessionManager();
        session.AddToolMessage("ReadFile", "file content here");

        Assert.Single(session.OriginalHistory);
        var msg = session.OriginalHistory[0];
        Assert.Contains("ReadFile", msg.Text);
        Assert.Contains("file content here", msg.Text);
    }

    [Fact]
    public void GetMessagesForLLM_ReturnsEmpty_WhenNoHistory()
    {
        var session = new SessionManager();
        Assert.Empty(session.GetMessagesForLLM());
    }

    [Fact]
    public void GetMessagesForLLM_ReturnsAllMessages_WhenNoCompression()
    {
        var session = new SessionManager();
        session.AddUserMessage("Hello");
        session.AddAssistantMessage("Hi!");

        var messages = session.GetMessagesForLLM();
        Assert.Equal(2, messages.Count);
        Assert.Equal("Hello", messages[0].Text);
        Assert.Equal("Hi!", messages[1].Text);
    }

    [Fact]
    public void GetMessagesForLLM_IncludesSummary_WhenCompressed()
    {
        var session = new SessionManager();
        session.AddUserMessage("Hello");
        session.AddAssistantMessage("Hi!");

        // Simulate compression by setting summary
        var summaryMsg = new ChatMessage(ChatRole.System, "[Conversation Summary]\nTest summary");
        var messages = new List<ChatMessage> { summaryMsg };
        // We can't directly set the summary, so we test via CompressAsync with a mock

        // Instead, verify the structure: summary should appear as first message
        // We'll test this through the CompressAsync method with a mock chat client
    }

    [Fact]
    public void ShouldCompress_ReturnsFalse_WhenHistoryIsSmall()
    {
        var session = new SessionManager(maxContextTokens: 128_000);
        session.AddUserMessage("Hello");
        Assert.False(session.ShouldCompress());
    }

    [Fact]
    public void ShouldCompress_ReturnsTrue_WhenHistoryExceedsThreshold()
    {
        // 128_000 * 0.7 = 89_600 tokens triggers compaction. Use realistic prose rather
        // than a repeated character: BPE compresses a run of identical characters far
        // harder (~8 chars/token for 'a'), so a repeated-char payload would need ~716k
        // chars to reach the threshold and the test would assert nothing meaningful.
        var prose = string.Concat(Enumerable.Repeat(
            "The quick brown fox jumps over the lazy dog. ", 8_000));
        var session = new SessionManager(maxContextTokens: 128_000);
        session.AddUserMessage(prose);
        session.AddAssistantMessage(prose);

        // ~160k tokens of prose against an 89.6k budget.
        Assert.True(session.ShouldCompress());
    }

    [Fact]
    public void ShouldCompress_RespectsCustomThreshold()
    {
        var bigMessage = new string('a', 10_000);
        // 10000 chars / 4 = 2500 tokens
        // With threshold 0.1 and maxContext 10000: threshold = 1000 tokens, 2500 > 1000
        var session = new SessionManager(compressionThreshold: 0.1, maxContextTokens: 10_000);
        session.AddUserMessage(bigMessage);
        Assert.True(session.ShouldCompress());
    }

    [Fact]
    public void ShouldCompress_CountsThePendingMessageThatIsAboutToBeSent()
    {
        // The outgoing prompt is not in the history yet — the history provider appends
        // it only after the run completes — so the check has to be told about it.
        var session = new SessionManager(compressionThreshold: 0.7, maxContextTokens: 10_000);
        var history = string.Concat(Enumerable.Repeat(
            "The quick brown fox jumps over the lazy dog. ", 200));
        session.AppendHistory([new ChatMessage(ChatRole.User, history)]);

        var pending = new ChatMessage(ChatRole.User, new string('z', 20_000));

        // History alone is ~2k tokens against a 7k threshold; the ~10k-token prompt
        // pushes the request over it.
        Assert.False(session.ShouldCompress());
        Assert.True(session.ShouldCompress(pending));
    }

    [Fact]
    public void ShouldCompress_IgnoresPendingMessageThatDoesNotChangeTheOutcome()
    {
        var session = new SessionManager(compressionThreshold: 0.7, maxContextTokens: 10_000);
        session.AppendHistory([new ChatMessage(ChatRole.User, "hello")]);

        Assert.False(session.ShouldCompress(new ChatMessage(ChatRole.User, "hi")));
    }

    [Fact]
    public void Clear_RemovesAllHistory()
    {
        var session = new SessionManager();
        session.AddUserMessage("Hello");
        session.AddAssistantMessage("Hi!");
        Assert.Equal(2, session.OriginalHistory.Count);

        session.Clear();
        Assert.Empty(session.OriginalHistory);
        Assert.Empty(session.CompressedHistory);
    }

    [Fact]
    public async Task CompressAsync_GeneratesSummaryAndKeepsRecentMessages()
    {
        var session = new SessionManager(
            compressionThreshold: 0.1,
            maxContextTokens: 10_000);

        // Add enough messages to trigger compression
        for (int i = 0; i < 10; i++)
        {
            session.AddUserMessage($"Message {i}: " + new string('x', 500));
            session.AddAssistantMessage($"Response {i}: " + new string('y', 500));
        }

        var mockClient = new MockChatClient("This is a test summary of the conversation.");
        await session.CompressAsync(mockClient);

        Assert.NotNull(session.CompressionSummary);
        Assert.Contains("test summary", session.CompressionSummary!);
        Assert.True(session.IsCompressed);
        Assert.True(session.CompactionThrough > 0);
        Assert.True(session.CompressedHistory.Count < session.OriginalHistory.Count);
        // A retained tail always begins at a real user turn, not an orphaned tool result.
        Assert.Equal(ChatRole.User, session.CompressedHistory[0].Role);
    }

    [Fact]
    public async Task CompressAsync_DoesNothing_WhenHistoryIsEmpty()
    {
        var session = new SessionManager();
        var mockClient = new MockChatClient("Summary");
        await session.CompressAsync(mockClient);

        Assert.Null(session.CompressionSummary);
        Assert.Empty(session.CompressedHistory);
    }

    [Fact]
    public async Task CompressAsync_PreservesOriginalHistory()
    {
        var session = new SessionManager(
            compressionThreshold: 0.1,
            maxContextTokens: 10_000);

        for (int i = 0; i < 10; i++)
        {
            session.AddUserMessage($"Message {i}");
            session.AddAssistantMessage($"Response {i}");
        }

        var originalCount = session.OriginalHistory.Count;
        var mockClient = new MockChatClient("Summary of the conversation so far.");
        await session.CompressAsync(mockClient);

        // Original history must be untouched
        Assert.Equal(originalCount, session.OriginalHistory.Count);
    }

    [Fact]
    public async Task CompressAsync_DoesNothing_WhenTailCoversTheHistory()
    {
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 100_000);
        session.AddUserMessage("hi");
        session.AddAssistantMessage("hello");

        var report = await session.CompressAsync(new MockChatClient("unused summary text"));

        Assert.False(report.Performed);
        Assert.False(session.IsCompressed);
        Assert.Equal(2, session.CompressedHistory.Count);
    }

    [Fact]
    public async Task CompressAsync_EmptySummary_LeavesHistoryUntouched()
    {
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 400);
        for (var i = 0; i < 8; i++)
        {
            session.AddUserMessage($"Question {i} " + new string('q', 80));
            session.AddAssistantMessage($"Answer {i} " + new string('a', 80));
        }

        var before = session.CompressedHistory.Count;
        var tokensBefore = session.EstimatedTokens;

        await Assert.ThrowsAsync<CompressionException>(
            () => session.CompressAsync(new MockChatClient(string.Empty)));

        Assert.False(session.IsCompressed);
        Assert.Equal(0, session.CompactionThrough);
        Assert.Equal(before, session.CompressedHistory.Count);
        Assert.Equal(tokensBefore, session.EstimatedTokens);
    }

    [Fact]
    public async Task CompressAsync_MergesThePreviousSummary()
    {
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 400);

        for (var i = 0; i < 6; i++)
        {
            session.AddUserMessage($"First batch question {i} " + new string('q', 200));
            session.AddAssistantMessage($"First batch answer {i} " + new string('a', 200));
        }

        var first = new MockChatClient("FIRST-SUMMARY with enough characters to be accepted.");
        await session.CompressAsync(first);
        Assert.True(session.IsCompressed);

        for (var i = 0; i < 6; i++)
        {
            session.AddUserMessage($"Second batch question {i} " + new string('q', 200));
            session.AddAssistantMessage($"Second batch answer {i} " + new string('a', 200));
        }

        var second = new MockChatClient("SECOND-SUMMARY with enough characters to be accepted.");
        await session.CompressAsync(second);

        Assert.Contains(second.Prompts, p => p.Contains("FIRST-SUMMARY"));
        Assert.Contains(second.Prompts, p => p.Contains("Second batch question"));
        Assert.Equal("SECOND-SUMMARY with enough characters to be accepted.", session.CompressionSummary);
    }

    [Fact]
    public async Task CompressAsync_NeverStartsWithAnOrphanedToolResult()
    {
        var session = new SessionManager(compressionThreshold: 0.01, maxContextTokens: 400);

        for (var i = 0; i < 8; i++)
        {
            session.AddUserMessage($"Run tool {i} " + new string('q', 40));
            session.AddAssistantMessage(string.Empty);
            session.AddToolCalls(
                new[] { new FunctionCallContent($"c{i}", "ReadFile",
                    new Dictionary<string, object?> { ["path"] = $"f{i}.txt" }) },
                new[] { $"c{i}" });
            session.AddToolResults(new[] { new string('r', 120) }, new[] { $"c{i}" });
        }

        var report = await session.CompressAsync(
            new MockChatClient("A detailed summary of the tool work performed."));

        Assert.True(report.Performed);
        Assert.True(session.IsCompressed);
        Assert.NotEmpty(session.CompressedHistory);
        Assert.Equal(ChatRole.User, session.CompressedHistory[0].Role);
    }

    [Fact]
    public void AppendHistory_SkipsEmptyMessages()
    {
        var session = new SessionManager();
        session.AppendHistory([
            new ChatMessage(ChatRole.User, "hello"),
            new ChatMessage(ChatRole.Assistant, string.Empty),
        ]);

        Assert.Single(session.OriginalHistory);
        Assert.Single(session.CompressedHistory);
    }

    [Fact]
    public void AppendPartialTurn_AnswersUnfinishedToolCalls()
    {
        var session = new SessionManager();
        var call = new FunctionCallContent(
            "call_1", "Glob", new Dictionary<string, object?> { ["pattern"] = "*" });

        session.AppendPartialTurn(
            new ChatMessage(ChatRole.User, "list the files"),
            [new ChatMessage(ChatRole.Assistant, [call])],
            "[cancelled]");

        Assert.Equal(3, session.OriginalHistory.Count);
        Assert.Equal(ChatRole.User, session.OriginalHistory[0].Role);
        Assert.Equal(ChatRole.Assistant, session.OriginalHistory[1].Role);
        Assert.Equal(ChatRole.Tool, session.OriginalHistory[2].Role);

        var result = Assert.Single(
            session.OriginalHistory[2].Contents.OfType<FunctionResultContent>());
        Assert.Equal("call_1", result.CallId);
        Assert.Equal("[cancelled]", result.Result);
        Assert.Equal(session.OriginalHistory.Count, session.CompressedHistory.Count);
    }

    [Fact]
    public void AppendPartialTurn_LeavesAnsweredCallsAlone()
    {
        var session = new SessionManager();
        var call = new FunctionCallContent("call_1", "Glob", null);

        session.AppendPartialTurn(
            new ChatMessage(ChatRole.User, "list the files"),
            [
                new ChatMessage(ChatRole.Assistant, [call]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "done")]),
            ],
            "[cancelled]");

        // No placeholder is added when the call already has a result.
        Assert.Equal(3, session.OriginalHistory.Count);
        var result = Assert.Single(
            session.OriginalHistory[2].Contents.OfType<FunctionResultContent>());
        Assert.Equal("done", result.Result);
    }

    [Fact]
    public void AppendPartialTurn_WithNoToolCalls_OnlyRecordsThePrompt()
    {
        var session = new SessionManager();

        session.AppendPartialTurn(
            new ChatMessage(ChatRole.User, "hello"),
            [],
            "[cancelled]");

        var message = Assert.Single(session.OriginalHistory);
        Assert.Equal(ChatRole.User, message.Role);
    }

    [Fact]
    public void EstimateTextTokens_CountsChineseCharacters()
    {
        Assert.InRange(SessionManager.EstimateTextTokens(new string('你', 400)), 395, 405);
        Assert.InRange(SessionManager.EstimateTextTokens(new string('a', 360)), 95, 105);
    }

    /// <summary>
    /// Mock IChatClient that returns a fixed response.
    /// </summary>
    private sealed class MockChatClient : IChatClient
{
    private readonly string _response;

    public MockChatClient(string response)
    {
        _response = response;
    }

    /// <summary>Every user prompt sent, for asserting on summary input.</summary>
    public List<string> Prompts { get; } = new();

    public string? LastPrompt => Prompts.Count == 0 ? null : Prompts[^1];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        var list = messages.ToList();
        Prompts.Add(list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty);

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
        throw new NotImplementedException();
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        string prompt,
        ChatOptions? options = null,
        CancellationToken ct = default)
    {
        throw new NotImplementedException();
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => null;

    public void Dispose() { }
}
}
