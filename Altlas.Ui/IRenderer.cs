using Altlas.Core;

namespace Altlas.Ui;

/// <summary>Everything the welcome banner needs to know about the running session.</summary>
/// <param name="Title">Product name.</param>
/// <param name="Version">Version string.</param>
/// <param name="Model">Display name of the active model.</param>
/// <param name="ModelRef">Full <c>provider:model</c> reference.</param>
/// <param name="Thinking">Active thinking effort, or "off".</param>
/// <param name="WorkingDirectory">Absolute working directory.</param>
/// <param name="ConfigPath">Config file actually loaded.</param>
/// <remarks>
/// Deliberately narrow: the banner only carries the session identity. The tool inventory and
/// the AGENTS.md report are reachable on demand (<c>/tools</c>, <c>/agents</c>), so they are
/// not repeated on every start.
/// </remarks>
public sealed record BannerInfo(
    string Title,
    string Version,
    string Model,
    string ModelRef,
    string Thinking,
    string WorkingDirectory,
    string ConfigPath);

/// <summary>
/// The console UI contract. The REPL talks only to this interface, which makes the
/// whole presentation layer swappable and testable (see <see cref="SpectreRenderer"/>
/// for the terminal implementation).
/// </summary>
public interface IRenderer : IDisposable
{
    /// <summary>True when a real terminal is attached (input can be read).</summary>
    bool Interactive { get; }

    ConsoleCapabilities Capabilities { get; }

    Theme Theme { get; }

    // --- Layout ---

    /// <summary>Prints the welcome banner.</summary>
    void Banner(BannerInfo info);

    /// <summary>Prints a titled horizontal rule.</summary>
    void Rule(string title);

    /// <summary>Prints a simple table.</summary>
    void Table(string? title, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows);

    // --- Turn lifecycle ---

    /// <summary>Called before a turn starts; enables the idle spinner.</summary>
    void TurnStarted();

    /// <summary>Called after a turn ends; stops the spinner.</summary>
    void TurnEnded();

    /// <summary>
    /// Temporarily suspends the idle spinner and live activity lines while a modal prompt
    /// (such as command confirmation) owns the terminal. Dispose to resume activity.
    /// </summary>
    IDisposable BeginPrompt();

    /// <summary>Opens the reasoning block.</summary>
    void ThinkingStarted();

    /// <summary>Streams one chunk of reasoning text (rendered as Markdown, dimmed).</summary>
    void ThinkingChunk(string chunk);

    /// <summary>Closes the reasoning block.</summary>
    void ThinkingEnded();

    /// <summary>Streams one chunk of answer text (rendered as Markdown incrementally).</summary>
    void AnswerChunk(string chunk);

    /// <summary>Flushes any buffered answer output.</summary>
    void AnswerEnded();

    // --- Tools ---

    /// <summary>Announces a tool invocation.</summary>
    void ToolCall(string toolName, string argumentSummary);

    /// <summary>
    /// Shows live progress for a tool call whose arguments are still streaming, before the
    /// tool is invoked: the call line as soon as the file name is known, then a counter
    /// below it that visibly increments as the payload arrives. The real
    /// <see cref="ToolCall"/> for that invocation prints nothing, since its line is already
    /// on screen.
    /// </summary>
    void ToolProgress(ToolProgressInfo progress);

    /// <summary>Reports a tool result.</summary>
    void ToolResult(string toolName, string summary, TimeSpan elapsed, ToolOutcome outcome);

    /// <summary>
    /// Reports the session's todo list after it changed. Called for every change, whether
    /// the model made it through a tool or the list was restored from a session; the
    /// renderer decides how much to draw (<paramref name="detailed"/> is true when the
    /// model just changed the plan through a todo tool and the user should see the items,
    /// false for a quiet status refresh).
    /// </summary>
    void TodoList(TodoSnapshot todos, bool detailed);

    /// <summary>
    /// Announces a rate-limit retry. An ANSI terminal gets a live countdown on one line
    /// ("retry 1/5 in 5s" redrawn every tick until the wait elapses); anything else gets
    /// the static one-line notice.
    /// </summary>
    void RateLimitRetry(RateLimitRetryInfo info);

    // --- Messages ---

    void Info(string message);
    void Success(string message);
    void Warn(string message);
    void Error(string message);

    /// <summary>Writes raw text without decoration (no trailing newline).</summary>
    void Write(string text);

    /// <summary>Writes a line of plain text.</summary>
    void WriteLine(string text = "");

    /// <summary>Flushes buffered output.</summary>
    void Flush();
}