using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altlas.LlmSimulator.Simulation;

/// <summary>Builds plausible arguments for a declared tool from its JSON Schema.</summary>
public static class ToolArguments
{
    /// <param name="variant">Varies the values so parallel calls to the same tool differ.</param>
    public static string Sample(JsonElement schema, int variant)
    {
        var arguments = new JsonObject();
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
                arguments[property.Name] = SampleValue(property.Value, property.Name, variant);
        }
        return arguments.ToJsonString();
    }

    private static JsonNode? SampleValue(JsonElement schema, string name, int variant)
    {
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("enum", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            return JsonNode.Parse(choices[0].GetRawText());
        }

        var type = schema.ValueKind == JsonValueKind.Object
                   && schema.TryGetProperty("type", out var typeValue)
                   && typeValue.ValueKind == JsonValueKind.String
            ? typeValue.GetString()
            : "string";

        return type switch
        {
            "integer" => JsonValue.Create(variant + 1),
            "number" => JsonValue.Create(1.5 + variant),
            "boolean" => JsonValue.Create(variant % 2 == 0),
            "array" => new JsonArray(),
            "object" => new JsonObject(),
            _ => JsonValue.Create($"sample-{name}-{variant}"),
        };
    }
}
