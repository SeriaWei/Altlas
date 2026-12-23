using System.Text;
using System.Text.Json;

namespace Altlas.Core;

/// <summary>
/// Shared display-formatting helpers used by tools to build the one-line call and result
/// summaries shown in the console, GUI, and session transcript. Tool-specific summaries
/// live on the tool itself; this class holds only the generic pieces.
/// </summary>
public static class ToolDisplay
{
    /// <summary>Longest command / task / message preview kept on one line.</summary>
    public const int DefaultPreviewChars = 60;

    /// <summary>
    /// Short, human-friendly names shown for tools in the console. Internal tool names stay
    /// unchanged (they are what the model calls and what the session stores); only the
    /// display is shortened.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ShortNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ReadFile"] = "Read",
            ["EditFile"] = "Edit",
            ["WriteFile"] = "Edit",
            ["FilePatch"] = "Patch",
            ["ExecuteCommand"] = "Shell",
            ["ListDirectory"] = "Dir",
            ["AskQuestion"] = "Ask",
            ["StartBackgroundCommand"] = "BgStart",
            ["GetBackgroundCommandOutput"] = "BgOut",
            ["ListBackgroundCommands"] = "BgList",
            ["KillBackgroundCommand"] = "BgKill",
            ["CleanupBackgroundCommands"] = "BgClean",
            ["StartSubagent"] = "Agent",
            ["ListSubagents"] = "Agents",
            ["CancelSubagent"] = "AgentStop",
            ["MessageSubagent"] = "AgentMsg",
            ["ResumeSubagent"] = "AgentResume",
            ["NotifyParent"] = "Notify",
            ["SwitchWorkingDirectory"] = "Cd",
            ["WebFetch"] = "Fetch",
            ["TodoWrite"] = "Todo",
            ["TodoList"] = "Todos",
        };

    /// <summary>The display name of a tool: a short alias when one exists, else the name itself.</summary>
    public static string ShortName(string toolName) =>
        ShortNames.TryGetValue(toolName, out var shortName) ? shortName : toolName;

    /// <summary>Longest single value in the generic fallback.</summary>
    private const int GenericValueChars = 80;

    /// <summary>Longest total line in the generic fallback.</summary>
    private const int GenericTotalChars = 200;

    /// <summary>
    /// Parameters whose value <em>is</em> the payload of the call. They are never printed;
    /// a path, line range, or size stand-in takes their place.
    /// </summary>
    private static readonly HashSet<string> PayloadKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "content",
        "oldString",
        "newString",
        "newContent",
        "task",
        "message",
        "instructions",
    };

    /// <summary>
    /// Generic fallback for tools without a dedicated call summary: every argument as
    /// <c>key=value</c>, minus payload parameters and switches that are simply off.
    /// Keeps a newly added tool readable instead of dumping its raw JSON.
    /// </summary>
    public static string Generic(ToolCallArguments arguments)
    {
        var parts = new List<string>(arguments.Count);

        foreach (var (key, value) in arguments)
        {
            if (PayloadKeys.Contains(key))
                continue;

            // An off-by-default boolean says nothing; an on one still does.
            if (IsFlag(value) && !ToolArguments.AsBoolean(value))
                continue;

            if (ToolArguments.AsString(value) is not { Length: > 0 } text)
                continue;

            parts.Add($"{key}={Clip(Flatten(text), GenericValueChars)}");
        }

        if (parts.Count == 0)
            return string.Empty;

        var joined = string.Join(", ", parts);
        return joined.Length > GenericTotalChars ? Clip(joined, GenericTotalChars) : joined;
    }

    /// <summary>
    /// Makes a file path short enough to scan: forward slashes, no <c>./</c> prefix, and
    /// relative to the working directory when it lives inside one.
    /// </summary>
    public static string? ShortenPath(string? path, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var text = path!.Replace('\\', '/').Trim();
        while (text.StartsWith("./", StringComparison.Ordinal))
            text = text[2..];

        if (workingDirectory is { Length: > 0 })
        {
            var root = workingDirectory.Replace('\\', '/').TrimEnd('/');
            if (root.Length > 0 && text.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                text = text[(root.Length + 1)..];
        }

        return text.Length == 0 ? path!.Replace('\\', '/').Trim() : Clip(text, 100);
    }

    /// <summary>
    /// Size of a written payload, as the stand-in for the content itself. Counts newlines
    /// directly rather than splitting: a display string must not allocate one entry per
    /// line of a multi-megabyte file.
    /// </summary>
    public static string? PayloadSize(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return null;

        var lines = 1;
        foreach (var character in content!)
            if (character == '\n')
                lines++;

        if (lines > 1)
            return $"({lines} lines)";

        return content.Length > 40 ? $"({FormatSize(content.Length)})" : null;
    }

    /// <summary>Human-sized byte-ish count; 1000000 chars is noise, 1 MB is not.</summary>
    public static string FormatSize(int length) =>
        length >= 1_000_000 ? $"{length / 1_000_000d:0.#} MB"
            : length >= 1_000 ? $"{length / 1_000d:0.#} KB"
            : $"{length} chars";

    /// <summary>
    /// One scannable line of arbitrary text: flattened, space-collapsed, and clipped. Only a
    /// prefix is examined so a multi-megabyte payload is never fully scanned.
    /// </summary>
    public static string? Preview(string? text, int maxChars = DefaultPreviewChars)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var head = text!.Length > maxChars * 2 ? text[..(maxChars * 2)] : text;

        var builder = new StringBuilder(head.Length);
        var pendingSpace = false;
        foreach (var character in head)
        {
            if (character is ' ' or '\t' or '\r' or '\n')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? null : Clip(builder.ToString(), maxChars);
    }

    public static string Clip(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars - 1), "…");

    /// <summary>Replaces line breaks with spaces so a call summary stays on one line.</summary>
    public static string Flatten(string text) =>
        text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    public static string Join(string? first, params string?[] rest) =>
        string.Join(' ', new[] { first }.Concat(rest).Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>Renders a result for display, collapsing newlines.</summary>
    public static string SummarizeResult(object? result)
    {
        if (result is null)
            return "(null)";

        if (result is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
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

    private static bool IsFlag(object? value) => value switch
    {
        bool => true,
        JsonElement element => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false,
    };
}
