using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Everything that happens around a tool invocation but is not logging: file snapshots
/// for <c>/undo</c> and notifying observers (the UI and the session history).
///
/// Tools run without asking for confirmation; <see cref="FileSnapshotStore"/> is what
/// makes a turn reversible with <c>/undo</c>.
/// </summary>
public sealed class ToolGuard
{
    private readonly FileSnapshotStore? _snapshots;
    private readonly Func<string, string>? _pathResolver;
    private readonly List<IToolObserver> _observers = new();

    public ToolGuard(
        FileSnapshotStore? snapshots = null,
        Func<string, string>? pathResolver = null)
    {
        _snapshots = snapshots;
        _pathResolver = pathResolver;
    }

    /// <summary>Registers an observer (the UI shows it, the engine records it).</summary>
    /// <remarks>
    /// Registration is idempotent per instance. Callers rebuild the engine repeatedly
    /// (model switch, new session, AGENTS.md reload) while reusing one guard and one
    /// recorder; without this check each rebuild would notify the recorder again and
    /// duplicate every tool result in the session history.
    /// </remarks>
    public ToolGuard AddObserver(IToolObserver observer)
    {
        if (observer is not null && !_observers.Contains(observer))
            _observers.Add(observer);

        return this;
    }

    /// <summary>
    /// Runs before a tool invocation: notifies observers and snapshots the files the
    /// call is about to touch so <c>/undo</c> can restore them.
    /// </summary>
    public Task BeforeInvokeAsync(
        string toolName,
        AIFunctionArguments? arguments,
        CancellationToken ct = default)
    {
        var dictionary = ToDictionary(arguments);
        var summary = SummarizeArguments(dictionary);

        foreach (var observer in _observers)
            observer.OnCall(new ToolCallInfo(toolName, summary, dictionary));

        if (_snapshots is not null)
        {
            foreach (var path in ToolPolicy.ExtractPaths(arguments))
                _snapshots.Capture(Resolve(path));
        }

        return Task.CompletedTask;
    }

    /// <summary>Notifies observers that a tool finished.</summary>
    public void AfterInvoke(
        string toolName,
        string summary,
        string rawResult,
        TimeSpan elapsed,
        ToolOutcome outcome)
    {
        foreach (var observer in _observers)
            observer.OnResult(new ToolResultInfo(toolName, summary, rawResult, elapsed, outcome));
    }

    private string Resolve(string path)
    {
        if (System.IO.Path.IsPathRooted(path))
            return path;

        return _pathResolver is null
            ? System.IO.Path.GetFullPath(path)
            : _pathResolver(path);
    }

    internal static IReadOnlyDictionary<string, object?> ToDictionary(AIFunctionArguments? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return new Dictionary<string, object?>();

        var result = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
            result[key] = value;

        return result;
    }

    /// <summary>
    /// Compresses arguments into a single console-friendly line:
    /// <c>path=src/a.cs, oldString=...</c> rather than raw JSON, which is far easier to scan.
    /// </summary>
    internal static string SummarizeArguments(IReadOnlyDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return string.Empty;

        var joined = string.Join(", ", arguments.Select(pair => $"{pair.Key}={FormatValue(pair.Value)}"));

        return joined.Length > 200 ? joined[..199] + "…" : joined;
    }

    private static string FormatValue(object? value)
    {
        var text = ToolArguments.AsString(value);

        if (text is null)
            return "null";

        var flat = text.Replace("\r", string.Empty).Replace("\n", " \u23ce ");
        return flat.Length > 120 ? flat[..119] + "…" : flat;
    }

    /// <summary>Renders a result for display, collapsing newlines.</summary>
    internal static string SummarizeResult(object? result)
    {
        if (result is null)
            return "(null)";

        if (result is System.Text.Json.JsonElement element)
        {
            if (element.ValueKind == System.Text.Json.JsonValueKind.String)
                return SummarizeString(element.GetString() ?? string.Empty);

            return $"(JsonElement:{element.ValueKind})";
        }

        if (result is not string text)
            return $"({result.GetType().Name})";

        return SummarizeString(text);
    }

    private static string SummarizeString(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var lineCount = value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var preview = value.Replace("\r", string.Empty).Replace("\n", " \u23ce ");
        preview = preview.Length > 200 ? preview[..199] + "…" : preview;

        return lineCount > 1 ? $"{preview}  ({lineCount} lines)" : preview;
    }
}