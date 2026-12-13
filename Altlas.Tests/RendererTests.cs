using Altlas.Core;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Renderer tests run against a plain (no ANSI, no Unicode) console writing to a
/// StringWriter, so assertions are stable regardless of how the test host is attached.
/// </summary>
public class RendererTests
{
    private static (SpectreRenderer Renderer, StringWriter Writer) Create()
    {
        var writer = new StringWriter();
        var renderer = new SpectreRenderer(ConsoleCapabilities.Plain, writer);
        return (renderer, writer);
    }

    private static string Output(SpectreRenderer renderer, StringWriter writer, Action<SpectreRenderer> body)
    {
        body(renderer);
        renderer.Flush();
        return Ansi.Strip(writer.ToString());
    }

    [Fact]
    public void ToolCall_And_ToolResult_EachOnOwnLine()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ToolCall("Glob", "{ pattern: \"**/*.cs\" }");
            r.ToolResult("Glob", "a.cs, b.cs", TimeSpan.FromMilliseconds(12), ToolOutcome.Success);
        });

        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        Assert.Contains(lines, l => l.Contains("Glob") && l.Contains("{ pattern"));
        Assert.Contains(lines, l => l.Contains("a.cs, b.cs") && l.Contains("12ms"));
        Assert.All(lines, l => Assert.DoesNotContain("→", l));
    }

    [Fact]
    public void ThinkingBlock_OpensAndCloses()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.ThinkingStarted();
            r.ThinkingChunk("reasoning ");
            r.ThinkingChunk("text");
            r.ThinkingEnded();
        });

        Assert.Contains("-- thinking --", text);
        Assert.Contains("reasoning text", text);
        Assert.Contains("-- end thinking --", text);
    }

    [Fact]
    public void AnswerEnded_FlushesPartialLine()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.AnswerChunk("partial answer");
            r.AnswerEnded();
        });

        Assert.Contains("partial answer", text);
    }

    [Fact]
    public void Banner_ContainsModelAndTools()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r => r.Banner(new BannerInfo(
            Title: "Altlas Agent",
            Version: "0.2.0",
            Model: "GPT 6 Luna",
            ModelRef: "foundry:gpt-6-luna",
            Thinking: "high",
            WorkingDirectory: @"D:\proj",
            Tools: ["ReadFile", "Grep"],
            Instructions: "AGENTS.md (1 file)",
            ConfigPath: @"D:\proj\appsettings.json")));

        Assert.Contains("Altlas Agent", text);
        Assert.Contains("foundry:gpt-6-luna", text);
        Assert.Contains("ReadFile", text);
        Assert.Contains(@"D:\proj", text);
    }

    [Fact]
    public void Messages_CarryDistinctPrefixes()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.Info("info message");
            r.Success("success message");
            r.Warn("warn message");
            r.Error("error message");
        });

        Assert.Contains("info message", text);
        Assert.Contains("success message", text);
        Assert.Contains("warn message", text);
        Assert.Contains("error message", text);
    }

    [Fact]
    public void TurnStarted_ThenEnded_DoesNotWriteAnything()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
        {
            r.TurnStarted();
            r.TurnEnded();
        });

        // The spinner only runs for an interactive ANSI console; a plain writer stays silent.
        Assert.Equal(string.Empty, text.Trim());
    }

    [Fact]
    public void ToolResult_Error_UsesFailureMarker()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
            r.ToolResult("WriteFile", "failed", TimeSpan.FromMilliseconds(1), ToolOutcome.Error));

        Assert.Contains("WriteFile", text);
        Assert.Contains("failed", text);
    }

    [Fact]
    public void RateLimitRetry_PlainConsole_ShowsStaticNotice()
    {
        var (renderer, writer) = Create();

        var text = Output(renderer, writer, r =>
            r.RateLimitRetry(new RateLimitRetryInfo(1, 5, TimeSpan.FromSeconds(5), "quota_exceeded_error: 8")));

        Assert.Contains("Rate limited (HTTP 429) — retry 1/5 in 5s: quota_exceeded_error: 8", text);
    }

    [Fact]
    public void RateLimitRetry_AnsiConsole_CountsDownOnOneLineThenClosesIt()
    {
        var writer = new StringWriter();
        var renderer = new SpectreRenderer(
            new ConsoleCapabilities(Ansi: true, Unicode: false, Interactive: true, Width: 80, Height: 24),
            writer);

        renderer.RateLimitRetry(
            new RateLimitRetryInfo(2, 5, TimeSpan.FromSeconds(2), "quota_exceeded_error: 8"));

        // Let the countdown tick past the first whole second.
        Thread.Sleep(1200);
        renderer.Flush();
        var midWait = writer.ToString();

        Assert.Contains("retry 2/5 in 2s", midWait);
        Assert.Contains("retry 2/5 in 1s", midWait);   // whole seconds only, no decimals
        Assert.Contains("\r", midWait);               // the line is redrawn in place
        Assert.DoesNotContain("in 1.", midWait);

        // After the wait elapses the line is closed, so later output starts on a fresh line.
        Thread.Sleep(1200);
        renderer.WriteLine("next output");
        renderer.Flush();

        var lines = writer.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal("next output", lines[^1]);
        Assert.DoesNotContain("retry 2/5", lines[^1]);
    }
}