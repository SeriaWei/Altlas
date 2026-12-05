using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Classifies the built-in tools. Anything listed here can change files or run
/// processes; everything else (ReadFile, Grep, Glob, and any future read-only tool)
/// is considered safe. Used for status display and for deciding which tools to
/// snapshot before they run.
/// </summary>
public static class ToolPolicy
{
    private static readonly HashSet<string> Mutating = new(StringComparer.OrdinalIgnoreCase)
    {
        "WriteFile",
        "EditFile",
        "FilePatch",
        "ExecuteCommand",
        "StartBackgroundCommand",
        "KillBackgroundCommand",
    };

    /// <summary>True when the tool can change files or run processes.</summary>
    public static bool IsMutating(string toolName) => Mutating.Contains(toolName);

    /// <summary>All tools considered mutating.</summary>
    public static IReadOnlyCollection<string> MutatingTools => Mutating;

    /// <summary>
    /// Extracts candidate file paths from a tool invocation. All file tools use a
    /// <c>path</c> parameter; values may arrive as raw JSON, so unwrap them with
    /// <see cref="ToolArguments.AsString"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractPaths(AIFunctionArguments? arguments)
    {
        if (arguments is null)
            return Array.Empty<string>();

        var paths = new List<string>();

        foreach (var (key, value) in arguments)
        {
            if (!key.Equals("path", StringComparison.OrdinalIgnoreCase))
                continue;

            if (ToolArguments.AsString(value) is { Length: > 0 } text)
                paths.Add(text);
        }

        return paths;
    }
}