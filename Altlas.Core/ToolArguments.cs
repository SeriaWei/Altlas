using System.Text.Json;

namespace Altlas.Core;

/// <summary>
/// Reads values out of <see cref="AIFunctionArguments"/>.
///
/// The Microsoft extension SDK binds arguments as raw <see cref="JsonElement"/> values,
/// not as CLR types, so a naive <c>value is string</c> check silently misses every
/// parameter. All tool plumbing goes through these helpers.
/// </summary>
public static class ToolArguments
{
    /// <summary>Reads a value as a string, unwrapping JSON strings.</summary>
    public static string? AsString(object? value) => value switch
    {
        null => null,
        string text => text,
        JsonElement element => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.ToString(),
        },
        _ => value.ToString(),
    };

    /// <summary>Reads a value as a boolean (JSON booleans and the strings "true"/"false").</summary>
    public static bool AsBoolean(object? value) => value switch
    {
        null => false,
        bool flag => flag,
        JsonElement element => element.ValueKind == JsonValueKind.True ||
                               (element.ValueKind == JsonValueKind.String &&
                                bool.TryParse(element.GetString(), out var parsed) && parsed),
        string text => bool.TryParse(text, out var parsed) && parsed,
        _ => false,
    };

    /// <summary>Reads a value as an integer.</summary>
    public static int? AsInt(object? value) => value switch
    {
        null => null,
        int number => number,
        long number => (int)number,
        double number => (int)number,
        JsonElement element when element.ValueKind == JsonValueKind.Number => element.TryGetInt32(out var parsed) ? parsed : null,
        string text => int.TryParse(text, out var parsed) ? parsed : null,
        _ => null,
    };

    /// <summary>Reads a named string parameter.</summary>
    public static string? GetString(IReadOnlyDictionary<string, object?> arguments, string key) =>
        arguments.TryGetValue(key, out var value) ? AsString(value) : null;

    /// <summary>Reads a named boolean parameter.</summary>
    public static bool GetBoolean(IReadOnlyDictionary<string, object?> arguments, string key) =>
        arguments.TryGetValue(key, out var value) && AsBoolean(value);

    /// <summary>Reads a named integer parameter.</summary>
    public static int? GetInt(IReadOnlyDictionary<string, object?> arguments, string key) =>
        arguments.TryGetValue(key, out var value) ? AsInt(value) : null;
}