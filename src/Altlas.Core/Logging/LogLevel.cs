namespace Altlas.Core.Logging;

/// <summary>
/// Severity of a log entry. Ordered from least to most severe; a sink only receives
/// entries at or above the configured level.
/// </summary>
public enum LogLevel
{
    /// <summary>
    /// Tracing detail: every tool call with its arguments, every model request, token
    /// counts, compression decisions. Useful when reproducing a bug; noisy for normal use.
    /// </summary>
    Debug = 0,

    /// <summary>
    /// Milestones: startup, model selection, turn start/end, session save, subagent
    /// completion. The default level — enough to reconstruct what happened.
    /// </summary>
    Info = 1,

    /// <summary>
    /// Something unexpected that was recovered from: a failed compaction, a rate-limit
    /// retry, an unreadable session file, a missing API key.
    /// </summary>
    Warning = 2,

    /// <summary>A failure that ended an operation. Carries the exception and stack.</summary>
    Error = 3,

    /// <summary>Logging disabled. Every entry is dropped.</summary>
    None = 4,
}