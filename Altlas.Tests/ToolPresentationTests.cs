using Altlas.Cli;
using Altlas.Core;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The observer decides which tool results are worth a console line; the renderer
/// only paints what it is given. Suppressed results (read/write on success) must
/// not produce a bare "✓ ToolName (2ms)" line.
/// </summary>
public class ToolPresentationTests
{
    private static (RendererToolObserver Observer, StringWriter Writer) Create()
    {
        var writer = new StringWriter();
        var observer = new RendererToolObserver(new SpectreRenderer(ConsoleCapabilities.Plain, writer));
        return (observer, writer);
    }

    [Fact]
    public void SuppressedResult_OnSuccess_RendersNothing()
    {
        var (observer, writer) = Create();

        observer.OnResult(new ToolResultInfo(
            "ReadFile", Summary: "", RawResult: "[File: x.cs]\n1 | hi", Elapsed: TimeSpan.FromMilliseconds(2), Outcome: ToolOutcome.Success));

        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public void ErrorResult_StillRenders()
    {
        var (observer, writer) = Create();

        observer.OnResult(new ToolResultInfo(
            "ReadFile", Summary: "[ERROR] File not found: x.cs", RawResult: "[ERROR] File not found: x.cs", Elapsed: TimeSpan.FromMilliseconds(2), Outcome: ToolOutcome.Error));

        var text = writer.ToString();
        Assert.Contains("ReadFile", text);
        Assert.Contains("ERROR", text);
    }

    [Fact]
    public void ResultWithSummary_OnSuccess_StillRenders()
    {
        var (observer, writer) = Create();

        observer.OnResult(new ToolResultInfo(
            "Grep", Summary: "a.cs, b.cs", RawResult: "a.cs, b.cs", Elapsed: TimeSpan.FromMilliseconds(12), Outcome: ToolOutcome.Success));

        Assert.Contains("Grep", writer.ToString());
        Assert.Contains("a.cs, b.cs", writer.ToString());
    }
}
