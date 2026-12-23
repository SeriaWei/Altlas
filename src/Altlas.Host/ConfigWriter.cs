using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altlas.Host;

/// <summary>
/// Persists runtime choices (the default model and per-model thinking effort) back to the
/// configuration file that was loaded, so the next launch starts with the same settings.
///
/// The file is edited as a <see cref="JsonObject"/> instead of being re-serialized from
/// <see cref="Altlas.Core.Configuration.AppConfig"/>, so unknown properties, provider
/// order, and placeholder secrets (<c>${VAR}</c>) are preserved.
/// </summary>
public static class ConfigWriter
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>Writes <c>DefaultModel</c> so the next launch opens this model.</summary>
    public static void SaveDefaultModel(string path, string providerId, string modelId)
    {
        var root = Read(path);
        SetProperty(root, "DefaultModel", JsonValue.Create($"{providerId}:{modelId}"));
        Write(path, root);
    }

    /// <summary>
    /// Writes (or removes, when <paramref name="thinkingEffort"/> is null) the model's
    /// <c>ThinkingEffort</c> so the next launch restores it.
    /// </summary>
    public static void SaveThinkingEffort(
        string path,
        string providerId,
        string modelId,
        string? thinkingEffort)
    {
        var root = Read(path);
        var provider = FindObject(FindObject(root, "Providers"), providerId)
            ?? throw new InvalidOperationException(
                $"Provider '{providerId}' was not found in '{path}'.");
        var models = FindArray(provider, "Models")
            ?? throw new InvalidOperationException(
                $"Provider '{providerId}' has no Models array in '{path}'.");
        var model = models.OfType<JsonObject>().FirstOrDefault(m =>
                string.Equals(GetString(m, "Id"), modelId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Model '{modelId}' was not found under '{providerId}' in '{path}'.");

        SetProperty(model, "ThinkingEffort",
            thinkingEffort is null ? null : JsonValue.Create(thinkingEffort));
        Write(path, root);
    }

    private static JsonObject Read(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path), null, ReadOptions);
        return node as JsonObject
            ?? throw new InvalidOperationException(
                $"Configuration file '{path}' does not contain a JSON object.");
    }

    private static void Write(string path, JsonObject root) =>
        File.WriteAllText(path, root.ToJsonString(WriteOptions));

    private static JsonObject? FindObject(JsonObject? parent, string name)
    {
        if (parent is null)
            return null;

        foreach (var (key, value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value as JsonObject;
        }

        return null;
    }

    private static JsonArray? FindArray(JsonObject parent, string name)
    {
        foreach (var (key, value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value as JsonArray;
        }

        return null;
    }

    private static string? GetString(JsonObject obj, string name)
    {
        foreach (var (key, value) in obj)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                continue;

            return value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        }

        return null;
    }

    private static void SetProperty(JsonObject obj, string name, JsonNode? value)
    {
        var existing = obj.Select(kv => kv.Key)
            .FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            if (value is null) obj.Remove(existing);
            else obj[existing] = value;
            return;
        }

        if (value is not null)
            obj[name] = value;
    }
}
