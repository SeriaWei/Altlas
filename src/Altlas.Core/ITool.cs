using System.Text.Json;

namespace Altlas.Core;

/// <summary>
/// The contract every tool implements: identity and schema metadata, the pre-invocation
/// display summary, execution, and the post-invocation display summary.
/// </summary>
/// <remarks>
/// One <see cref="ITool"/> instance represents one model-visible tool name. A class that
/// exposes several actions registers one <see cref="ITool"/> per action.
/// </remarks>
public interface ITool
{
    /// <summary>Name the model sees and calls.</summary>
    string Name { get; }

    /// <summary>Model-facing description of what the tool does.</summary>
    string Description { get; }

    /// <summary>JSON schema describing the tool's parameters.</summary>
    JsonElement JsonSchema { get; }

    /// <summary>
    /// Behavioural metadata the invocation pipeline acts on (file snapshots, command
    /// confirmation, todo-list refresh). Defaults to <see cref="ToolCapabilities.ReadOnly"/>.
    /// </summary>
    ToolCapabilities Capabilities => ToolCapabilities.ReadOnly;

    /// <summary>
    /// Analyzes the call with the sandbox heuristic when this tool runs a shell command.
    /// Returns null for any other tool. The guard asks for confirmation only when the
    /// result says one is required, so command tools own their own safety policy instead
    /// of Core knowing which tools take a <c>command</c> argument.
    /// </summary>
    CommandSafetyResult? AnalyzeCommand(
        IReadOnlyDictionary<string, object?> arguments,
        WorkspaceContext workspace) => null;

    /// <summary>
    /// Formats the invocation for display (console, GUI, session transcript) before the
    /// tool executes. Returns a one-line argument summary without the tool name; an empty
    /// string means "show the bare tool name". Implementations must tolerate missing,
    /// extra, or wrongly typed arguments (the call may fail binding after this runs) and
    /// must not throw.
    /// </summary>
    string FormatCall(ToolCallArguments arguments);

    /// <summary>
    /// Describes how live progress should observe this tool's streamed arguments before
    /// invocation. Return null (the default) when the tool has nothing useful to show while
    /// its arguments arrive.
    /// </summary>
    ToolProgressSpec? Progress => null;

    /// <summary>
    /// Executes the tool with model-supplied arguments. Expected failures are returned as
    /// an <c>[ERROR] ...</c> result string; unexpected exceptions propagate to the caller.
    /// </summary>
    ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default);

    /// <summary>
    /// Formats the result for display. Returns a one-line summary; an empty string
    /// suppresses output on success (the raw result is still returned to the model).
    /// Errors and unexpected results should stay visible. Implementations must not throw.
    /// </summary>
    string FormatResult(object? result);
}
