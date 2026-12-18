using System.Text;
using System.Text.Json;

namespace Altlas.Core;

/// <summary>
/// Builds the one-line "what is this call about" text that the console, the GUI, and the
/// session transcript show for a tool invocation.
///
/// The rule is: show the object being acted on, never the payload. WriteFile reports the
/// path plus the size of the content, EditFile the path alone, a shell command is truncated
/// to something scannable. Default parameter values (offset=1, limit=-1, path=".") and
/// off-by-default switches are dropped, because they carry no information.
///
/// Nothing is lost here: full arguments still reach the Debug log, and
/// <see cref="ToolCallInfo.Arguments"/> carries the raw dictionary to anyone who needs it.
/// </summary>
internal static class ToolCallDisplay
{
    /// <summary>Longest command / task / message preview kept on one line.</summary>
    private const int PreviewChars = 60;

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
    /// Renders the display summary for one invocation. Returns an empty string for tools
    /// that have nothing worth saying (no arguments, or a default-only argument set).
    /// </summary>
    internal static string Summarize(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments,
        string? workingDirectory = null)
    {
        if (arguments is null || arguments.Count == 0)
            return string.Empty;

        var view = new ArgumentView(arguments, workingDirectory);

        // A null result means the tool's identifying argument was missing (the model sent
        // something unexpected); fall back to the generic rendering so the line still says
        // what was sent. An empty result is intentional: show the bare tool name.
        var summary = toolName switch
        {
            "WriteFile" => WriteFile(view),
            "ReadFile" => ReadFile(view),
            "EditFile" => EditFile(view),
            "FilePatch" => FilePatch(view),
            "ExecuteCommand" or "StartBackgroundCommand" => view.ShortText("command"),
            "GetBackgroundCommandOutput" or "KillBackgroundCommand" => view.Raw("id"),
            "Grep" => Grep(view),
            "Glob" => Glob(view),
            "ListDirectory" => ListDirectory(view),
            "WebFetch" => view.Raw("url"),
            "StartSubagent" => StartSubagent(view),
            "CancelSubagent" or "MessageSubagent" or "ResumeSubagent" => view.Raw("id"),
            "NotifyParent" => view.ShortText("message"),
            _ => null,
        };

        return summary ?? Generic(view);
    }

    private static string? WriteFile(ArgumentView view) =>
        view.Path("path") is { } path ? Join(path, view.SizeHint("content")) : null;

    private static string? ReadFile(ArgumentView view) =>
        view.Path("path") is { } path
            // The line range is a suffix of the path, not a separate field: src/a.cs:100-149.
            ? ReadRange(view) is { } range ? $"{path}{range}" : path
            : null;

    private static string? EditFile(ArgumentView view) =>
        view.Path("path") is { } path
            ? Join(path, view.Flag("replaceAll") ? "(all)" : null)
            : null;

    private static string? FilePatch(ArgumentView view)
    {
        if (view.Path("path") is not { } path)
            return null;

        var start = view.Int("startLine");
        var end = view.Int("endLine");
        return start is null || end is null ? path : $"{path}:{start}-{end}";
    }

    private static string? Grep(ArgumentView view) =>
        view.Raw("pattern") is not { } pattern
            ? null
            : Scope(view, includeFilter: true) is { } scope
                ? $"{pattern} ({scope})"
                : pattern;

    private static string? Glob(ArgumentView view) =>
        view.Raw("pattern") is not { } pattern
            ? null
            : Scope(view, includeFilter: false) is { } scope
                ? $"{pattern} ({scope})"
                : pattern;

    /// <summary>The current directory is the whole point of the call only when it differs.</summary>
    private static string ListDirectory(ArgumentView view) =>
        view.Path("path") is { } path && path != "." ? path : string.Empty;

    private static string? StartSubagent(ArgumentView view)
    {
        if (view.ShortText("task") is not { } preview)
            return null;

        var tags = new List<string>(2);
        if (view.Raw("agent") is { } agent)
            tags.Add(agent);
        if (view.Raw("model") is { } model)
            tags.Add(model);

        return tags.Count == 0 ? preview : $"{preview} [{string.Join("|", tags)}]";
    }

