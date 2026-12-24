using System.Collections.ObjectModel;
using Altlas.Core.Logging;
using Altlas.Gui.Services;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// Owns the session sidebar data: the saved-session list, the undoable-file list, and the
/// small lifecycle operations (start new, resume, quiet save). The view model keeps the bound
/// property names and does the transcript work; this controller only gathers state.
/// </summary>
public sealed class SessionSidebarController
{
    private readonly Func<AgentSessionService?> _service;

    public SessionSidebarController(Func<AgentSessionService?> service) => _service = service;

    public ObservableCollection<SessionRow> Sessions { get; } = new();

    public ObservableCollection<string> ChangedFiles { get; } = new();

    /// <summary>Re-reads the saved-session list, marking the one that is open now.</summary>
    public void RefreshList()
    {
        var service = _service();
        if (service is null) return;

        var current = service.Runtime.SessionId;
        Sessions.Clear();
        foreach (var info in service.ListSessions())
            Sessions.Add(new SessionRow(info.Id, info.Title, info.MessageCount, info.UpdatedUtc, info.Id == current));
    }

    /// <summary>Re-reads the files the last turn touched (what /undo would restore).</summary>
    public void RefreshChangedFiles()
    {
        var service = _service();
        if (service is null) return;

        ChangedFiles.Clear();
        foreach (var file in service.UndoableFiles)
            ChangedFiles.Add(file);
    }

    /// <summary>Starts a fresh session, saving the previous conversation so it stays resumable.</summary>
    /// <returns>The id the previous conversation was saved as, or null when nothing was saved.</returns>
    public string? StartNew() => _service()?.NewSession(saveCurrent: true);

    /// <summary>Loads a saved session. Returns false when the id is unknown.</summary>
    public bool Resume(string id) => _service()?.ResumeSession(id) ?? false;

    /// <summary>
    /// Saves after a small edit (for example a plan change), so it is not lost if the app
    /// closes before the next turn. A failure here is only worth a log line.
    /// </summary>
    public void SaveQuietly()
    {
        var service = _service();
        if (service is null || service.Runtime.Session.OriginalHistory.Count == 0)
            return;

        try
        {
            service.SaveSession();
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            Log.Warning("gui", $"Could not save the session after a change: {ex.Message}");
        }
    }
}
