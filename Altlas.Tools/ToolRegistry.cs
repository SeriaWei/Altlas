using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// Central registry that creates all built-in tools.
/// </summary>
/// <remarks>
/// Tool and parameter descriptions are declared on the tool methods themselves with
/// <see cref="System.ComponentModel.DescriptionAttribute"/>, so each tool owns its contract,
/// display formatting, and execution; nothing has to stay in sync with a central table.
/// Each entry is one model-visible tool: classes that expose several actions register one
/// <see cref="ITool"/> per action.
/// </remarks>
public static class ToolRegistry
{
    /// <summary>
    /// Creates all built-in tools for the given working directory.
    /// </summary>
    /// <param name="workingDirectory">Directory the file and shell tools operate in.</param>
    /// <param name="backgroundManager">
    /// Background command manager to register with. When null one is created and owned by
    /// nobody, so callers that must stop stray processes on shutdown should pass their own.
    /// </param>
    /// <param name="subagentManager">
    /// Manager for background subagent tasks. When null, subagent tools are not registered.
    /// </param>
    /// <param name="subagentDefinitions">
    /// Named subagent definitions available for delegation. When null, a default
    /// general-purpose subagent is used.
    /// </param>
    /// <param name="config">
    /// Optional configuration used to validate per-run model overrides. When null,
    /// an unknown model is reported by the factory at run time instead.
    /// </param>
    public static IList<ITool> CreateTools(
        string workingDirectory,
        BackgroundCommandManager? backgroundManager = null,
        SubagentManager? subagentManager = null,
        IReadOnlyDictionary<string, SubagentDefinition>? subagentDefinitions = null,
        AppConfig? config = null)
    {
        var background = backgroundManager ?? new BackgroundCommandManager(workingDirectory);

        var tools = new List<ITool>
        {
            new ReadFileTool(workingDirectory),
            new WriteFileTool(workingDirectory),
            new EditFileTool(workingDirectory),
            new FilePatchTool(workingDirectory),
            new ExecuteCommandTool(workingDirectory),
            new StartBackgroundCommandTool(background),
            new GetBackgroundCommandOutputTool(background),
            new ListBackgroundCommandsTool(background),
            new KillBackgroundCommandTool(background),
            new CleanupBackgroundCommandsTool(background),
            new GrepTool(workingDirectory),
            new GlobTool(workingDirectory),
            new ListDirectoryTool(workingDirectory),
            new WebFetchTool(),
        };

        // Register subagent tools when a manager is provided.
        if (subagentManager is not null)
        {
            var definitions = subagentDefinitions ?? new Dictionary<string, SubagentDefinition>();
            tools.Add(new StartSubagentTool(definitions, subagentManager, config));
            tools.Add(new ListSubagentsTool(definitions, subagentManager, config));
            tools.Add(new CancelSubagentTool(definitions, subagentManager, config));
            tools.Add(new MessageSubagentTool(definitions, subagentManager, config));
            tools.Add(new ResumeSubagentTool(definitions, subagentManager, config));
        }

        return tools;
    }
}
