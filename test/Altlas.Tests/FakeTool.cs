using System.Text.Json;
using Altlas.Core;

namespace Altlas.Tests;

/// <summary>
/// A minimal <see cref="ITool"/> for tests that only exercise the invocation pipeline
/// (guard snapshots, command confirmation, observer wiring) and never the tool body.
/// </summary>
internal sealed class FakeTool : ITool
{
    public FakeTool(string name, ToolCapabilities? capabilities = null)
    {
        Name = name;
        Capabilities = capabilities ?? ToolCapabilities.ReadOnly;
    }

    public string Name { get; }

    public string Description => string.Empty;

    public JsonElement JsonSchema => default;

    public ToolCapabilities Capabilities { get; }

    public string FormatCall(ToolCallArguments arguments) => string.Empty;

    public string FormatResult(object? result) => string.Empty;

    public ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default) =>
        ValueTask.FromResult<object?>(null);
}
