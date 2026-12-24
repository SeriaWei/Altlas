using System.Text.Json;
using Altlas.Core;
using Altlas.Tools;

namespace Altlas.Tests;

/// <summary>
/// A minimal <see cref="ITool"/> for tests that only exercise the invocation pipeline
/// (guard snapshots, command confirmation, observer wiring) and never the real tool body.
/// </summary>
internal sealed class FakeTool : ITool
{
    internal delegate ValueTask<object?> ExecuteDelegate(ToolInvocation invocation, CancellationToken ct);

    private readonly ExecuteDelegate? _execute;
    private readonly Func<IReadOnlyDictionary<string, object?>, WorkspaceContext, CommandSafetyResult?>? _analyze;

    public FakeTool(
        string name,
        ToolCapabilities? capabilities = null,
        ExecuteDelegate? execute = null,
        Func<IReadOnlyDictionary<string, object?>, WorkspaceContext, CommandSafetyResult?>? analyzeCommand = null)
    {
        Name = name;
        Capabilities = capabilities ?? ToolCapabilities.ReadOnly;
        _execute = execute;
        _analyze = analyzeCommand;
    }

    /// <summary>A command-running tool that honours the real heuristic sandbox.</summary>
    public static FakeTool Shell(string name, ExecuteDelegate? execute = null) =>
        new(name, new ToolCapabilities { RunsCommand = true }, execute, AnalyzeShellCommand);

    public string Name { get; }

    public string Description => string.Empty;

    public JsonElement JsonSchema => default;

    public ToolCapabilities Capabilities { get; }

    public string FormatCall(ToolCallArguments arguments) => string.Empty;

    public string FormatResult(object? result) => string.Empty;

    public CommandSafetyResult? AnalyzeCommand(
        IReadOnlyDictionary<string, object?> arguments,
        WorkspaceContext workspace) => _analyze?.Invoke(arguments, workspace);

    public ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default) =>
        _execute is null ? ValueTask.FromResult<object?>(null) : _execute(invocation, ct);

    private static CommandSafetyResult? AnalyzeShellCommand(
        IReadOnlyDictionary<string, object?> arguments,
        WorkspaceContext workspace)
    {
        var command = ToolArguments.AsString(
            arguments.TryGetValue("command", out var raw) ? raw : null);
        return string.IsNullOrWhiteSpace(command)
            ? null
            : CommandSafetyAnalyzer.Analyze(command, workspace);
    }
}
