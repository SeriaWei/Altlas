using System.Collections.ObjectModel;
using Altlas.Core;
using Altlas.Core.Subagents;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Altlas.Gui.ViewModels;

// Display wrappers keep the XAML bindings simple and stable.
public sealed record SessionRow(string Id, string Title, int Messages, DateTime UpdatedUtc, bool IsActive)
{
    public string RelativeTime => RelativeFormat(UpdatedUtc);
    public override string ToString() => $"{Title} ({Messages})";

    private static string RelativeFormat(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalHours < 1) return $"{span.TotalMinutes:0}m ago";
        if (span.TotalDays < 1) return $"{span.TotalHours:0}h ago";
        if (span.TotalDays < 7) return $"{span.TotalDays:0}d ago";
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }
}

public sealed record ModelRow(string Ref, string Display, bool IsActive)
{
    public override string ToString() => IsActive ? $"● {Display} ({Ref})" : $"   {Display} ({Ref})";
}

/// <summary>One thinking-effort chip: its label plus whether it is the active level.</summary>
public sealed partial class ThinkingRow : ObservableObject
{
    public ThinkingRow(string text) => Text = text;

    public string Text { get; }

    [ObservableProperty]
    private bool _isActive;
}

/// <summary>
/// A live sidebar row for one background subagent task. Fields update from the task's
/// live event stream and the 1s status timer; expanding it reveals the run transcript
/// and a box to send follow-up instructions (or resume when finished).
/// </summary>
public sealed partial class SubagentRow : ObservableObject
{
    private readonly SubagentTask _task;

    public SubagentRow(SubagentTask task)
    {
        _task = task;
        Id = task.Id;
        Agent = task.Definition.Name;
        TaskDescription = task.TaskDescription;
        UpdateLive();
    }

    public string Id { get; }
    public string Agent { get; }
    public string TaskDescription { get; }
    public SubagentTask Task => _task;

    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string _activityText = "";
    [ObservableProperty] private string _turnsText = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubmitLabel))]
    private bool _isTerminal;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _sendInput = "";

    public ObservableCollection<SubagentLine> Lines { get; } = new();

    /// <summary>Button label: steer while running, resume once finished.</summary>
    public string SubmitLabel => IsTerminal ? "Resume" : "Send";

    /// <summary>Pulls the task's current state into the bound properties.</summary>
    public void UpdateLive()
    {
        StateText = _task.State.ToString();
        ElapsedText = $"{_task.Elapsed.TotalSeconds:0.#}s";
        ActivityText = _task.Activity ?? string.Empty;
        TurnsText = _task.Definition.MaxTurns > 0
            ? $"{_task.TurnsUsed}/{_task.Definition.MaxTurns}"
            : _task.TurnsUsed.ToString();
        IsRunning = _task.State is SubagentState.Queued or SubagentState.Running;
        IsTerminal = _task.IsTerminal;
    }

    /// <summary>
    /// Rebuilds the visible transcript lines from the task's display transcript, keeping
    /// only the most recent <paramref name="max"/> entries.
    /// </summary>
    public void RebuildLines(int max = 80)
    {
        _task.FlushTranscript();
        var transcript = _task.Transcript;
        var start = Math.Max(0, transcript.Count - max);

        Lines.Clear();
        for (var i = start; i < transcript.Count; i++)
            Lines.Add(ToLine(transcript[i]));
    }

    private static SubagentLine ToLine(TranscriptEvent ev)
    {
        return ev.Kind switch
        {
            TranscriptEventKind.ToolCall => new SubagentLine("tool_call", $"→ {ev.ToolName}: {Collapse(ev.Text)}"),
            TranscriptEventKind.ToolResult => new SubagentLine("tool_result", $"← {ev.ToolName}: {Collapse(ev.Summary ?? ev.Text)}"),
            TranscriptEventKind.Thinking => new SubagentLine("thinking", Collapse(ev.Text)),
            TranscriptEventKind.User => new SubagentLine("user", Collapse(ev.Text)),
            TranscriptEventKind.System => new SubagentLine("system", Collapse(ev.Text)),
            _ => new SubagentLine("assistant", ev.Text),
        };
    }

    private static string Collapse(string value)
    {
        var flat = value.Replace("\n", " ").Trim();
        return flat.Length > 200 ? flat[..199] + "…" : flat;
    }
}

/// <summary>One rendered line inside an expanded subagent row.</summary>
/// <param name="Kind">user / assistant / thinking / tool_call / tool_result / system.</param>
/// <param name="Text">Line content.</param>
public sealed record SubagentLine(string Kind, string Text);

public sealed record CommandRow(string Id, string State, string Elapsed, string Command)
{
    public override string ToString() => $"{Command} · {State} · {Elapsed}";
}

/// <summary>
/// One row of the plan panel. Kept mutable so a status change updates the existing row
/// instead of rebuilding the list, and so the checkbox in the view has something to set.
/// </summary>
public sealed partial class TodoRow : ObservableObject
{
    public TodoRow(TodoItem item)
    {
        Id = item.Id;
        _content = item.Content;
        Update(item);
    }

    public string Id { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(IsInProgress))]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    [NotifyPropertyChangedFor(nameof(Icon))]
    [NotifyPropertyChangedFor(nameof(Display))]
    private TodoStatus _status;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Display))]
    private string _content;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Display))]
    private string? _activeForm;

    /// <summary>Present-continuous wording, falling back to the task itself.</summary>
    public string Display => Status == TodoStatus.InProgress && !string.IsNullOrWhiteSpace(ActiveForm)
        ? ActiveForm!
        : Content;

    public bool IsCompleted => Status == TodoStatus.Completed;

    public bool IsInProgress => Status == TodoStatus.InProgress;

    public bool IsPending => Status == TodoStatus.Pending;

    /// <summary>Marker matching the console transcript.</summary>
    public string Glyph => TodoDisplay.Glyph(Status);

    /// <summary>Friendly marker for the panel (the console keeps the ASCII one).</summary>
    public string Icon => Status switch
    {
        TodoStatus.Completed => "☑",
        TodoStatus.InProgress => "◐",
        _ => "☐",
    };

    public string StatusText => Status switch
    {
        TodoStatus.Completed => "completed",
        TodoStatus.InProgress => "in progress",
        _ => "pending",
    };

    /// <summary>Pulls a new state into the bound properties.</summary>
    public void Update(TodoItem item)
    {
        Content = item.Content;
        ActiveForm = item.ActiveForm;
        Status = item.Status;
    }
}
