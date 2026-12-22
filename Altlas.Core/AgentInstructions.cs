namespace Altlas.Core;

/// <summary>
/// Composes the system instructions shared by the main agent and subagents:
/// project AGENTS.md files, then the runtime environment block, then any role-specific
/// instructions.
/// </summary>
public static class AgentInstructions
{
    private const string DefaultRoleInstructions =
        "You are a coding agent. You run inside a minimal framework(Altlas): one loop that sends this conversation to you, " +
        "executes the tools you call, and appends their results.\n" +
        "We do not restrict how you complete the task; your goal is to complete it as efficiently and accurately as possible, " +
        "giving it your best effort.\n" +
        "Please try to complete the task within the workspace directory, and do not access external directories unless necessary.\n" +
        "Read a file with ReadFile before editing or overwriting it; file edit tools reject edits to files that have not been read or that changed since they were last read.";

    /// <summary>
    /// Tells the model when the plan is worth writing down. Without this the tools exist but
    /// are never used, and a long task runs with no visible progress.
    /// </summary>
    private const string TodoInstructions =
        "## Task planning\n" +
        "For any task that takes more than a couple of steps, keep a todo list with the todo tools:\n" +
        "- TodoWrite once, up front, with the whole plan (3-7 items, each a concrete action). Re-send the " +
        "complete list to re-plan; unchanged items keep their id.\n" +
        "- Keep exactly one item in_progress while you work on it, and mark it completed as soon as the " +
        "work is really done (tests run, file saved) - not before, and not in a batch at the end.\n" +
        "- Use TodoAdd for work that turns up mid-task, TodoUpdate to change an item's status, TodoRemove " +
        "to drop one, and TodoList to check what is left.\n" +
        "- The user sees this list live, so it is the cheapest way to show what you are doing and what remains.\n" +
        "Skip the list for a single trivial step: one file read or one quick answer needs no plan.";

    /// <summary>
    /// Builds the instruction text for a working directory. Never throws; missing
    /// AGENTS.md files simply contribute nothing.
    /// </summary>
    /// <param name="workingDirectory">Directory used to discover AGENTS.md and describe the runtime.</param>
    /// <param name="roleInstructions">Optional role-specific text appended last.</param>
    public static string Compose(string workingDirectory, string? roleInstructions = null)
    {
        var parts = new List<string>();
        parts.Add(DefaultRoleInstructions);
        parts.Add(TodoInstructions);
        var agentsMd = AgentsMdLoader.LoadInstructions(workingDirectory);
        if (!string.IsNullOrWhiteSpace(agentsMd))
            parts.Add(agentsMd);

        var environment = EnvironmentInfoBuilder.Build(workingDirectory);
        if (!string.IsNullOrWhiteSpace(environment))
            parts.Add(environment);

        if (!string.IsNullOrWhiteSpace(roleInstructions))
            parts.Add(roleInstructions);

        return string.Join("\n\n", parts);
    }
}
