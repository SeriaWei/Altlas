using Microsoft.Extensions.AI;
using Altlas.Core;

namespace Altlas.Ui;

/// <summary>
/// Replays a persisted conversation through the renderer so resuming a session shows the
/// actual messages (user prompts, assistant answers, and tool traffic) instead of only a
/// count. A resumed session looks like one you watched happen.
/// </summary>
public static class HistoryRenderer
{
    public static void RenderHistory(this IRenderer renderer, IEnumerable<ChatMessage> messages)
    {
        // A persisted session is stored as plain text: SessionStore flattens tool calls and
        // results into "[call ...]" / "[result ...]" lines, so resuming replays each message's
        // text by role. Assistant text that contains tool lines still renders (expanded) as an
        // answer block; tool-role messages become result lines so nothing is hidden.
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
