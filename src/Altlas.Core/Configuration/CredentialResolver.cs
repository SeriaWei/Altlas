namespace Altlas.Core.Configuration;

/// <summary>
/// Where a provider's API key ended up coming from.
/// </summary>
public enum ApiKeySource
{
    /// <summary>No key found anywhere.</summary>
    None = 0,

    /// <summary>A literal key written in appsettings.json.</summary>
    AppSettings = 1,

    /// <summary>An environment variable referenced as <c>${VAR}</c> in appsettings.json.</summary>
    Environment = 2,

    /// <summary>Fallback lookup in the user-level <c>~/.altlas/auth.json</c>.</summary>
    UserAuth = 3,
}

/// <summary>
/// Per-provider outcome of <see cref="CredentialResolver.Resolve"/>.
/// </summary>
/// <param name="ProviderId">Provider key as written in appsettings.json.</param>
/// <param name="Source">Where the key came from.</param>
/// <param name="VariableName">
/// Environment variable name when <see cref="ApiKeySource.Environment"/> applies; empty otherwise.
/// </param>
public sealed record CredentialReport(
    string ProviderId,
    ApiKeySource Source,
    string VariableName = "");

/// <summary>
/// Result of resolving credentials for a whole configuration.
/// </summary>
public sealed record CredentialResolution(
    IReadOnlyList<CredentialReport> Reports,
    UserAuthStore AuthStore)
{
    /// <summary>Providers that still have no key at all.</summary>
    public IEnumerable<string> MissingProviders =>
        Reports.Where(r => r.Source == ApiKeySource.None).Select(r => r.ProviderId);

    /// <summary>All non-fatal warnings (auth file problems plus missing keys).</summary>
    public IEnumerable<string> Warnings => AuthStore.Warnings
        .Concat(MissingProviders.Select(id =>
            $"Provider '{id}' has no API key - set it via an environment variable in " +
            "appsettings.json, or add it to the user auth file."));
}

/// <summary>
/// Resolves provider API keys from appsettings.json (with <c>${VAR}</c> environment
/// expansion) and falls back to the user-level auth file for anything left unset.
/// </summary>
/// <remarks>
/// Precedence, highest first:
/// <list type="number">
/// <item><description>Literal <c>ApiKey</c> in appsettings.json.</description></item>
/// <item><description><c>"ApiKey": "${MY_KEY}"</c> - resolved from the environment.</description></item>
/// <item><description><c>~/.altlas/auth.json</c> entry for that provider id.</description></item>
/// </list>
/// Placeholder values such as <c>YOUR_API_KEY_HERE</c> are treated as unset, so the
/// shipped appsettings.json works without editing it.
/// </remarks>
public static class CredentialResolver
{
    /// <summary>
    /// Values that mean "no key configured". Matched case-insensitively after trimming.
    /// </summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "your_api_key_here",
        "your-api-key-here",
        "sk-your-key",
        "sk-your-key-here",
        "changeme",
        "none",
        "null",
    };

    /// <summary>
    /// Expands <c>${VAR}</c> references throughout <paramref name="config"/> and fills in
    /// any provider key that is still unset from the user auth file.
    /// Mutates <paramref name="config"/> in place.
    /// </summary>
    /// <param name="config">Configuration loaded from appsettings.json.</param>
    /// <param name="lookup">
    /// Environment variable resolver; defaults to <see cref="Environment.GetEnvironmentVariable(string)"/>.
    /// </param>
    /// <param name="authStore">
    /// Pre-loaded auth store. Null means <see cref="UserAuthStore.Load"/> with the default path.
    /// </param>
    public static CredentialResolution Resolve(
        AppConfig config,
        Func<string, string?>? lookup = null,
        UserAuthStore? authStore = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        lookup ??= Environment.GetEnvironmentVariable;
        var auth = authStore ?? UserAuthStore.Load();
        var unresolved = new List<string>();
        var reports = new List<CredentialReport>();

        foreach (var (providerId, provider) in config.Providers)
        {
            // 1. Expand ${VAR} placeholders in every secret-bearing field.
            provider.BaseUrl = SecretResolver.Expand(provider.BaseUrl, lookup, unresolved);
            var rawKey = provider.ApiKey;
            provider.ApiKey = SecretResolver.Expand(rawKey, lookup, unresolved);
            provider.Headers = SecretResolver.ExpandHeaders(provider.Headers, lookup, unresolved);

            foreach (var model in provider.Models)
                model.Headers = SecretResolver.ExpandHeaders(model.Headers, lookup, unresolved);

            // 2. Attribute the source, or fall back to the user auth file.
            if (SecretResolver.TryGetSingleVariable(rawKey, out var variableName) &&
                !IsPlaceholder(provider.ApiKey))
            {
                reports.Add(new CredentialReport(providerId, ApiKeySource.Environment, variableName));
                continue;
            }

            if (!IsPlaceholder(provider.ApiKey))
            {
                reports.Add(new CredentialReport(providerId, ApiKeySource.AppSettings));
                continue;
            }

            if (auth.TryGet(providerId, out var credential) && !IsPlaceholder(credential.Key))
            {
                provider.ApiKey = credential.Key;
                reports.Add(new CredentialReport(providerId, ApiKeySource.UserAuth));
                continue;
            }

            reports.Add(new CredentialReport(providerId, ApiKeySource.None));
        }

        return new CredentialResolution(reports, auth);
    }

    /// <summary>
    /// True when a value should be considered "no key configured".
    /// </summary>
    public static bool IsPlaceholder(string? value) =>
        Placeholders.Contains(value?.Trim() ?? string.Empty);
}