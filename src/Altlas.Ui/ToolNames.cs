namespace Altlas.Ui;

/// <summary>
/// Short, human-friendly tool names shown by the console renderers. Internal tool names stay
/// unchanged (they are what the model calls and what a session stores); only the display is
/// shortened. This is presentation vocabulary, so it lives in the UI layer rather than Core.
/// </summary>
public static class ToolNames
{
    private static readonly IReadOnlyDictionary<string, string> ShortNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ReadFile"] = "Read",
            ["EditFile"] = "Edit",
            ["WriteFile"] = "Edit",
            ["FilePatch"] = "Patch",
            ["ExecuteCommand"] = "Shell",
            ["ListDirectory"] = "Dir",
            ["AskQuestion"] = "Ask",
            ["StartBackgroundCommand"] = "BgStart",
            ["GetBackgroundCommandOutput"] = "BgOut",
            ["ListBackgroundCommands"] = "BgList",
            ["KillBackgroundCommand"] = "BgKill",
            ["CleanupBackgroundCommands"] = "BgClean",
            ["StartSubagent"] = "Agent",
            ["ListSubagents"] = "Agents",
            ["CancelSubagent"] = "AgentStop",
            ["MessageSubagent"] = "AgentMsg",
            ["ResumeSubagent"] = "AgentResume",
            ["NotifyParent"] = "Notify",
            ["SwitchWorkingDirectory"] = "Cd",
            ["WebFetch"] = "Fetch",
            ["TodoWrite"] = "Todo",
            ["TodoList"] = "Todos",
        };

    /// <summary>The display name of a tool: a short alias when one exists, else the name itself.</summary>
    public static string ShortName(string toolName) =>
        ShortNames.TryGetValue(toolName, out var shortName) ? shortName : toolName;
}
