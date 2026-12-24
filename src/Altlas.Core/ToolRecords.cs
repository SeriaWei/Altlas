using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>Outcome of a single tool invocation.</summary>
public enum ToolOutcome
{
    Success,
    Error,
}

/// <summary>A tool invocation as seen by the observer layer (UI, session history).</summary>
/// <param name="ToolName">Tool name.</param>
/// <param name="ArgumentSummary">One-line, console-friendly summary of the arguments.</param>
/// <param name="Arguments">Raw arguments, or null when unavailable.</param>
/// <param name="Capabilities">The tool's declared behaviour, or null when unknown.</param>
public sealed record ToolCallInfo(
    string ToolName,
    string ArgumentSummary,
    IReadOnlyDictionary<string, object?>? Arguments = null,
    ToolCapabilities? Capabilities = null);

/// <summary>The result of a tool invocation.</summary>
/// <param name="ToolName">Tool name.</param>
/// <param name="Summary">Short display summary.</param>
/// <param name="RawResult">Full result text as returned to the model.</param>
/// <param name="Elapsed">Wall-clock duration.</param>
/// <param name="Outcome">Success / error / denied by policy.</param>
/// <param name="Capabilities">The tool's declared behaviour, or null when unknown.</param>
public sealed record ToolResultInfo(
    string ToolName,
    string Summary,
    string RawResult,
    TimeSpan Elapsed,
    ToolOutcome Outcome,
    ToolCapabilities? Capabilities = null);

/// <summary>
/// Receives structured tool traffic. The session uses it for display events; the UI turns
/// them into console output. Conversation history is written by the agent framework, not
/// from this stream.
/// </summary>
public interface IToolObserver
{
    void OnCall(ToolCallInfo call);
    void OnResult(ToolResultInfo result);
}

/// <summary>
/// Collects the tool calls and results of a single turn. Kept for diagnostics and tests
/// (for example, asserting that an engine rebuild does not register the same observer
/// twice); the conversation history no longer has to be reconstructed from it.
/// </summary>
public sealed class ToolRecorder : IToolObserver
{
    private readonly List<ToolCallInfo> _calls = new();
    private readonly List<ToolResultInfo> _results = new();

    public IReadOnlyList<ToolCallInfo> Calls => _calls;
    public IReadOnlyList<ToolResultInfo> Results => _results;

    /// <summary>Clears both lists (start of a turn).</summary>
    public void BeginTurn()
    {
        _calls.Clear();
        _results.Clear();
    }

    public void OnCall(ToolCallInfo call) => _calls.Add(call);

    public void OnResult(ToolResultInfo result) => _results.Add(result);
}