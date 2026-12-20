using Altlas.Core;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Bridges structured tool traffic to the console renderer. Besides the one-line call and
/// result, it prints the todo list whenever a todo tool ran, so the plan appears right
/// where it changed instead of only when the user asks for it.
/// </summary>
public sealed class RendererToolObserver : IToolObserver
{
    private readonly IRenderer _renderer;
    private readonly Func<TodoList?>? _todos;

    /// <param name="renderer">Console output.</param>
    /// <param name="todos">
    /// Returns the session's current todo list. It is a provider rather than a list
    /// because the runtime swaps sessions (resume, /clear) and the observer must follow
    /// the one that is running now. Null keeps the observer to plain call/result lines.
    /// </param>
    public RendererToolObserver(IRenderer renderer, Func<TodoList?>? todos = null)
    {
        _renderer = renderer;
        _todos = todos;
    }

    public void OnCall(ToolCallInfo call) => _renderer.ToolCall(call.ToolName, call.ArgumentSummary);

    public void OnResult(ToolResultInfo result)
    {
        // Tools that suppress their own output (read/write on success) report an empty
        // summary; don't spend a line on a bare "✓ ToolName (2ms)" for them. Errors and
        // tools with something to say still render normally.
        if (!(string.IsNullOrEmpty(result.Summary) && result.Outcome == ToolOutcome.Success))
            _renderer.ToolResult(result.ToolName, result.Summary, result.Elapsed, result.Outcome);

        // The result line is only a summary; the plan is what the user wants to see.
        if (!TodoToolNames.IsTodoTool(result.ToolName))
            return;

        if (_todos?.Invoke() is { } list)
            _renderer.TodoList(list.Snapshot, detailed: true);
    }
}

/// <summary>The names of the tools that read or edit the todo list.</summary>
public static class TodoToolNames
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "TodoWrite",
        "TodoAdd",
        "TodoUpdate",
        "TodoList",
        "TodoRemove",
        "TodoClear",
    };

    /// <summary>True when the named tool reads or edits the todo list.</summary>
    public static bool IsTodoTool(string toolName) => Names.Contains(toolName);

    /// <summary>Every todo tool name.</summary>
    public static IReadOnlyCollection<string> All => Names;
}
