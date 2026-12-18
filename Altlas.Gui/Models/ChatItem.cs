using CommunityToolkit.Mvvm.ComponentModel;

namespace Altlas.Gui.Models;

/// <summary>Base class for one row in the chat transcript.</summary>
public abstract partial class ChatItem : ObservableObject
{
    /// <summary>Monotonic id, used for stable list keys.</summary>
    public long Id { get; init; }

    private static long _counter;
    protected static long NextId() => Interlocked.Increment(ref _counter);
}

/// <summary>A user prompt.</summary>
public sealed partial class UserMessageItem : ChatItem
{
    public UserMessageItem(string text)
    {
        Id = NextId();
        Text = text;
    }

    public string Text { get; }
}

/// <summary>An assistant answer rendered as Markdown. Streams by growing <see cref="Markdown"/>.</summary>
public sealed partial class AssistantMessageItem : ChatItem
{
    private readonly System.Text.StringBuilder _draft = new();

    public AssistantMessageItem() => Id = NextId();

    [ObservableProperty]
    private string _markdown = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    /// <summary>Appends a streamed chunk to the draft (does not notify).</summary>
    public void Append(string chunk) => _draft.Append(chunk);

    /// <summary>Commits the draft to the bound <see cref="Markdown"/> property.</summary>
    public void Commit()
    {
        if (_draft.Length == 0)
            return;
        Markdown = _draft.ToString();
    }

    /// <summary>Marks streaming finished and flushes any remaining text.</summary>
    public void Finish()
    {
        Commit();
        IsStreaming = false;
    }
}

/// <summary>A collapsed reasoning ("thinking") block that streams.</summary>
public sealed partial class ThinkingItem : ChatItem
{
    private readonly System.Text.StringBuilder _draft = new();

    public ThinkingItem()
    {
        Id = NextId();
        IsStreaming = true;
    }

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private bool _isExpanded;

    public void Append(string chunk) => _draft.Append(chunk);

    public void Commit()
    {
        if (_draft.Length == 0)
            return;
        Text = _draft.ToString();
    }

    public void Finish()
    {
        Commit();
        IsStreaming = false;
    }
}

/// <summary>Lifecycle of a tool card.</summary>
public enum ToolCallState
{
    Running,
    Success,
    Error,
}

/// <summary>A tool invocation card. Filled from a <c>ToolResultInfo</c> when it returns.</summary>
public sealed partial class ToolCallItem : ChatItem
{
    public ToolCallItem(string toolName, string argumentSummary)
    {
        Id = NextId();
        ToolName = toolName;
        ArgumentSummary = argumentSummary;
        State = ToolCallState.Running;
    }

    public string ToolName { get; }
    public string ArgumentSummary { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDone))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private ToolCallState _state;

    [ObservableProperty]
    private string? _resultSummary;

    [ObservableProperty]
    private string? _rawResult;

    [ObservableProperty]
    private string? _elapsedText;

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>True once a result has arrived (drives the spinner vs. status icon).</summary>
    public bool IsDone => State != ToolCallState.Running;

    /// <summary>Right-aligned status shown in the header, next to the state glyph.</summary>
    public string StatusText => State switch
    {
        ToolCallState.Running => "running…",
        ToolCallState.Success => ElapsedText ?? string.Empty,
        ToolCallState.Error => $"failed · {ElapsedText}".TrimEnd(' ', '·'),
        _ => string.Empty,
    };

    public void Complete(string summary, string raw, TimeSpan elapsed, ToolOutcome outcome)
    {
        ResultSummary = summary;
        RawResult = raw;
        ElapsedText = FormatElapsed(elapsed);
        State = outcome == ToolOutcome.Success ? ToolCallState.Success : ToolCallState.Error;
    }

    private static string FormatElapsed(TimeSpan e) =>
        e.TotalMilliseconds < 1000 ? $"{e.TotalMilliseconds:0}ms"
        : e.TotalSeconds < 60 ? $"{e.TotalSeconds:0.#}s"
        : $"{(int)e.TotalMinutes}m{e.Seconds:00}s";
}

/// <summary>A system notice (command output, warnings, subagent completions).</summary>
public sealed partial class SystemMessageItem : ChatItem
{
    public SystemMessageItem(string text, SystemNoticeKind kind)
    {
        Id = NextId();
        Text = text;
        Kind = kind;
    }

    /// <summary>Mutable so a live countdown (the 429 retry notice) can tick in place.</summary>
    [ObservableProperty]
    private string _text;

    public SystemNoticeKind Kind { get; }
}

public enum SystemNoticeKind
{
    Info,
    Success,
    Warning,
    Error,
}
