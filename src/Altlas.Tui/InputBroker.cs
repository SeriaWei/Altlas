using Altlas.Ui;

namespace Altlas.Tui;

/// <summary>
/// Hands line reads from worker threads (the REPL loop, approval and question prompts that
/// run inside a turn) to the single UI thread that owns the input box.
/// </summary>
/// <remarks>
/// A <see cref="Read"/> call blocks its caller until the UI completes the request. Requests
/// form a stack: the REPL's read sits at the bottom, and a priority read (<c>ignoreWake</c>,
/// used for approvals and questions) is pushed on top. Only the top request is active. When a
/// request is resolved, the one underneath becomes active and keeps its own draft.
/// </remarks>
public sealed class InputBroker : IPrompt
{
    private readonly object _gate = new();
    private readonly List<PromptRequest> _stack = new();
    private long _nextId;
    private bool _wakePending;
    private bool _closed;

    /// <summary>Raised after the active request changes. May fire on any thread.</summary>
    public event Action? Changed;

    /// <summary>Live status suffix shown beside the prompt (for example running subagents).</summary>
    public Func<string>? StatusProvider { get; set; }

    /// <summary>Footer text shown below the input box.</summary>
    public Func<PromptFooter>? FooterProvider { get; set; }

    /// <summary>
    /// Host confirmation UI (a modal dialog). Null keeps callers on the line-based fallback.
    /// May be called from any thread and must block until the user answers.
    /// </summary>
    public Func<string, IReadOnlyList<string>, bool, bool?>? ConfirmHandler { get; set; }

    /// <summary>Ctrl+P: cycles to the next configured model.</summary>
    public Action? CycleModelRequested { get; set; }

    /// <summary>
    /// ESC while a turn is running. Returns true when the turn was interrupted; otherwise ESC
    /// cancels the active read.
    /// </summary>
    public Func<bool>? EscapeRequested { get; set; }

    /// <summary>Snapshot of the active request, or null when nothing is waiting for input.</summary>
    public PromptState? Active
    {
        get
        {
            lock (_gate)
            {
                if (_stack.Count == 0)
                    return null;

                var top = _stack[^1];
                return new PromptState(top.Id, top.Prompt, top.Draft, top.Complete, top.IgnoreWake);
            }
        }
    }

    /// <summary>
    /// Waits until the UI submits, cancels, or the read is interrupted by <see cref="Wake"/>.
    /// Must not be called from the UI thread.
    /// </summary>
    /// <param name="ignoreWake">
    /// True for a priority read that must not be interrupted by background wake-ups
    /// (approvals and questions).
    /// </param>
    public LineRead Read(string prompt, Func<string, IEnumerable<string>>? complete = null, string? initialText = null, bool ignoreWake = false)
    {
        var request = new PromptRequest(Interlocked.Increment(ref _nextId), prompt, complete, initialText ?? string.Empty, ignoreWake);

        bool changed;
        lock (_gate)
        {
            if (_closed)
                return new LineRead(LineReadStatus.Eof, string.Empty);

            _stack.Add(request);
            changed = Settle();
        }

        if (changed)
            Changed?.Invoke();

        return request.Completion.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asks the active REPL read to return <see cref="LineReadStatus.Interrupted"/> so the loop
    /// can process a background event. Pending until a non-priority read is active.
    /// </summary>
    public void Wake()
    {
        bool changed;
        lock (_gate)
        {
            _wakePending = true;
            changed = Settle();
        }

        if (changed)
            Changed?.Invoke();
    }

    /// <summary>Submits the active request with <paramref name="text"/>.</summary>
    public void Submit(string text) => Resolve(LineReadStatus.Submitted, text);

    /// <summary>Cancels the active request (Ctrl+C, or ESC when no turn is running).</summary>
    public void CancelActive() => Resolve(LineReadStatus.Cancelled, string.Empty);

    /// <summary>Ends input (Ctrl+D on an empty line). Later reads return Eof immediately.</summary>
    public void EndInput()
    {
        lock (_gate)
            _closed = true;

        Resolve(LineReadStatus.Eof, string.Empty);
    }

    /// <summary>Records the text typed so far, so an interrupted or nested read can restore it.</summary>
    public void SetDraft(string text)
    {
        lock (_gate)
        {
            if (_stack.Count > 0)
                _stack[^1].Draft = text;
        }
    }

    /// <summary>Shows the host's confirmation dialog, if one is attached.</summary>
    public bool? Confirm(string title, IReadOnlyList<string> lines, bool defaultYes = false) =>
        ConfirmHandler?.Invoke(title, lines, defaultYes);

    /// <summary>
    /// Routes ESC: a running turn gets the interrupt first; otherwise the active read is cancelled.
    /// </summary>
    public void HandleEscape()
    {
        if (EscapeRequested?.Invoke() == true)
            return;

        CancelActive();
    }

    private void Resolve(LineReadStatus status, string text)
    {
        bool changed;
        lock (_gate)
        {
            if (_stack.Count == 0)
                return;

            var top = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            top.Completion.TrySetResult(new LineRead(status, text));
            changed = Settle();
        }

        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Applies a pending wake to the top request when it is a non-priority read. Must be called
    /// under <see cref="_gate"/>. Returns true when the stack changed.
    /// </summary>
    private bool Settle()
    {
        var changed = false;
        while (_wakePending && _stack.Count > 0 && !_stack[^1].IgnoreWake)
        {
            var top = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            top.Completion.TrySetResult(new LineRead(LineReadStatus.Interrupted, top.Draft));
            _wakePending = false;
            changed = true;
        }

        if (_closed)
        {
            while (_stack.Count > 0)
            {
                var top = _stack[^1];
                _stack.RemoveAt(_stack.Count - 1);
                top.Completion.TrySetResult(new LineRead(LineReadStatus.Eof, string.Empty));
                changed = true;
            }
        }

        return changed;
    }

    private sealed class PromptRequest
    {
        public PromptRequest(long id, string prompt, Func<string, IEnumerable<string>>? complete, string draft, bool ignoreWake)
        {
            Id = id;
            Prompt = prompt;
            Complete = complete;
            Draft = draft;
            IgnoreWake = ignoreWake;
        }

        public long Id { get; }
        public string Prompt { get; }
        public Func<string, IEnumerable<string>>? Complete { get; }
        public string Draft { get; set; }
        public bool IgnoreWake { get; }
        public TaskCompletionSource<LineRead> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>What the UI needs to draw the active request.</summary>
/// <param name="Id">Identifies the request; a change means a different prompt is active.</param>
/// <param name="Prompt">Label shown before the input.</param>
/// <param name="Draft">Text to show when the request becomes active.</param>
/// <param name="Complete">Tab completion source, if any.</param>
/// <param name="IgnoreWake">True for approval and question prompts.</param>
public sealed record PromptState(
    long Id,
    string Prompt,
    string Draft,
    Func<string, IEnumerable<string>>? Complete,
    bool IgnoreWake);
