namespace Altlas.Core;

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
/// <param name="Path">File path once the streamed arguments reveal it; otherwise null.</param>
/// <param name="Lines">Lines of the payload argument received so far (0 before any content).</param>
/// <param name="Completed">True on the final sample for this call.</param>
/// <param name="CallId">
/// Identifies the streamed call, so parallel calls in one response do not overwrite each
/// other's display. Null when the sample carries no identity and stands for the only call.
/// </param>
public sealed record ToolProgressInfo(
    string ToolName,
    string? Path,
    int Lines,
    bool Completed,
    string? CallId = null);
