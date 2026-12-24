using System.Text.Json;
using Altlas.Core.Logging;

namespace Altlas.Host;

/// <summary>
/// Writes runtime choices (default model, thinking effort) back to the config file. A failed
/// write never throws: the choice is applied in memory regardless, the error is remembered for
/// the front end to surface, and the failure is logged.
/// </summary>
public sealed class RuntimeConfigStore
{
    private readonly string _path;

    public RuntimeConfigStore(string path) => _path = path;

    /// <summary>
    /// Error from the last attempt to write a runtime choice back to the config file,
    /// or null when the write succeeded.
    /// </summary>
    public string? LastError { get; private set; }

    public void SaveDefaultModel(string providerId, string modelId) =>
        Write(path => ConfigWriter.SaveDefaultModel(path, providerId, modelId));

    public void SaveThinkingEffort(string providerId, string modelId, string? effort) =>
        Write(path => ConfigWriter.SaveThinkingEffort(path, providerId, modelId, effort));

    private void Write(Action<string> write)
    {
        try
        {
            write(_path);
            LastError = null;
            Log.Debug("config", $"Config updated at '{_path}'");
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidOperationException)
        {
            // The change is applied in memory; the file just will not remember it.
            LastError = $"Could not update '{_path}': {ex.Message}";
            Log.Warning("config", $"Could not write '{_path}'; the change applies only to this run", ex);
        }
    }
}
