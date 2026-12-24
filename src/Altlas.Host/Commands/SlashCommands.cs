namespace Altlas.Host.Commands;

/// <summary>
/// The canonical identity of one slash command: its primary name, aliases, argument hint,
/// and one-line summary. Front ends own the handler (console output vs. a chat timeline),
/// but they all read the names and help text from this single table, so an alias or summary
/// can never drift between the CLI and the GUI.
/// </summary>
/// <param name="Name">Primary name, written without the leading slash.</param>
/// <param name="Aliases">Additional names the command answers to.</param>
/// <param name="Usage">Argument hint shown in help and autocomplete.</param>
/// <param name="Summary">One-line description.</param>
public sealed record SlashCommandDefinition(
    string Name,
    IReadOnlyList<string> Aliases,
    string Usage,
    string Summary)
{
    /// <summary>Every name this command answers to, primary first.</summary>
    public IEnumerable<string> Names
    {
        get
        {
            yield return Name;
            foreach (var alias in Aliases)
                yield return alias;
        }
    }
}

/// <summary>
/// The complete slash-command catalogue. Names are unique across the whole table (aliases
/// included), which is the invariant the old per-front-end tables could not guarantee.
/// </summary>
public static class SlashCommands
{
    public static readonly SlashCommandDefinition Help =
        new("help", ["?"], "", "Show available commands");

    public static readonly SlashCommandDefinition Clear =
        new("clear", ["reset", "new"], "", "Clear the conversation");

    public static readonly SlashCommandDefinition History =
        new("history", ["hist"], "", "Show the conversation history");

    public static readonly SlashCommandDefinition Model =
        new("model", ["m"], "[provider:model]", "Show or switch the model");

    public static readonly SlashCommandDefinition Thinking =
        new("thinking", ["think", "t"], "[level]", "Show or set the reasoning effort");

    public static readonly SlashCommandDefinition Agents =
        new("agents", ["instructions"], "", "Reload instructions from AGENTS.md");

    public static readonly SlashCommandDefinition Subagents =
        new("subagents", ["sub", "sa"], "", "List background subagent tasks");

    public static readonly SlashCommandDefinition Subagent =
        new("subagent", [], "<id> [status|send <msg>|tail|cancel|resume <instructions>]",
            "Inspect, steer, follow, cancel, or resume one subagent task");

    public static readonly SlashCommandDefinition BackgroundCommands =
        new("commands", ["cmds", "bg"], "", "List background commands");

    public static readonly SlashCommandDefinition Context =
        new("context", ["ctx"], "", "Show context window usage");

    public static readonly SlashCommandDefinition Compact =
        new("compact", ["compress"], "[focus]", "Compress the conversation now");

    public static readonly SlashCommandDefinition Tools =
        new("tools", ["tool"], "", "List the tools available to the agent");

    public static readonly SlashCommandDefinition Todo =
        new("todo", ["todos", "plan"], "[done <id>|start <id>|add <text>|clear]",
            "Show the todo list, or edit it without the model");

    public static readonly SlashCommandDefinition Undo =
        new("undo", ["revert"], "", "Undo the file changes made in the last turn");

    public static readonly SlashCommandDefinition Resume =
        new("resume", ["load", "open"], "[id]", "List or resume a saved session");

    public static readonly SlashCommandDefinition Sessions =
        new("sessions", ["ls"], "", "List saved sessions");

    public static readonly SlashCommandDefinition Cwd =
        new("cwd", ["cd", "directory"], "[path]", "Show or switch the working directory");

    public static readonly SlashCommandDefinition Config =
        new("config", ["settings"], "", "Show the active configuration");

    public static readonly SlashCommandDefinition Exit =
        new("exit", ["quit", "q", "bye"], "", "Exit Altlas");

    /// <summary>Every command, in the order help lists them.</summary>
    public static IReadOnlyList<SlashCommandDefinition> All { get; } =
    [
        Help, Clear, History, Model, Thinking, Agents, Subagents, Subagent,
        BackgroundCommands, Context, Compact, Tools, Todo, Undo, Resume, Sessions,
        Cwd, Config, Exit,
    ];

    private static readonly IReadOnlyDictionary<string, SlashCommandDefinition> ByName =
        All
            .SelectMany(command => command.Names.Select(name => (Name: name, Command: command)))
            .ToDictionary(entry => entry.Name, entry => entry.Command, StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolves a name or alias to its command, or null when it is unknown.</summary>
    public static SlashCommandDefinition? Resolve(string name) =>
        ByName.TryGetValue(name, out var command) ? command : null;
}
