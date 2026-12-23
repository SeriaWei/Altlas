using Microsoft.Extensions.AI;
using Altlas.Core;

namespace Altlas.Ui;

/// <summary>
/// Replays a persisted conversation through the renderer so resuming a session shows the
/// actual messages (user prompts, assistant answers, thinking, and tool traffic) instead of
/// only a count. A resumed session looks like one you watched happen.
/// </summary>
public static class HistoryRenderer
{
    /// <summary>
    /// Renders a loaded session. Newer sessions carry a display transcript captured from the
    /// live turn; older sessions fall back to the message history.
    /// </summary>
    public static void RenderSession(this IRenderer renderer, SessionManager session)
    {
        if (session.Transcript.Count > 0)
            renderer.RenderTranscript(session.Transcript);
        else
            renderer.RenderHistory(session.OriginalHistory);

        // The plan survives a resume, so show it up front instead of making the user ask.
        var todos = session.Todos.Snapshot;
        if (!todos.IsEmpty)
        {
            renderer.WriteLine();
            renderer.TodoList(todos, detailed: true);
        }
    }

    /// <summary>Replays structured display events in the order they appeared live.</summary>
    public static void RenderTranscript(this IRenderer renderer, IEnumerable<TranscriptEvent> events)
    {
        foreach (var ev in events)
        {
            switch (ev.Kind)
            {
                case TranscriptEventKind.User:
                    renderer.WriteLine();
                    renderer.WriteLine($"{renderer.Theme.Prompt}{ev.Text}");
                    break;

                case TranscriptEventKind.Assistant:
                    renderer.AnswerChunk(ev.Text);
                    renderer.AnswerEnded();
                    break;

                case TranscriptEventKind.Thinking:
                    renderer.ThinkingStarted();
                    renderer.ThinkingChunk(ev.Text);
                    renderer.ThinkingEnded();
                    break;

                case TranscriptEventKind.ToolCall:
                    renderer.ToolCall(ev.ToolName ?? "tool", ev.Text);
                    break;

                case TranscriptEventKind.ToolResult:
                    // Match the live observer: successful tools with nothing to say are silent.
                    if (string.IsNullOrEmpty(ev.Summary) && ev.Outcome == ToolOutcome.Success)
                        break;
                    renderer.ToolResult(
                        ev.ToolName ?? "tool",
                        ev.Summary ?? string.Empty,
                        TimeSpan.FromMilliseconds(ev.ElapsedMilliseconds),
                        ev.Outcome);
                    break;

                case TranscriptEventKind.System:
                    renderer.Info(ev.Text);
                    break;
            }
        }

        renderer.Flush();
    }

    /// <summary>
    /// Replays flattened message text. Kept for sessions saved before display events existed.
    /// </summary>
    public static void RenderHistory(this IRenderer renderer, IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            var role = message.Role.Value;
            var text = string.IsNullOrWhiteSpace(message.Text)
                ? SessionManager.Describe(message)
                : message.Text;

            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                renderer.WriteLine();
                renderer.WriteLine($"{renderer.Theme.Prompt}{text}");
            }
            else if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                renderer.AnswerChunk(text);
                renderer.AnswerEnded();
            }
            else if (role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                renderer.ToolResult("tool", text, TimeSpan.Zero, ToolOutcome.Success);
            }
            else
            {
                renderer.Info($"[{role}] {text}");
            }
        }

        renderer.Flush();
    }
}
