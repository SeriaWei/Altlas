using Microsoft.Extensions.AI;
using Altlas.Core;
using Altlas.Core.TokenCounting;

namespace Altlas.Tests;

/// <summary>
/// Covers the exact token counter and its calibration. The heuristic is covered by the
/// existing SessionManager tests; these assert the behaviour that makes the accurate
/// counter worth having — agreement with the real vocabulary, and self-correction.
/// </summary>
public class TokenCounterTests
{
    [Fact]
    public void TiktokenCounter_IsAvailableOffline()
    {
        // The vocabulary ships as an embedded data package; if this fails, the package
        // reference was dropped and every estimate silently falls back to the heuristic.
        var counter = TiktokenTokenCounter.TryCreateForModel("gpt-4o");

        Assert.NotNull(counter);
        Assert.Equal(TiktokenTokenCounter.O200kBase, counter!.Encoding);
    }

    [Fact]
    public void TiktokenCounter_MatchesKnownTokenization()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        // "hello world" is exactly two tokens in cl100k_base.
        Assert.Equal(2, counter.CountText("hello world"));

        // Empty and null contribute nothing, so a session with no history stays at the
        // request overhead rather than reporting a phantom token.
        Assert.Equal(0, counter.CountText(""));
        Assert.Equal(0, counter.CountText(null));
    }

    [Fact]
    public void TiktokenCounter_CountsCjkPerRuneRatherThanPerByte()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);
        var chinese = counter.CountText("请帮我重构这个函数");

        // Nine CJK characters must not collapse to one token per word, and must not
        // explode to one per UTF-8 byte (3x). Both extremes overflow the window.
        Assert.InRange(chinese, 5, 20);
    }

    [Fact]
    public void O200k_CountsFewerTokensThanCl100k_ForSameText()
    {
        // The two vocabularies genuinely disagree; picking the wrong one is a ~20% error.
        var text = "请帮我重构这个函数，注意保持向后兼容性。 The quick brown fox.";
        var cl = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase).CountText(text);
        var o = TiktokenTokenCounter.Create(TiktokenTokenCounter.O200kBase).CountText(text);

        Assert.True(o < cl, $"o200k ({o}) should be cheaper than cl100k ({cl}) for this text");
    }

    [Theory]
    [InlineData("gpt-4o", "o200k_base")]
    [InlineData("gpt-4o-mini", "o200k_base")]
    [InlineData("gpt-5", "o200k_base")]
    [InlineData("o3-mini", "o200k_base")]
    [InlineData("gpt-4-turbo", "cl100k_base")]
    [InlineData("deepseek-chat", "cl100k_base")]
    [InlineData("moonshot-v1-8k", "cl100k_base")]
    [InlineData(null, "cl100k_base")]
    public void EncodingForModel_PicksTheExpectedVocabulary(string? modelId, string expected)
        => Assert.Equal(expected, TiktokenTokenCounter.EncodingForModel(modelId));

    [Fact]
    public void CountMessages_ChargesPerMessageFramingOverhead()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        var one = counter.CountMessages([new ChatMessage(ChatRole.User, "hi")]);
        var two = counter.CountMessages([
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, "hi"),
        ]);

        // The second message adds its own text plus framing, so the total must grow by
        // more than the bare text cost of "hi" (one token).
        Assert.True(two - one > 1, $"expected framing overhead, got {one} -> {two}");
    }

    [Fact]
    public void CountMessage_IncludesToolCallArgumentsAndResult()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        var call = new ChatMessage(ChatRole.Assistant, [
            new FunctionCallContent(
                "call_1",
                "ReadFile",
                new Dictionary<string, object?> { ["path"] = "/some/reasonably/long/path/file.txt" }),
        ]);

        var result = new ChatMessage(ChatRole.Tool, [
            new FunctionResultContent("call_1", new string('x', 400)),
        ]);

        // Arguments and the tool payload are billed, so both must cost real tokens.
        Assert.True(counter.CountMessage(call) > 8);
        Assert.True(counter.CountMessage(result) > 50);
    }

    [Fact]
    public void Observe_PullsEstimateTowardProviderUsage()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        // Provider reports 2x what we counted: calibration should move up, but only
        // partially (it is smoothed, not snapped).
        counter.Observe(estimatedTokens: 1_000, actualInputTokens: 2_000);

        Assert.True(counter.Calibration > 1.0);
        Assert.True(counter.Calibration < 2.0);
    }

    [Fact]
    public void Observe_LowersCalibrationWhenTheProviderBilledLess()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        // The mirror case: an over-estimate must be able to pull the factor back down.
        counter.Observe(estimatedTokens: 2_000, actualInputTokens: 1_000);

        Assert.True(counter.Calibration < 1.0);
        Assert.True(counter.Calibration > 0.5);
    }

    [Fact]
    public void ObserveUsage_ComparesRawCountAgainstUsage_NotItsOwnOutput()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);
        var messages = new[] { new ChatMessage(ChatRole.User, "a modest prompt about token counting") };

        // A perfectly accurate counter whose provider agrees exactly must stay at 1.0.
        // If the estimate were taken from the calibrated path, the factor would feed
        // back into itself and drift away from 1.0 even with perfect agreement.
        var raw = counter.CountMessages(messages);
        for (var i = 0; i < 20; i++)
            counter.ObserveUsage(messages, raw);

        Assert.Equal(1.0, counter.Calibration, 2);
    }

    [Fact]
    public void ObserveUsage_ReactsToDisagreement()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);
        var messages = new[] { new ChatMessage(ChatRole.User, "a modest prompt about token counting") };
        var raw = counter.CountMessages(messages);

        // Provider bills twice what we counted: the factor must move toward 2.0.
        for (var i = 0; i < 20; i++)
            counter.ObserveUsage(messages, raw * 2);

        Assert.True(counter.Calibration > 1.5, $"expected growth, got {counter.Calibration}");
    }

    [Fact]
    public void Observe_IsIgnoredWithoutUsableUsage()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        counter.Observe(1_000, null);
        counter.Observe(1_000, 0);
        counter.Observe(0, 500);

        Assert.Equal(1.0, counter.Calibration);
    }

    [Fact]
    public void Observe_IsClampedToASaneBand()
    {
        var counter = TiktokenTokenCounter.Create(TiktokenTokenCounter.Cl100kBase);

        // Repeatedly claiming a 100x overrun must not be allowed to inflate the estimate
        // without bound; a factor that large means the counter is structurally wrong.
        for (var i = 0; i < 50; i++)
            counter.Observe(1_000, 100_000);

        Assert.True(counter.Calibration <= 2.5);
    }

    [Fact]
    public void Session_ReportsFixedOverheadInItsEstimate()
    {
        var session = new SessionManager(maxContextTokens: 128_000);
        var before = session.EstimatedTokens;

        session.FixedOverheadTokens = 5_000;

        // Instructions and tool schemas are resent every turn, so they belong in the
        // budget; omitting them under-reports by a fixed amount on every request.
        Assert.Equal(before + 5_000, session.EstimatedTokens);
    }

    [Fact]
    public void Session_EstimateCoversTheSummaryItActuallySends()
    {
        var session = new SessionManager(maxContextTokens: 128_000);
        session.Restore([new ChatMessage(ChatRole.User, "hello")], "a summary of earlier work", 0);

        var sent = session.GetMessagesForLLM();
        var counted = session.TokenCounter.CountMessages(sent.ToList());

        // EstimatedTokens must describe exactly the payload that is billed, including
        // the "[Conversation Summary]" wrapper the model actually receives.
        Assert.Equal(counted, session.EstimatedTokens);
    }

    [Fact]
    public void Session_UsesExactTokenizerWhenOneIsAvailable()
    {
        var session = new SessionManager(maxContextTokens: 128_000, modelId: "gpt-4o");

        Assert.True(session.UsesExactTokenizer);
        Assert.Equal(TiktokenTokenCounter.O200kBase, ((TiktokenTokenCounter)session.TokenCounter).Encoding);
    }
}
