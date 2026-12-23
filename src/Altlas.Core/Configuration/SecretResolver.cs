using System.Text.RegularExpressions;

namespace Altlas.Core.Configuration;

/// <summary>
/// Expands <c>${VAR}</c> and <c>${VAR:-default}</c> placeholders in configuration
/// values using environment variables, so secrets can live outside appsettings.json.
/// </summary>
public static partial class SecretResolver
{
    /// <summary>
    /// Matches <c>${NAME}</c> or <c>${NAME:-fallback}</c>.
    /// Names must start with a letter or underscore and continue with letters,
    /// digits, or underscores.
    /// </summary>
    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<fallback>[^}]*))?\}")]
    private static partial Regex Placeholder();

    /// <summary>
    /// Expands every placeholder found in <paramref name="value"/>.
    /// A variable that is unset (or empty) becomes an empty string unless a
    /// <c>:-default</c> fallback is supplied; such variables are recorded in
    /// <paramref name="unresolved"/>.
    /// </summary>
    /// <param name="value">Raw configuration value. Null returns an empty string.</param>
    /// <param name="lookup">
    /// Variable resolver. Defaults to <see cref="Environment.GetEnvironmentVariable(string)"/>.
    /// Injected in tests to avoid touching process state.
    /// </param>
    /// <param name="unresolved">Collects the names of variables that could not be resolved.</param>
    public static string Expand(
        string? value,
        Func<string, string?>? lookup = null,
        List<string>? unresolved = null)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${", StringComparison.Ordinal))
            return value ?? string.Empty;

        lookup ??= Environment.GetEnvironmentVariable;

        return Placeholder().Replace(value, match =>
        {
            var name = match.Groups["name"].Value;
            var resolved = lookup(name);

            if (!string.IsNullOrEmpty(resolved))
                return resolved;

            if (match.Groups["fallback"].Success)
                return match.Groups["fallback"].Value;

            unresolved?.Add(name);
            return string.Empty;
        });
    }

    /// <summary>
    /// Expands every value (and key) of a header dictionary, leaving the input untouched.
    /// </summary>
    public static Dictionary<string, string> ExpandHeaders(
        Dictionary<string, string>? headers,
        Func<string, string?>? lookup = null,
        List<string>? unresolved = null)
    {
        var result = new Dictionary<string, string>();
        if (headers is null) return result;

        foreach (var (key, value) in headers)
            result[Expand(key, lookup, unresolved)] = Expand(value, lookup, unresolved);

        return result;
    }

    /// <summary>
    /// Returns true when <paramref name="value"/> consists of exactly one
    /// <c>${VAR}</c> reference and nothing else, reporting the variable name.
    /// Used to attribute a resolved key to the environment.
    /// </summary>
    public static bool TryGetSingleVariable(string? value, out string variableName)
    {
        variableName = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var trimmed = value.Trim();
        var match = Placeholder().Match(trimmed);
        return match.Success
            && match.Index == 0
            && match.Length == trimmed.Length
            && !match.Groups["fallback"].Success
            && (variableName = match.Groups["name"].Value) is not null;
    }
}