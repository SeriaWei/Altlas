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
        "Please try to complete the task within the workspace directory, and do not access external directories unless necessary.";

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
