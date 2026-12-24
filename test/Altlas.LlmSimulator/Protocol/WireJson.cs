using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Altlas.LlmSimulator.Simulation;

namespace Altlas.LlmSimulator.Protocol;

/// <summary>JSON helpers shared by both wire formats.</summary>
internal static class WireJson
{
    // Keep CJK and emoji readable, as real APIs send them, instead of \uXXXX escapes.
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);

    /// <summary>The error envelope shared by OpenAI-style APIs.</summary>
    public static object ErrorBody(HttpFault fault) => new
    {
        error = new { message = fault.Message, type = fault.Type, code = fault.Code, param = (string?)null },
    };

    /// <summary>Returns a clone of a child property, or default when absent.</summary>
    public static JsonElement Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.Clone()
            : default;

    public static string? OptionalString(JsonElement element, string name)
    {
        var value = Get(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static bool OptionalBool(JsonElement element, string name) =>
        Get(element, name).ValueKind == JsonValueKind.True;

    public static int? OptionalInt(JsonElement element, string name)
    {
        var value = Get(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    /// <summary>Text of a message-style field: a plain string, or the joined text parts of an array.</summary>
    public static string ContentText(JsonElement element, string name)
    {
        var content = Get(element, name);
        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray().Select(part => OptionalString(part, "text") ?? "")),
            JsonValueKind.Undefined or JsonValueKind.Null => "",
            _ => content.GetRawText(),
        };
    }

    public static SimRole ParseRole(string? role) => role switch
    {
        "system" or "developer" => SimRole.System,
        "user" => SimRole.User,
        "assistant" => SimRole.Assistant,
        "tool" => SimRole.Tool,
        _ => throw new BadRequestException($"Unsupported message role '{role}'."),
    };
}
