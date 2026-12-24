using Altlas.Host.Commands;

namespace Altlas.Cli;

/// <summary>What a command handler asks the REPL to do afterwards.</summary>
public enum CommandOutcome
{
    /// <summary>Keep reading input.</summary>
    Continue,

    /// <summary>Leave the REPL.</summary>
    Exit,
}

/// <summary>Everything a command handler may touch.</summary>
/// <param name="Renderer">Console output.</param>
/// <param name="Runtime">Agent/session state.</param>
/// <param name="CancelRequested">Reports whether the user asked to exit (Ctrl+C).</param>
/// <param name="Arguments">Tokens after the command name.</param>
public sealed record CommandContext(
    Altlas.Ui.IRenderer Renderer,
    AgentRuntime Runtime,
    Func<bool> CancelRequested,
    IReadOnlyList<string> Arguments);

/// <summary>A REPL command.</summary>
/// <param name="Name">Primary name (used without a slash too).</param>
/// <param name="Aliases">Additional names.</param>
/// <param name="Summary">One-line help text.</param>
/// <param name="Usage">Argument hint shown in help.</param>
/// <param name="Handler">Implementation.</param>
/// <param name="Complete">Optional Tab completion for the first argument.</param>
public sealed record Command(
    string Name,
    IReadOnlyList<string> Aliases,
    string Summary,
    string Usage,
    Func<CommandContext, Task<CommandOutcome>> Handler,
    Func<string, IEnumerable<string>>? Complete = null)
{
    /// <summary>
    /// Builds a command from the shared <see cref="SlashCommandDefinition"/> catalogue, so its
    /// name, aliases, usage and summary come from the one table both front ends share.
    /// </summary>
    public Command(
        SlashCommandDefinition definition,
        Func<CommandContext, Task<CommandOutcome>> handler,
        Func<string, IEnumerable<string>>? complete = null)
        : this(definition.Name, definition.Aliases, definition.Summary, definition.Usage, handler, complete)
    {
    }

    /// <summary>All names this command answers to.</summary>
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
/// Registry of REPL commands with alias lookup, suggestion for near misses and
/// Tab-completion support.
/// </summary>
public sealed class CommandRegistry
{
    private readonly List<Command> _commands = new();
    private readonly Dictionary<string, Command> _byName = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<Command> Commands => _commands;

    public CommandRegistry Register(Command command)
    {
        _commands.Add(command);
        foreach (var name in command.Names)
            _byName[name] = command;

        return this;
    }

    /// <summary>Finds a command by exact name or alias.</summary>
    public Command? Find(string name) =>
        _byName.TryGetValue(name, out var command) ? command : null;

    /// <summary>
    /// Finds the command whose name is closest to <paramref name="name"/> (Levenshtein
    /// distance &lt;= 2), used to suggest a fix for typos instead of silently sending the
    /// text to the model.
    /// </summary>
    public Command? Suggest(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;

        Command? best = null;
        var bestDistance = int.MaxValue;

        foreach (var candidate in _byName.Keys)
        {
            var distance = Distance(name, candidate);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = _byName[candidate];
            }
        }

        return bestDistance <= 2 ? best : null;
    }

    /// <summary>All command names, for completion.</summary>
    public IEnumerable<string> Names => _commands.SelectMany(c => c.Names).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Levenshtein distance between two short strings.</summary>
    public static int Distance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;

            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}