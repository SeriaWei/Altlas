using System.Collections;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Read-only view over the arguments of one tool call. Keys are resolved case-insensitively
/// and values are unwrapped through <see cref="ToolArguments"/>, because the model SDK
/// delivers raw <see cref="System.Text.Json.JsonElement"/> values rather than CLR types.
/// </summary>
public sealed class ToolCallArguments : IReadOnlyDictionary<string, object?>
{
    private readonly IReadOnlyDictionary<string, object?> _arguments;

    public ToolCallArguments(IReadOnlyDictionary<string, object?>? arguments)
    {
        _arguments = arguments ?? new Dictionary<string, object?>();
    }

    public static ToolCallArguments Empty { get; } = new(null);

    public static ToolCallArguments From(AIFunctionArguments? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return Empty;

        var copy = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
            copy[key] = value;

        return new ToolCallArguments(copy);
    }

    public object? Find(string key)
    {
        foreach (var (name, value) in _arguments)
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                return value;

        return null;
    }

    /// <summary>
    /// Reads a value as a display-safe string. Presentation is always one line, so embedded
    /// line breaks are flattened rather than breaking the transcript layout.
    /// </summary>
    public string? Raw(string key) => RawText(key) is { } text
        ? ToolDisplay.Flatten(text)
        : null;

    private string? RawText(string key) => ToolArguments.AsString(Find(key));

    public int? Int(string key) => ToolArguments.AsInt(Find(key));

    public bool Flag(string key) => ToolArguments.AsBoolean(Find(key));

    public string? Path(string key, string? workingDirectory = null) =>
        ToolDisplay.ShortenPath(Raw(key), workingDirectory);

    public string? ShortText(string key, int maxChars = ToolDisplay.DefaultPreviewChars) =>
        ToolDisplay.Preview(Raw(key), maxChars);

    public string? SizeHint(string key) => ToolDisplay.PayloadSize(RawText(key));

    public int Count => _arguments.Count;

    public IEnumerable<string> Keys => _arguments.Keys;

    public IEnumerable<object?> Values => _arguments.Values;

    public object? this[string key] =>
        TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public bool ContainsKey(string key)
    {
        foreach (var name in _arguments.Keys)
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    public bool TryGetValue(string key, out object? value)
    {
        foreach (var (name, candidate) in _arguments)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _arguments.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
