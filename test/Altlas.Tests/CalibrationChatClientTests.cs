using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Altlas.Core;

namespace Altlas.Tests;

/// <summary>
/// Covers how the calibration client pairs an estimate with the provider's usage
/// report. The choice of usage field matters: input-only is what we estimate.
/// </summary>
public class CalibrationChatClientTests
{
    [Fact]
    public async Task Streaming_UsesInputTokenCount_NotTotalTokenCount()
    {
        var messages = new[] { new ChatMessage(ChatRole.User, "hello there") };
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        var counter = session.TokenCounter;
        var raw = counter.CountMessages(messages);

        // Input matches the estimate exactly, but the total is inflated by output and
        // reasoning tokens. Calibrating on the total would look like a huge overrun.
        var usage = new UsageDetails
        {
            InputTokenCount = raw,
            OutputTokenCount = 5_000,
            TotalTokenCount = raw + 5_000,
            ReasoningTokenCount = 2_000,
        };

        var client = new CalibrationChatClient(new UsageReportingChatClient(usage), session);
        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        // Perfect input agreement must leave the factor at 1.0, proving the total was
        // ignored. Using TotalTokenCount here would drive it toward the clamp ceiling.
        Assert.Equal(1.0, counter.Calibration, 2);
    }

    [Fact]
    public async Task Streaming_LearnsFromUsageReportedOnATrailingUpdate()
    {
        var messages = new[] { new ChatMessage(ChatRole.User, "hello there") };
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        var counter = session.TokenCounter;
        var raw = counter.CountMessages(messages);

        // Provider bills 3x the local count: the factor must rise.
        var usage = new UsageDetails { InputTokenCount = raw * 3 };
        var client = new CalibrationChatClient(new UsageReportingChatClient(usage), session);

        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.True(counter.Calibration > 1.0, $"expected calibration to rise, got {counter.Calibration}");
    }

    [Fact]
    public async Task OnlyTheFirstRequestOfARunIsObserved()
    {
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        var counter = session.TokenCounter;
        var messages = new[] { new ChatMessage(ChatRole.User, "hello there") };
        var raw = counter.CountMessages(messages);

        var usage = new UsageDetails { InputTokenCount = raw * 3 };
        var client = new CalibrationChatClient(new UsageReportingChatClient(usage), session);

        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        var afterFirst = counter.Calibration;

        // Later requests in the same run carry tool traffic the local count cannot
        // predict, so they must not move the factor at all.
        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.Equal(afterFirst, counter.Calibration);

        // A new run reopens the window.
        client.Reset();
        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.NotEqual(afterFirst, counter.Calibration);
    }

    [Fact]
    public async Task Calibration_IncludesFixedOverheadInTheBaseline()
    {
        // System instructions and tool schemas are sent on every request but are not in
        // the message list. If the baseline omitted them, the provider would look like it
        // charged vastly more than we counted and the factor would pin to its ceiling.
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        session.FixedOverheadTokens = 3_000;

        var messages = new[] { new ChatMessage(ChatRole.User, "short prompt") };
        var billed = 3_000 + session.TokenCounter.CountRawMessages(messages);

        // Provider agrees exactly with our total (history + overhead).
        var usage = new UsageDetails { InputTokenCount = billed };
        var client = new CalibrationChatClient(new UsageReportingChatClient(usage), session);

        for (var i = 0; i < 20; i++)
        {
            client.Reset();
            await foreach (var _ in client.GetStreamingResponseAsync(messages))
            {
            }
        }

        Assert.Equal(1.0, session.TokenCounter.Calibration, 2);
    }

    [Fact]
    public async Task EstimatedTokens_FollowsEachRequestDuringATurn()
    {
        // Tool results of a running turn are only stored in the history when the run ends,
        // so the displayed size must come from the payload of the request being sent.
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        var client = new CalibrationChatClient(new UsageReportingChatClient(null), session);
        var baseline = session.EstimatedTokens;

        var request = new List<ChatMessage>
        {
            new(ChatRole.User, "run the task"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "run_command")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 4_000))]),
        };
        await foreach (var _ in client.GetStreamingResponseAsync(request)) { }

        Assert.Equal(session.TokenCounter.CountMessages(request), session.EstimatedTokens);
        var afterFirst = session.EstimatedTokens;
        Assert.True(afterFirst > baseline);

        // The next tool round grows the payload, and the display must follow it.
        request.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file")]));
        request.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 4_000))]));
        await foreach (var _ in client.GetStreamingResponseAsync(request)) { }

        Assert.True(session.EstimatedTokens > afterFirst);

        // Once the run is stored, the stored history is what is counted again.
        session.FinishTurn();
        Assert.Equal(baseline, session.EstimatedTokens);
    }

    [Fact]
    public async Task MissingUsage_LeavesCalibrationUntouched()
    {
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");
        var counter = session.TokenCounter;
        var messages = new[] { new ChatMessage(ChatRole.User, "hello") };

        var client = new CalibrationChatClient(new UsageReportingChatClient(null), session);
        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.Equal(1.0, counter.Calibration);
    }

    /// <summary>Reports usage when given, and nothing otherwise.</summary>
    private sealed class UsageReportingChatClient(UsageDetails? details) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = details,
            });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.Yield();

            if (details is not null)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(details)]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
