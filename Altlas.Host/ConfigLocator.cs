using Microsoft.Extensions.Configuration;
using Altlas.Core.Configuration;
using Altlas.Core.Logging;

namespace Altlas.Host;

/// <summary>Where the loaded configuration came from.</summary>
/// <param name="Path">Absolute path of the file that was loaded.</param>
/// <param name="Source">Human-readable origin ("current directory", "user config", "installed defaults").</param>
public sealed record ConfigLocation(string Path, string Source);

/// <summary>
/// Finds the configuration file to load.
///
/// Precedence: explicit <c>--config</c>, then the current directory, then the user-level
/// <c>~/.altlas/config.json</c>, and finally the copy shipped next to the executable.
/// Reading only from the executable directory (the old behaviour) meant editing the
/// checked-in <c>appsettings.json</c> had no effect until a rebuild.
/// </summary>
public static class ConfigLocator
{
    /// <summary>User-level configuration path (<c>~/.altlas/config.json</c>).</summary>
    public static string UserConfigPath => Path.Combine(UserDirectory(), "config.json");

    /// <summary>Directory holding user-level state (<c>~/.altlas</c>).</summary>
    public static string UserDirectory()
    {
        var home = Environment.GetEnvironmentVariable("ALTLAS_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(home, ".altlas");
    }

    /// <summary>
    /// Resolves the configuration file. Returns null when nothing usable exists.
    /// </summary>
    /// <param name="explicitPath">Value of <c>--config</c>, if any.</param>
    /// <param name="workingDirectory">Directory the CLI was started in.</param>
    public static ConfigLocation? Locate(string? explicitPath, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Absolute(explicitPath);
            return File.Exists(full)
                ? new ConfigLocation(full, "specified with --config")
                : null;
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            foreach (var name in new[] { "appsettings.json", "altlas.json" })
            {
                var candidate = Path.Combine(Absolute(workingDirectory), name);
                if (File.Exists(candidate))
                    return new ConfigLocation(candidate, "current directory");
            }
        }

        var userConfig = UserConfigPath;
        if (File.Exists(userConfig))
            return new ConfigLocation(userConfig, "user config (~/.altlas)");

        var baseDirectory = AppContext.BaseDirectory;
        foreach (var name in new[] { "appsettings.json", "altlas.json" })
        {
            var candidate = Path.Combine(baseDirectory, name);
            if (File.Exists(candidate))
                return new ConfigLocation(candidate, "installed defaults");
        }

        // Nothing matched: log where it looked, since "no configuration file found" is
        // otherwise a dead end with no clue about what was checked.
        Log.Warning("config",
            $"No configuration file found (looked in '{System.IO.Path.Combine(Absolute(workingDirectory), "appsettings.json")}', " +
            $"'{System.IO.Path.Combine(Absolute(workingDirectory), "altlas.json")}', '{UserConfigPath}', and the executable directory)");

        return null;
    }

    /// <summary>
    /// Loads <see cref="AppConfig"/> from a located file.
    /// </summary>
    public static AppConfig Load(ConfigLocation location)
    {
        var directory = System.IO.Path.GetDirectoryName(location.Path) ?? AppContext.BaseDirectory;
        var fileName = System.IO.Path.GetFileName(location.Path);

        try
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(directory)
                .AddJsonFile(fileName, optional: false, reloadOnChange: false)
                .Build()
                .Get<AppConfig>();

            if (config is null)
                throw new InvalidOperationException($"Failed to load configuration from {location.Path}.");

            // Providers and models are what every later failure points back at, so they are
            // recorded here — the file that was loaded, not the one that was looked for.
            var models = config.Providers.Sum(p => p.Value.Models.Count);
            Log.Info("config",
                $"Loaded '{location.Path}' ({location.Source}): " +
                $"{config.Providers.Count} provider(s), {models} model(s), " +
                $"default '{config.DefaultModel}', compression threshold {config.CompressionThreshold:P0}, " +
                $"working directory '{config.WorkingDirectory}', " +
                $"{config.Subagents.Count} subagent definition(s)");

            foreach (var (id, provider) in config.Providers)
            {
                Log.Debug("config",
                    "Provider '{0}': api={1} baseUrl={2} models=[{3}]",
                    id,
                    provider.Api,
                    provider.BaseUrl,
                    string.Join(", ", provider.Models.Select(m => m.Id)));
            }

            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Error("config", $"Could not load '{location.Path}' ({location.Source})", ex);
            throw;
        }
    }

    /// <summary>
    /// Writes a starter configuration to <paramref name="path"/>.
    /// Returns false when the file already exists and <paramref name="force"/> is false.
    /// </summary>
    public static bool WriteTemplate(string path, bool force)
    {
        if (File.Exists(path) && !force)
            return false;

        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        File.WriteAllText(path, Template);
        return true;
    }

    /// <summary>Starter configuration written by <c>altlas init</c>.</summary>
    public const string Template = """
        {
          "Providers": {
            "openai": {
              "BaseUrl": "https://api.openai.com/v1",
              "ApiKey": "${OPENAI_API_KEY}",
              "Models": [
                { "Id": "gpt-4o", "Name": "GPT-4o", "MaxContextTokens": 128000 }
              ]
            },
            "deepseek": {
              "BaseUrl": "https://api.deepseek.com/v1",
              "ApiKey": "${DEEPSEEK_API_KEY}",
              "Models": [
                { "Id": "deepseek-chat", "Name": "DeepSeek Chat", "MaxContextTokens": 65536 }
              ]
            }
          },
          "DefaultModel": "openai:gpt-4o",
          "CompressionThreshold": 0.7,
          "WorkingDirectory": ".",
          "Subagents": [
            {
              "Name": "general-purpose",
              "Description": "A general-purpose subagent for self-contained tasks.",
              "Instructions": "You are a subagent. Complete the given task using the available tools. Return a concise final answer when done.",
              "MaxTurns": 100,
              "TimeoutSeconds": 600,
              "MaxResultChars": 16000
            },
            {
              "Name": "explorer",
              "Description": "Explores a codebase or directory and reports findings.",
              "Instructions": "You are a read-only explorer. Use ReadFile, ListDirectory, Grep, Glob, and WebFetch. Do not modify files. Report concise findings with file paths and line numbers.",
              "AllowedTools": [ "ReadFile", "ListDirectory", "Grep", "Glob", "WebFetch" ],
              "MaxTurns": 100,
              "TimeoutSeconds": 600,
              "MaxResultChars": 16000
            },
            {
              "Name": "fast-worker",
              "Description": "Cheap fast subagent for mechanical tasks (renames, formatting, bulk edits).",
              "Model": "deepseek:deepseek-chat",
              "MaxTurns": 100,
              "TimeoutSeconds": 600,
              "MaxResultChars": 16000
            }
          ]
        }
        """;

    private static string Absolute(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return path;
        }
    }
}