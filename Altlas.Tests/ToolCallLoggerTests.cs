using Altlas.Core;
using Altlas.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace Altlas.Tests;

public class ToolCallLoggerTests
{
    [Fact]
    public async Task InvokeAsync_ReportsCallAndResult()
    {
        var calls = new List<string>();
        var results = new List<string>();

        var inner = AIFunctionFactory.Create(() => Task.FromResult("ok"), "noop");
        var logger = new ToolCallLogger(new FunctionTool(inner), calls.Add, results.Add);

        var result = await logger.InvokeAsync(null);

        // Result may be JsonElement-wrapped by the SDK; just verify callbacks fired
        Assert.Single(calls);
        Assert.Contains("noop", calls[0]);
        Assert.Single(results);
        Assert.Contains("ok", results[0]);
    }

    [Fact]
    public async Task InvokeAsync_ReportsException()
    {
        var results = new List<string>();

        var inner = AIFunctionFactory.Create(async (string input) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }, "fail");
        var logger = new ToolCallLogger(new FunctionTool(inner), _ => { }, results.Add);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await logger.InvokeAsync(new AIFunctionArguments { ["input"] = "x" });
        });

        Assert.Single(results);
        Assert.Contains("InvalidOperationException", results[0]);
        Assert.Contains("boom", results[0]);
    }

    [Fact]
    public async Task InvokeAsync_MissingRequiredParameter_ReturnsErrorInsteadOfThrowing()
    {
        var results = new List<string>();

        // EditFileTool requires path, oldString, newString.
        // Simulate the model passing FilePatch's parameter name instead.
        var tools = ToolRegistry.CreateTools(Path.GetTempPath());
        var editFile = tools.First(t => t.Name == "EditFile");
        var logger = new ToolCallLogger(editFile, _ => { }, results.Add);

        var args = new AIFunctionArguments
        {
            ["path"] = "ToolRegistry.cs",
            ["newContent"] = "var globTool = new GlobTool(workingDirectory);",
        };

        var result = await logger.InvokeAsync(args);

        // Must not throw — the model gets an error result it can retry with.
        Assert.IsType<string>(result);
        var error = (string)result!;
        Assert.Contains("[ERROR]", error);
        Assert.Contains("EditFile", error);
        Assert.Contains("newString", error);
        Assert.Contains("oldString", error);

        // Console feedback should also show the returned error
        Assert.Contains("[ERROR]", results[^1]);
    }

    [Fact]
    public async Task InvokeAsync_WrongParameterName_ReturnsErrorNamingRequiredParameters()
    {
        var tools = ToolRegistry.CreateTools(Path.GetTempPath());
        var editFile = tools.First(t => t.Name == "EditFile");
        var logger = new ToolCallLogger(editFile);

        var args = new AIFunctionArguments
        {
            ["newContent"] = "replacement content",
        };

        var error = (string)(await logger.InvokeAsync(args))!;

        Assert.Contains("[ERROR]", error);
        Assert.Contains("Required parameters: path, oldString, newString", error);
    }

    [Fact]
    public async Task InvokeAsync_NoArguments_SummarizesGracefully()
    {
        var calls = new List<string>();

        var inner = AIFunctionFactory.Create(() => Task.FromResult("ok"), "noop");
        var logger = new ToolCallLogger(new FunctionTool(inner), calls.Add, _ => { });

        await logger.InvokeAsync(null);

        Assert.Single(calls);
        Assert.Contains("noop", calls[0]);
    }

    [Fact]
    public async Task InvokeAsync_FormatterThrows_FallsBackToGenericSummary()
    {
        var calls = new List<string>();
        var results = new List<string>();
        var logger = new ToolCallLogger(new ThrowingFormatterTool(), calls.Add, results.Add);

        var result = await logger.InvokeAsync(null);

        Assert.Equal("ok", result);
        Assert.Single(calls);
        Assert.Contains("noop", calls[0]);
        Assert.Single(results);
        Assert.Contains("ok", results[0]);
    }

    private sealed class ThrowingFormatterTool : ITool
    {
        public string Name => "noop";
        public string Description => "test";
        public System.Text.Json.JsonElement JsonSchema { get; } =
            System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();

        public string FormatCall(ToolCallArguments arguments) => throw new InvalidOperationException("call failed");
        public string FormatResult(object? result) => throw new InvalidOperationException("result failed");

        public ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default) =>
            ValueTask.FromResult<object?>("ok");
    }

    [Fact]
    public void SummarizeResult_LongText_Truncates()
    {
        var longText = string.Join('\n', Enumerable.Range(0, 50).Select(i => $"line {i}"));
        var summary = ToolCallLogger.SummarizeResult(longText);

        Assert.Contains("(50 lines)", summary);
        Assert.Contains("…", summary);
    }

    [Fact]
    public void SummarizeResult_Multiline_ShowsLineCount()
    {
        var summary = ToolCallLogger.SummarizeResult("a\nb\nc");
        Assert.Contains("(3 lines)", summary);
    }

    [Fact]
    public void SummarizeResult_SingleLine_NoLineCount()
    {
        var summary = ToolCallLogger.SummarizeResult("hello world");
        Assert.DoesNotContain("lines", summary);
    }
}
