namespace Altlas.Core;

/// <summary>
/// Behavioural metadata a tool declares about itself, so the invocation pipeline can react to
/// it without knowing concrete tool names. This is the single source of truth for whether a
/// call may change files (and therefore needs an <c>/undo</c> snapshot) or may run a process
/// (and therefore needs command confirmation).
/// </summary>
public sealed record ToolCapabilities
{
    /// <summary>A tool that only reads; nothing to snapshot or confirm.</summary>
    public static ToolCapabilities ReadOnly { get; } = new();

    /// <summary>True when a call can modify files at the paths it names.</summary>
    public bool MutatesFiles { get; init; }

    /// <summary>True when a call runs a shell command that the sandbox may need to confirm.</summary>
    public bool RunsCommand { get; init; }

    /// <summary>
    /// True when a call starts or stops background processes. Such a tool changes runtime
    /// state but names no command and no file path, so it is reported as mutating but is
    /// neither snapshotted nor confirmed.
    /// </summary>
    public bool ChangesProcesses { get; init; }

    /// <summary>True when a call reads or edits the session's todo list.</summary>
    public bool IsTodoList { get; init; }

    /// <summary>True when the tool can change files or process state.</summary>
    public bool IsMutating => MutatesFiles || RunsCommand || ChangesProcesses;
}
