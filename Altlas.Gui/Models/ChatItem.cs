using System.Collections.ObjectModel;
using Altlas.Markdown;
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

/// <summary>
/// Base for streamed Markdown content (assistant answers and reasoning). The shared parser
/// turns chunks into completed blocks that are rendered once and kept frozen, while
/// <see cref="TailBlock"/> carries only the open tail that still changes.
/// </summary>
public abstract partial class MarkdownChatItem : ChatItem
{
    private readonly IncrementalMarkdownParser _parser = new();
    private readonly List<MarkdownBlock> _completed = new();
    private bool _dirty;

    protected MarkdownChatItem() => Id = NextId();

    /// <summary>Completed blocks, appended in order and never updated again.</summary>
    public ObservableCollection<MarkdownBlockItem> Blocks { get; } = new();

    /// <summary>The open tail block (including an unterminated line), or null when idle.</summary>
    [ObservableProperty]
    private MarkdownBlock? _tailBlock;

    /// <summary>Appends a streamed chunk to the parser (cheap; UI commit is throttled).</summary>
    public void Append(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        foreach (var ev in _parser.Write(chunk))
        {
            if (ev.Kind == MarkdownEventKind.Completed && ev.Block.Kind != MarkdownBlockKind.Blank)
                _completed.Add(ev.Block);
        }

        _dirty = true;
    }

    /// <summary>Moves completed blocks into the transcript and refreshes the tail preview.</summary>
    public void Commit()
    {
        if (!_dirty)
            return;

        _dirty = false;

        foreach (var block in _completed)
            Blocks.Add(new MarkdownBlockItem(block));
        _completed.Clear();

        TailBlock = _parser.Preview;
    }

    /// <summary>Flushes the parser and freezes the final block.</summary>
    public virtual void Finish()
    {
        foreach (var ev in _parser.Flush())
        {
            if (ev.Kind == MarkdownEventKind.Completed && ev.Block.Kind != MarkdownBlockKind.Blank)
                _completed.Add(ev.Block);
        }

        _dirty = true;
        Commit();
        TailBlock = null;
    }

    /// <summary>Loads a complete Markdown document (session replay) in one go.</summary>
    public void SetMarkdown(string markdown)
    {
        Append(markdown);
        Finish();
    }
}

/// <summary>An assistant answer rendered as Markdown, streamed block by block.</summary>
public sealed partial class AssistantMessageItem : MarkdownChatItem
{
    [ObservableProperty]
    private bool _isStreaming;

    public override void Finish()
    {
        base.Finish();
        IsStreaming = false;
    }
}

/// <summary>A collapsed reasoning ("thinking") block that streams as Markdown.</summary>
public sealed partial class ThinkingItem : MarkdownChatItem
{
    public ThinkingItem()
    {
        IsStreaming = true;
    }

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private bool _isExpanded;

    public override void Finish()
    {
        base.Finish();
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