    /// <summary>Non-default search scope, e.g. <c>src/, *.cs</c>.</summary>
    private static string? Scope(ArgumentView view, bool includeFilter)
    {
        var parts = new List<string>(2);

        if (view.Path("path") is { } path && path != ".")
            parts.Add(path.EndsWith('/') ? path : path + "/");

        if (includeFilter && view.Raw("include") is { } include && include != "*")
            parts.Add(include);

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>ReadFile's non-default offset/limit, rendered as a line range.</summary>
    private static string? ReadRange(ArgumentView view)
    {
        var offset = view.Int("offset");
        var limit = view.Int("limit");

        if (offset is > 1 && limit is > 0)
            return $":{offset}-{offset + limit - 1}";
        if (offset is > 1)
            return $":{offset}";
        if (limit is > 0)
            return $":1-{limit}";

        return null;
    }

    /// <summary>
    /// Fallback for tools with no dedicated rule: every argument as <c>key=value</c>, minus
    /// the payload parameters and the switches that are simply off. Keeps a newly added tool
    /// readable instead of dumping its raw JSON.
    /// </summary>
    private static string Generic(ArgumentView view)
    {
        var parts = new List<string>(view.Arguments.Count);

        foreach (var (key, value) in view.Arguments)
        {
            if (PayloadKeys.Contains(key))
                continue;

            // An off-by-default boolean says nothing; an on one still does.
            if (IsFlag(value) && !ToolArguments.AsBoolean(value))
                continue;

            if (ToolArguments.AsString(value) is not { Length: > 0 } text)
                continue;

            parts.Add($"{key}={Clip(text, GenericValueChars)}");
        }

        if (parts.Count == 0)
            return string.Empty;

        var joined = string.Join(", ", parts);
        return joined.Length > GenericTotalChars ? Clip(joined, GenericTotalChars) : joined;
    }

    // ------------------------------------------------------------------ formatting helpers

    private static bool IsFlag(object? value) => value switch
    {
        bool => true,
        JsonElement element => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false,
    };

    /// <summary>
    /// Makes a file path short enough to scan: forward slashes, no <c>./</c> prefix, and
    /// relative to the working directory when it lives inside one.
    /// </summary>
    private static string? ShortenPath(string? path, string? workingDirectory)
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
    private static string? PayloadSize(string? content)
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
    private static string FormatSize(int length) =>
        length >= 1_000_000 ? $"{length / 1_000_000d:0.#} MB"
            : length >= 1_000 ? $"{length / 1_000d:0.#} KB"
            : $"{length} chars";

    /// <summary>
    /// One scannable line of arbitrary text: flattened, space-collapsed, and clipped. Only a
    /// prefix is examined so a multi-megabyte payload is never fully scanned.
    /// </summary>
    private static string? Preview(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var head = text!.Length > max * 2 ? text[..(max * 2)] : text;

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

        return builder.Length == 0 ? null : Clip(builder.ToString(), max);
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max - 1), "…");

    private static string Join(string? first, params string?[] rest) =>
        string.Join(' ', new[] { first }.Concat(rest).Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>Reads the invocation's parameters, resolving keys case-insensitively.</summary>
    private sealed class ArgumentView
    {
        private readonly IReadOnlyDictionary<string, object?> _arguments;
        private readonly string? _workingDirectory;

        public ArgumentView(IReadOnlyDictionary<string, object?> arguments, string? workingDirectory)
        {
            _arguments = arguments;
            _workingDirectory = workingDirectory;
        }

        public IReadOnlyDictionary<string, object?> Arguments => _arguments;

        private object? Find(string key)
        {
            foreach (var (name, value) in _arguments)
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                    return value;

            return null;
        }

        public string? Raw(string key) => ToolArguments.AsString(Find(key));

        public int? Int(string key) => ToolArguments.AsInt(Find(key));

        public bool Flag(string key) => ToolArguments.AsBoolean(Find(key));

        public string? Path(string key) => ShortenPath(Raw(key), _workingDirectory);

        public string? ShortText(string key) => ToolCallDisplay.Preview(Raw(key), PreviewChars);

        public string? SizeHint(string key) => ToolCallDisplay.PayloadSize(Raw(key));
    }
}