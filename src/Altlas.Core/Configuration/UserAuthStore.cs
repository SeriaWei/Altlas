using System.Text.Json;
using System.Text.Json.Serialization;

namespace Altlas.Core.Configuration;

/// <summary>
/// A single credential entry from the user-level auth file.
/// </summary>
public sealed class AuthCredential
{
    /// <summary>Credential type. Only <c>api_key</c> is supported today.</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = AuthCredential.ApiKeyType;

    /// <summary>The secret itself.</summary>
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    public const string ApiKeyType = "api_key";
}

/// <summary>
/// Loads per-provider API keys from a user-level auth file
/// (<c>~/.altlas/auth.json</c>) so secrets stay out of the tracked appsettings.json.
/// </summary>
/// <remarks>
/// File format (one entry per provider id used in appsettings.json):
/// <code>
/// {
///   "teleai":    { "type": "api_key", "key": "sk-..." },
///   "modelscope": { "type": "api_key", "key": "ms-..." }
/// }
/// </code>
/// </remarks>
public sealed class UserAuthStore
{
    /// <summary>
    /// Environment variable that overrides the auth file location.
    /// Useful for tests, CI, and multi-profile setups.
    /// </summary>
    public const string PathVariable = "ALTLAS_AUTH_PATH";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private UserAuthStore(
        IReadOnlyDictionary<string, AuthCredential> credentials,
        string? sourcePath,
        IReadOnlyList<string> warnings)
    {
        Credentials = credentials;
        SourcePath = sourcePath;
        Warnings = warnings;
    }

    /// <summary>Provider id (lower-cased) → credential.</summary>
    public IReadOnlyDictionary<string, AuthCredential> Credentials { get; }

    /// <summary>Path the file was read from, or null when no file was found.</summary>
    public string? SourcePath { get; }

    /// <summary>Non-fatal problems worth surfacing to the user.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>True when a file was actually read.</summary>
    public bool IsLoaded => SourcePath is not null;

    /// <summary>
    /// Default auth file path: <c>&lt;user profile&gt;/.altlas/auth.json</c>, or the same file
    /// under <see cref="AltlasPaths.HomeVariable"/> when that variable relocates the user
    /// directory. Computed per call so the variable is honoured whenever it is set, rather
    /// than frozen at type initialization.
    /// </summary>
    public static string DefaultPath => AltlasPaths.Category("auth.json");

    /// <summary>
    /// Resolves which file to read: explicit path, then <c>ALTLAS_AUTH_PATH</c>,
    /// then <see cref="DefaultPath"/>.
    /// </summary>
    public static string ResolvePath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;

        var fromEnv = Environment.GetEnvironmentVariable(PathVariable);
        return string.IsNullOrWhiteSpace(fromEnv) ? DefaultPath : fromEnv;
    }

    /// <summary>
    /// Loads the auth file. A missing file is not an error — it yields an empty
    /// store with no warnings, so providers can be configured purely via appsettings.json.
    /// </summary>
    /// <param name="path">
    /// Explicit file path. Null means <see cref="ResolvePath"/>.
    /// </param>
    public static UserAuthStore Load(string? path = null)
    {
        var resolved = ResolvePath(path);
        var warnings = new List<string>();

        if (!File.Exists(resolved))
            return new UserAuthStore(
                NewMap(), sourcePath: null, warnings);

        Dictionary<string, AuthCredential> parsed;
        try
        {
            var json = File.ReadAllText(resolved);
            var raw = JsonSerializer.Deserialize<Dictionary<string, AuthCredential>>(json, JsonOptions);
            parsed = raw is null ? new Dictionary<string, AuthCredential>() : raw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Could not read auth file '{resolved}': {ex.Message}");
            return new UserAuthStore(NewMap(), resolved, warnings);
        }

        var credentials = NewMap();
        foreach (var (providerId, credential) in parsed)
        {
            if (string.IsNullOrWhiteSpace(providerId)) continue;

            if (!string.Equals(credential.Type, AuthCredential.ApiKeyType, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(
                    $"Auth file '{resolved}': provider '{providerId}' has unsupported type " +
                    $"'{credential.Type}' (only '{AuthCredential.ApiKeyType}' is supported) — ignored.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(credential.Key))
            {
                warnings.Add(
                    $"Auth file '{resolved}': provider '{providerId}' has an empty key — ignored.");
                continue;
            }

            // Keys may themselves reference environment variables.
            credential.Key = SecretResolver.Expand(credential.Key);
            credentials[providerId] = credential;
        }

        return new UserAuthStore(credentials, resolved, warnings);
    }

    /// <summary>
    /// Looks up a credential by provider id (case-insensitive).
    /// </summary>
    public bool TryGet(string providerId, out AuthCredential credential)
    {
        credential = null!;
        if (string.IsNullOrWhiteSpace(providerId)) return false;

        foreach (var (id, value) in Credentials)
        {
            if (string.Equals(id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                credential = value;
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, AuthCredential> NewMap() =>
        new(StringComparer.OrdinalIgnoreCase);
}