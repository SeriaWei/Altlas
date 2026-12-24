namespace Altlas.Host.Commands;

/// <summary>How a front end should present one line of command feedback.</summary>
public enum CommandNoticeKind
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>One line of command feedback, independent of any renderer.</summary>
public sealed record CommandNotice(string Text, CommandNoticeKind Kind);

/// <summary>
/// The result of a command operation: notices to show, optional detail lines (for example
/// restored paths), and an optional value (for example the id a session was saved as).
/// </summary>
public sealed record CommandResult(
    IReadOnlyList<CommandNotice> Notices,
    IReadOnlyList<string>? Details = null,
    string? Value = null,
    bool Performed = true);

/// <summary>
/// Executes the session-level commands the CLI and GUI share. Each operation calls the
/// runtime and returns renderer-neutral feedback, so the two front ends agree on what a
/// command does while each still paints it in its own way.
/// </summary>
public sealed class SessionCommandService
{
    private readonly AgentRuntime _runtime;

    public SessionCommandService(AgentRuntime runtime) => _runtime = runtime;

    /// <summary>Starts a fresh session, saving the current one so it stays resumable.</summary>
    public CommandResult StartNewSession()
    {
        var savedId = _runtime.NewSession(saveCurrent: true);
        return new CommandResult(
            [
                new(savedId is null
                        ? "Started a new session."
                        : $"Started a new session. Previous conversation saved as {savedId}.",
                    CommandNoticeKind.Success),
            ],
            Value: savedId);
    }

    /// <summary>Switches the active model, or reports the error when the reference is unknown.</summary>
    public CommandResult SelectModel(string reference)
    {
        if (!_runtime.TrySelectModel(reference, out var error))
            return new CommandResult([new(error ?? "Unknown model.", CommandNoticeKind.Error)], Performed: false);

        var notices = new List<CommandNotice>
        {
            new($"Switched to {_runtime.ModelRef} ({_runtime.Model.DisplayName})", CommandNoticeKind.Success),
            new($"Thinking effort: {_runtime.ThinkingEffort ?? "off"} · " +
                $"context {_runtime.Model.EffectiveMaxContextTokens:N0} tokens", CommandNoticeKind.Info),
        };
        AddConfigWriteWarning(notices);
        return new CommandResult(notices);
    }

    /// <summary>Sets the reasoning effort on the active model.</summary>
    public CommandResult SetThinking(string level)
    {
        if (!_runtime.TrySetThinking(level, out var error))
            return new CommandResult([new(error ?? $"Invalid level '{level}'.", CommandNoticeKind.Error)], Performed: false);

        var notices = new List<CommandNotice>
        {
            new($"Thinking effort: {_runtime.ThinkingEffort ?? "off"}", CommandNoticeKind.Success),
        };
        AddConfigWriteWarning(notices);
        return new CommandResult(notices);
    }

    /// <summary>Compresses the conversation and persists the checkpoint.</summary>
    public async Task<CommandResult> CompactAsync(string? focus, CancellationToken ct = default)
    {
        var session = _runtime.Session;
        if (session.CompressedHistory.Count == 0)
            return new CommandResult([new("Nothing to compact.", CommandNoticeKind.Info)], Performed: false);

        var report = await session.CompressAsync(_runtime.CompactionChatClient, focus, ct);
        if (!report.Performed)
        {
            return new CommandResult(
                [new("Nothing to compact yet; the current tail already covers the conversation.", CommandNoticeKind.Info)],
                Performed: false);
        }

        var notices = new List<CommandNotice>
        {
            new($"Compacted {report.MessagesBefore} -> {report.MessagesAfter} messages, " +
                $"~{report.TokensBefore:N0} -> ~{report.TokensAfter:N0} tokens (saved ~{report.TokensSaved:N0})",
                CommandNoticeKind.Success),
        };

        // The checkpoint is part of the session, so write it now instead of waiting.
        try
        {
            _runtime.SaveSession();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notices.Add(new($"Could not save the session: {ex.Message}", CommandNoticeKind.Warning));
        }

        return new CommandResult(notices);
    }

    /// <summary>Restores the files the last turn touched.</summary>
    public CommandResult Undo()
    {
        if (!_runtime.Snapshots.CanUndo)
            return new CommandResult([new("Nothing to undo.", CommandNoticeKind.Info)], Performed: false);

        var restored = _runtime.Snapshots.UndoLastTurn();
        if (restored.Count == 0)
            return new CommandResult([new("Nothing to undo.", CommandNoticeKind.Info)], Performed: false);

        return new CommandResult(
            [new($"Reverted {restored.Count} file(s).", CommandNoticeKind.Success)],
            Details: restored);
    }

    /// <summary>Re-reads AGENTS.md and rebuilds the instructions.</summary>
    public CommandResult ReloadInstructions()
    {
        var report = _runtime.ReloadInstructions();
        return new CommandResult(
        [
            new(report.Found
                    ? $"Instructions reloaded: {report.FileCount} AGENTS.md file(s), {report.Characters:N0} characters"
                    : "No AGENTS.md found - instructions contain only the runtime environment block",
                CommandNoticeKind.Success),
        ]);
    }

    /// <summary>Shows or changes the directory tools operate in.</summary>
    public CommandResult SwitchWorkingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new CommandResult(
            [
                new($"Working directory: {_runtime.WorkingDirectory}", CommandNoticeKind.Info),
                new($"Base workspace: {_runtime.BaseWorkspace}", CommandNoticeKind.Info),
            ]);
        }

        if (!_runtime.TrySwitchWorkingDirectory(path, out var error))
            return new CommandResult([new(error ?? $"Could not switch to '{path}'.", CommandNoticeKind.Error)], Performed: false);

        var notices = new List<CommandNotice>
        {
            new($"Working directory: {_runtime.WorkingDirectory}", CommandNoticeKind.Success),
        };

        if (!_runtime.Workspace.IsWithinBase(_runtime.WorkingDirectory))
            notices.Add(new("(outside the base workspace - sessions still save under the base)", CommandNoticeKind.Info));

        return new CommandResult(notices);
    }

    private void AddConfigWriteWarning(List<CommandNotice> notices)
    {
        if (_runtime.LastConfigWriteError is { } error)
            notices.Add(new(error, CommandNoticeKind.Warning));
    }
}
