using System.Runtime.CompilerServices;
using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Covers the resend of a model reply that is empty after tool results: the identical
/// request is sent again a bounded number of times, and the notice reaches the caller.
/// </summary>
public class EmptyResponseRetryTests
{
    private static readonly List<ChatMessage> AfterToolResults =
    [
        new ChatMessage(ChatRole.User, "read a.cs"),
        new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "ReadFile")]),
        new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "content")]),
    ];

    [Fact]
    public async Task GetResponseAsync_ResendsEmptyReplyAfterToolResults()
    {
        var inner = new ScriptedChatClient(string.Empty, "done");
        var notices = new List<RetryInfo>();
        var delays = new List<TimeSpan>();
        var client = new EmptyResponseRetryChatClient(inner, baseDelay: TimeSpan.FromSeconds(2), wait: RecordDelay(delays))
        {
            OnRetry = notices.Add,
        };

        var response = await client.GetResponseAsync(AfterToolResults);

        Assert.Equal("done", response.Text);
        Assert.Equal(2, inner.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
        Assert.Equal(
            [new RetryInfo(1, RetryingChatClient.DefaultMaxRetries, TimeSpan.FromSeconds(2), null, RetryReason.EmptyReply)],
            notices);
    }

    [Fact]
    public async Task GetResponseAsync_BacksOffExponentiallyAndGivesUpAfterMaxRetries()
    {
        var inner = new ScriptedChatClient(string.Empty);
        var delays = new List<TimeSpan>();
        var client = new EmptyResponseRetryChatClient(
            inner,
            maxRetries: 2,
            baseDelay: TimeSpan.FromSeconds(1),
            wait: RecordDelay(delays));

        var response = await client.GetResponseAsync(AfterToolResults);

        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(3, inner.Requests); // initial request + 2 resends
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public async Task GetResponseAsync_ZeroRetriesDisablesResending()
    {
        var inner = new ScriptedChatClient(string.Empty, "done");
        var client = new EmptyResponseRetryChatClient(inner, maxRetries: 0, wait: NoWait);

        var response = await client.GetResponseAsync(AfterToolResults);

        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(1, inner.Requests);
    }

    [Fact]
    public async Task GetResponseAsync_DoesNotResendWhenRequestIsNotAfterToolResults()
    {
        var inner = new ScriptedChatClient(string.Empty, "late");
        var client = new EmptyResponseRetryChatClient(inner, wait: NoWait);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal(string.Empty, response.Text);
        Assert.Equal(1, inner.Requests);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ResendsEmptyStreamAfterToolResults()
    {
        var inner = new ScriptedChatClient(string.Empty, "done");
        var notices = new List<RetryInfo>();
        var client = new EmptyResponseRetryChatClient(inner, wait: NoWait) { OnRetry = notices.Add };

        var text = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync(AfterToolResults))
            text.Add(update.Text);

        Assert.Equal(["done"], text.Where(t => !string.IsNullOrEmpty(t)));
        Assert.Equal(2, inner.Requests);
        Assert.Single(notices);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ToolCallCountsAsAReply()
    {
        var inner = new ScriptedChatClient(new ChatResponse(new ChatMessage(
            ChatRole.Assistant, [new FunctionCallContent("call-2", "ReadFile")])));
        var client = new EmptyResponseRetryChatClient(inner, wait: NoWait);

        var calls = 0;
        await foreach (var update in client.GetStreamingResponseAsync(AfterToolResults))
            calls += update.Contents.OfType<FunctionCallContent>().Count();

        Assert.Equal(1, calls);
        Assert.Equal(1, inner.Requests);
    }

    [Fact]
    public async Task Engine_ContinuesTheTurnWhenTheReplyAfterToolsIsEmpty()
    {
        var reads = 0;
        var readFile = AIFunctionFactory.Create((string path) => { reads++; return "content"; }, "ReadFile");
        var arguments = new Dictionary<string, object?> { ["path"] = "a.cs" };
        var inner = new ScriptedChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "ReadFile", arguments)])),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "the answer")));
        var notices = new List<RetryInfo>();
        var engine = new AgentEngine(
            inner,
            new SessionManager(),
            new List<ITool> { new FunctionTool(readFile) },
            emptyReplyBaseDelay: TimeSpan.Zero,
            onRetry: notices.Add);

        var result = await engine.RunTurnAsync("read a.cs");

        Assert.Equal(1, reads);
        Assert.Equal(1, result.ToolCalls);
        Assert.Equal("the answer", result.Text);
        Assert.Equal(3, inner.Requests);
        Assert.Equal(RetryReason.EmptyReply, Assert.Single(notices).Reason);
    }

    [Fact]
    public void EmptyReplyNotice_UsesTheCountdownWording()
    {
        var info = new RetryInfo(2, 5, TimeSpan.FromSeconds(10), null, RetryReason.EmptyReply);

        Assert.Equal(
            "Empty reply after tool results \u2014 retry 2/5 in 10s",
            info.ToNotice());
    }

    private static Task NoWait(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;

    private static Func<TimeSpan, CancellationToken, Task> RecordDelay(List<TimeSpan> delays) =>
        (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        };

    /// <summary>Answers one request per script entry; the last entry repeats once the script runs out.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly ChatResponse[] _responses;

        public ScriptedChatClient(params string[] texts)
            : this(texts.Select(t => new ChatResponse(new ChatMessage(ChatRole.Assistant, t))).ToArray())
        {
        }

        public ScriptedChatClient(params ChatResponse[] responses)
        {
            _responses = responses;
        }

        public int Requests { get; private set; }

        private ChatResponse Next() => _responses[Math.Min(Requests++, _responses.Length - 1)];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(Next());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var response = Next();
            foreach (var message in response.Messages)
                yield return new ChatResponseUpdate(message.Role, message.Contents);

            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
