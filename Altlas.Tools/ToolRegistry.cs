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
    /// <param name="todos">
    /// Resolves the session's todo list the todo tools edit. A provider (not a list) so a
    /// tool keeps following the session that is open now, through resumes and /clear.
    /// When null the todo tools get a private, unshared list.
    /// </param>
    public static IList<ITool> CreateTools(
        string workingDirectory,
        BackgroundCommandManager? backgroundManager = null,
        SubagentManager? subagentManager = null,
        IReadOnlyDictionary<string, SubagentDefinition>? subagentDefinitions = null,
        AppConfig? config = null,
        Action<string>? onWorkingDirectoryChanged = null,
        IQuestionPrompt? questionPrompt = null,
        Func<TodoList>? todos = null)
        => CreateTools(new WorkspaceContext(workingDirectory), backgroundManager, subagentManager,
            subagentDefinitions, config, onWorkingDirectoryChanged, questionPrompt, todos);

    /// <summary>
    /// Creates all built-in tools bound to a shared <see cref="WorkspaceContext"/>, so a
    /// later directory switch applies to every tool without rebuilding them.
    /// </summary>
    public static IList<ITool> CreateTools(
        WorkspaceContext workspace,
        BackgroundCommandManager? backgroundManager = null,
        SubagentManager? subagentManager = null,
        IReadOnlyDictionary<string, SubagentDefinition>? subagentDefinitions = null,
        AppConfig? config = null,
        Action<string>? onWorkingDirectoryChanged = null,
        IQuestionPrompt? questionPrompt = null,
        Func<TodoList>? todos = null)
    {
        // File tools share one tracker so ReadFile can authorize later Edit/Write/Patch
        // calls in the same session.
        workspace.FileReads ??= new FileReadTracker();

        var background = backgroundManager ?? new BackgroundCommandManager(workspace);

        // The todo tools all edit one list, so the plan the model writes is the plan the
        // user sees in the UI and the one later turns keep updating.
        if (todos is null)
        {
            var own = new TodoList();
            todos = () => own;
        }

        var tools = new List<ITool>
        {
            new ReadFileTool(workspace),
            new WriteFileTool(workspace),
            new EditFileTool(workspace),
            new FilePatchTool(workspace),
            new ExecuteCommandTool(workspace),
            new StartBackgroundCommandTool(background),
            new GetBackgroundCommandOutputTool(background),
            new ListBackgroundCommandsTool(background),
            new KillBackgroundCommandTool(background),
            new CleanupBackgroundCommandsTool(background),
            new GrepTool(workspace),
            new GlobTool(workspace),
            new ListDirectoryTool(workspace),
            new SwitchWorkingDirectoryTool(workspace, onWorkingDirectoryChanged),
            new WebFetchTool(),
            new AskQuestionTool(questionPrompt),
            new TodoWriteTool(todos),
            new TodoAddTool(todos),
            new TodoUpdateTool(todos),
            new TodoListTool(todos),
            new TodoRemoveTool(todos),
            new TodoClearTool(todos),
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
