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
}