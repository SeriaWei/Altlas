namespace Altlas.Core;

/// <summary>How a streamed payload is measured for display.</summary>
public enum ToolProgressUnit
{
    /// <summary>Lines of content received so far.</summary>
    Lines,

    /// <summary>Characters of content received so far.</summary>
    Chars,
}

/// <summary>
/// Declares how a tool's streamed arguments should be observed before the tool is invoked.
/// </summary>
/// <remarks>
/// The observation itself happens at the HTTP layer, because only the raw SSE stream sees the
/// argument deltas; by the time the tool runs, its arguments are complete. What the tool owns
/// is the knowledge of which argument names the call's subject (shown on the call line) and
/// which argument carries the payload to measure. A tool without a spec is ignored by live
/// progress entirely.
/// </remarks>
/// <param name="SubjectKey">Argument naming the call's subject, shown on the streamed call line.</param>
/// <param name="PayloadKey">String argument whose content is counted as it arrives.</param>
/// <param name="Unit">What the payload count means.</param>
public sealed record ToolProgressSpec(
    string SubjectKey,
    string PayloadKey,
    ToolProgressUnit Unit = ToolProgressUnit.Lines);

/// <summary>
/// A live progress sample for a tool call whose arguments are still streaming from the
/// model.
/// </summary>
/// <remarks>
/// This is emitted from the HTTP layer before the tool is ever invoked. The arguments
/// are not complete and nothing has touched the file yet, so the value is display-only:
/// it must not be recorded as an edit that happened, and the real call still arrives
/// through <see cref="IToolObserver"/> once the model has finished the arguments.
/// </remarks>
/// <param name="ToolName">Tool the model is calling.</param>
/// <param name="Subject">
/// The call's subject (its file path, command, URL…) once the streamed arguments reveal it;
/// otherwise null.
/// </param>
/// <param name="Count">Units of the payload argument received so far (0 before any content).</param>
/// <param name="Completed">True on the final sample for this call.</param>
/// <param name="Unit">What <paramref name="Count"/> measures.</param>
/// <param name="CallId">
/// Identifies the streamed call, so parallel calls in one response do not overwrite each
/// other's display. Null when the sample carries no identity and stands for the only call.
/// </param>
public sealed record ToolProgressInfo(
    string ToolName,
    string? Subject,
    int Count,
    bool Completed,
    ToolProgressUnit Unit = ToolProgressUnit.Lines,
    string? CallId = null);
