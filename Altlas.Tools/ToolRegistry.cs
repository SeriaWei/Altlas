using Microsoft.Extensions.AI;
using System.Reflection;
using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;

namespace Altlas.Tools;

/// <summary>
/// Central registry that creates all built-in tools.
/// </summary>
/// <remarks>
/// Every tool is created through <see cref="CreateFunction"/>, which attaches a per-parameter
/// description from <see cref="ParameterDescriptions"/> to the generated JSON schema. Keep that
/// table in sync with the tool methods: adding a parameter to a tool without describing it leaves
/// the model to guess its meaning (see <c>ToolRegistryTests.CreateTools_EverySchemaParameterIsDescribed</c>).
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
    public static IList<ToolRegistration> CreateTools(
        string workingDirectory,
        BackgroundCommandManager? backgroundManager = null,
        SubagentManager? subagentManager = null,
        IReadOnlyDictionary<string, SubagentDefinition>? subagentDefinitions = null)
    {
        var readFileTool = new ReadFileTool(workingDirectory);
        var writeFileTool = new WriteFileTool(workingDirectory);
        var editFileTool = new EditFileTool(workingDirectory);
        var filePatchTool = new FilePatchTool(workingDirectory);
        var executeCommandTool = new ExecuteCommandTool(workingDirectory);
        var grepTool = new GrepTool(workingDirectory);
        var globTool = new GlobTool(workingDirectory);
        var listDirectoryTool = new ListDirectoryTool(workingDirectory);

        var readFile = CreateFunction(
            typeof(ReadFileTool).GetMethod(nameof(ReadFileTool.Read))!,
            readFileTool,
            "ReadFile",
            "Read a file's contents with line numbers. Supports offset/limit for large files. Not for directories — use ListDirectory to list a directory's contents.");

        var writeFile = CreateFunction(
            typeof(WriteFileTool).GetMethod(nameof(WriteFileTool.Write))!,
            writeFileTool,
            "WriteFile",
            "Write content to a file. Creates parent directories if needed.");

        var editFile = CreateFunction(
            typeof(EditFileTool).GetMethod(nameof(EditFileTool.Edit))!,
            editFileTool,
            "EditFile",
            "Replace an exact string in a file. Set replaceAll=true to replace all occurrences.");

        var filePatch = CreateFunction(
            typeof(FilePatchTool).GetMethod(nameof(FilePatchTool.Patch))!,
            filePatchTool,
            "FilePatch",
            "Replace a range of lines (1-based, inclusive) in a file with new content.");

        var executeCommand = CreateFunction(
            typeof(ExecuteCommandTool).GetMethod(nameof(ExecuteCommandTool.Execute))!,
            executeCommandTool,
            "ExecuteCommand",
            "Execute a shell command and return stdout/stderr output.");

        var background = backgroundManager ?? new BackgroundCommandManager(workingDirectory);
        var backgroundCommandTool = new BackgroundCommandTool(background);

        var backgroundStart = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.StartBackground))!,
            backgroundCommandTool,
            "StartBackgroundCommand",
            "Start a shell command in the background so long-running work (builds, tests, dev servers) does not block the conversation. Returns immediately with a task id; read results later with GetBackgroundCommandOutput.");

        var backgroundOutput = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Output))!,
            backgroundCommandTool,
            "GetBackgroundCommandOutput",
            "Read the current state and accumulated stdout/stderr of a background command by id.");

        var backgroundList = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.List))!,
            backgroundCommandTool,
            "ListBackgroundCommands",
            "List all tracked background commands, newest first, with their state and elapsed time.");

        var backgroundKill = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Kill))!,
            backgroundCommandTool,
            "KillBackgroundCommand",
            "Kill a running background command by id, terminating its whole process tree.");

        var backgroundCleanup = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Cleanup))!,
            backgroundCommandTool,
            "CleanupBackgroundCommands",
            "Remove finished background commands from tracking. Running tasks are unaffected.");

        var grep = CreateFunction(
            typeof(GrepTool).GetMethod(nameof(GrepTool.Search))!,
            grepTool,
            "Grep",
            "Search file contents by regex pattern (ripgrep-style). Output format: file:line: content. Invalid regexes return [ERROR].");

        var glob = CreateFunction(
            typeof(GlobTool).GetMethod(nameof(GlobTool.Search))!,
            globTool,
            "Glob",
            "Find files by glob pattern. Supports ** (recursive), *, ?, and {a,b} braces (e.g. \"**/*.cs\", \"{src,tests}/**/*.{cs,js}\").");

        var listDirectory = CreateFunction(
            typeof(ListDirectoryTool).GetMethod(nameof(ListDirectoryTool.List))!,
            listDirectoryTool,
            "ListDirectory",
            "List the files and subdirectories directly inside one directory (like ls), with sizes. Use Glob for recursive pattern searches instead.");

        var registrations = new List<ToolRegistration>
        {
            new(readFile, readFileTool),
            new(writeFile, writeFileTool),
            new(editFile, editFileTool),
            new(filePatch, filePatchTool),
            new(executeCommand, executeCommandTool),
            new(backgroundStart, backgroundCommandTool),
            new(backgroundOutput, backgroundCommandTool),
            new(backgroundList, backgroundCommandTool),
            new(backgroundKill, backgroundCommandTool),
            new(backgroundCleanup, backgroundCommandTool),
            new(grep, grepTool),
            new(glob, globTool),
            new(listDirectory, listDirectoryTool),
        };

        // Register subagent tools when a manager is provided.
        if (subagentManager is not null)
        {
            var definitions = subagentDefinitions ?? new Dictionary<string, SubagentDefinition>();
            var subagentTool = new RunSubagentTool(definitions, subagentManager);

            var startSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Start))!,
                subagentTool,
                "StartSubagent",
                "Start a subagent task in the background. The subagent runs asynchronously and takes a while to complete. " +
                "Returns immediately with a task id. Do NOT poll for the result: when the subagent finishes, its result is " +
                "delivered to you automatically as a system notification, so end your turn (or continue with other work) and wait.");

            var getSubagentResult = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.GetResult))!,
                subagentTool,
                "GetSubagentResult",
                "Get the current state and result of a background subagent task by id. " +
                "Returns immediately - if the task is still running, it returns the current state. " +
                "Normally unnecessary: results are delivered automatically when the subagent finishes. " +
                "Only use this to recover a result that was somehow missed, never as a polling loop.");

            var listSubagents = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.List))!,
                subagentTool,
                "ListSubagents",
                "List all background subagent tasks, newest first, with their state and elapsed time.");

            var cancelSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Cancel))!,
                subagentTool,
                "CancelSubagent",
                "Cancel a running background subagent task by id.");

            registrations.Add(new ToolRegistration(startSubagent, subagentTool));
            registrations.Add(new ToolRegistration(getSubagentResult, subagentTool));
            registrations.Add(new ToolRegistration(listSubagents, subagentTool));
            registrations.Add(new ToolRegistration(cancelSubagent, subagentTool));
        }

        return registrations;
    }

    /// <summary>
    /// Creates a tool function whose JSON schema carries a description for every parameter.
    /// </summary>
    /// <param name="method">The tool method backing the function.</param>
    /// <param name="target">The tool instance to invoke.</param>
    /// <param name="name">The tool name exposed to the model; also the key into <see cref="ParameterDescriptions"/>.</param>
    /// <param name="description">What the tool does. Parameter details belong in <see cref="ParameterDescriptions"/>, not here.</param>
    /// <exception cref="InvalidOperationException">
    /// When <see cref="ParameterDescriptions"/> mentions a parameter the method does not have, which means the
    /// table drifted from the tool signature.
    /// </exception>
    private static AIFunction CreateFunction(
        MethodInfo method,
        object target,
        string name,
        string description)
    {
        ParameterDescriptions.TryGetValue(name, out var table);
        table ??= new Dictionary<string, string>(StringComparer.Ordinal);

        // Surface typos and stale entries at startup instead of silently shipping a schema
        // the model misreads. Parameters the binder supplies itself are never described.
        var bindable = method.GetParameters()
            .Where(p => p.ParameterType != typeof(CancellationToken))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var unknown = table.Keys.Where(key => !bindable.Contains(key)).ToList();
        if (unknown.Count > 0)
            throw new InvalidOperationException(
                $"'{name}' has no parameter(s) {string.Join(", ", unknown.Select(k => $"'{k}'"))} " +
                $"in {nameof(ParameterDescriptions)}. Tool method: {method.Name}.");

        return AIFunctionFactory.Create(method, target, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
            JsonSchemaCreateOptions = new AIJsonSchemaCreateOptions
            {
                ParameterDescriptionProvider = parameter =>
                    table.TryGetValue(parameter.Name ?? string.Empty, out var text) ? text : null,
            },
        });
    }

    /// <summary>
    /// Per-tool, per-parameter descriptions injected into the generated JSON schema, so the model
    /// sees each argument's meaning, accepted values, and default rather than inferring them from
    /// the parameter name. Keyed by tool name, then by parameter name as declared on the tool method.
    ///
    /// Keep this in sync when a tool signature changes: <see cref="CreateFunction"/> rejects entries
    /// that no longer match, and the registry test requires every schema parameter to be described.
    /// <see cref="CancellationToken"/> parameters are bound by the runtime and excluded here.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> ParameterDescriptions =
        new(StringComparer.Ordinal)
        {
            ["ReadFile"] = new(StringComparer.Ordinal)
            {
                ["path"] = "Path to a file (not a directory), relative to the working directory or absolute. To list a directory's contents use ListDirectory instead.",
                ["encoding"] = "Character encoding name for decoding the file, e.g. 'utf-8', 'utf-16', 'gb2312'. Defaults to 'utf-8'.",
                ["offset"] = "0-based index of the first line to read; 0 starts at the top of the file. Defaults to 0.",
                ["limit"] = "Maximum number of lines to return. -1 returns every remaining line, which is the default; prefer a positive value plus offset for large files.",
            },
            ["WriteFile"] = new(StringComparer.Ordinal)
            {
                ["path"] = "File path to write, relative to the working directory or absolute. Parent directories are created as needed.",
                ["content"] = "Complete new contents of the file. Existing contents are replaced entirely, so include any lines that must be preserved.",
            },
            ["EditFile"] = new(StringComparer.Ordinal)
            {
                ["path"] = "File path to edit, relative to the working directory or absolute.",
                ["oldString"] = "Exact text to find, matched literally including whitespace and indentation. Include enough surrounding context to be unique in the file.",
                ["newString"] = "Replacement text, written verbatim in place of oldString.",
                ["replaceAll"] = "Replace every occurrence rather than only the first. Defaults to false; when false and the text matches more than once, the call fails and asks for a more unique oldString.",
            },
            ["FilePatch"] = new(StringComparer.Ordinal)
            {
                ["path"] = "File path to patch, relative to the working directory or absolute.",
                ["startLine"] = "1-based first line of the range to replace. Must be at least 1.",
                ["endLine"] = "1-based last line of the range to replace, inclusive. Must be >= startLine and within the file's line count. Set equal to startLine - 1 is invalid; to insert without deleting, replace a single line and repeat it in newContent.",
                ["newContent"] = "Replacement content for the range. Split on '\\n', so pass '\\n'-separated lines; lines outside the range are preserved unchanged.",
            },
            ["ExecuteCommand"] = new(StringComparer.Ordinal)
            {
                ["command"] = "Shell command to run (PowerShell on Windows, bash elsewhere). Keep it non-interactive: this call blocks until the command exits, so use StartBackgroundCommand for long-running work.",
                ["timeoutSeconds"] = "Seconds before the command and its whole process tree are killed and an error returned. Defaults to 60; 0 or less disables the timeout.",
            },
            ["StartBackgroundCommand"] = new(StringComparer.Ordinal)
            {
                ["command"] = "Shell command to run in the background. Returns immediately with a task id; read the accumulated output later with GetBackgroundCommandOutput.",
            },
            ["GetBackgroundCommandOutput"] = new(StringComparer.Ordinal)
            {
                ["id"] = "Task id returned by StartBackgroundCommand, e.g. 'cmd-001'. ListBackgroundCommands shows the ids currently tracked.",
                ["tail"] = "Return only the last N characters of output. 0, the default, returns everything up to the size cap.",
                ["waitSeconds"] = "Block up to this many seconds for the command to exit, returning as soon as it does. 0, the default, returns immediately. Capped at 300.",
            },
            ["KillBackgroundCommand"] = new(StringComparer.Ordinal)
            {
                ["id"] = "Task id returned by StartBackgroundCommand. Only running tasks can be killed; finished or unknown ids return an error.",
            },
            ["Grep"] = new(StringComparer.Ordinal)
            {
                ["pattern"] = "Regex pattern matched against each line. Invalid regexes return [ERROR] instead of failing the turn.",
                ["path"] = "Directory to search recursively, relative to the working directory or absolute. Defaults to '.' (the working directory).",
                ["include"] = "Glob filter on file paths, e.g. '*.cs', '**/*.cs', or '{src,tests}/**/*.cs'. Defaults to '*' (all files).",
                ["maxResults"] = "Maximum number of matched lines to return, default 50. Raise it only when a truncated result would mislead you.",
                ["showLineNumbers"] = "Prefix each hit with 'file:line: '. Defaults to true; set false for plain content.",
                ["ignoreCase"] = "Case-insensitive matching (grep -i). Defaults to false.",
                ["context"] = "Lines of context to include around each match (grep -C), marked '-' before and '+' after. Defaults to 0.",
                ["filesOnly"] = "Return only the names of files containing a match (grep -l), one per line. Defaults to false.",
            },
            ["Glob"] = new(StringComparer.Ordinal)
            {
                ["pattern"] = "Glob pattern matched against paths relative to the working directory, using '/' separators. Supports '**' (recursive), '*', '?', '{a,b}' brace expansion, and character classes like '[abc]' or '[!abc]'.",
                ["path"] = "Directory to search recursively, relative to the working directory or absolute. Defaults to '.' (the working directory).",
                ["maxResults"] = "Maximum number of file paths to return. Defaults to 50.",
            },
            ["ListDirectory"] = new(StringComparer.Ordinal)
            {
                ["path"] = "Directory to list, relative to the working directory or absolute. Defaults to '.' (the working directory).",
                ["includeHidden"] = "Include hidden entries: names starting with '.' and files/directories carrying the Windows hidden attribute. Defaults to false.",
                ["maxEntries"] = "Maximum number of entries (directories + files) to return. Defaults to 200; omitted entries are reported in the result.",
            },
            ["StartSubagent"] = new(StringComparer.Ordinal)
            {
                ["task"] = "Self-contained instructions for the subagent, including the goal, the files or directories involved, and the expected output. The subagent cannot see the main conversation, so omit nothing it needs.",
                ["agent"] = "Optional. Leave empty (or pass 'general-purpose') to use the built-in default subagent. Only pass a name when a specifically configured subagent is required; an unknown name falls back to the default instead of failing.",
            },
            ["GetSubagentResult"] = new(StringComparer.Ordinal)
            {
                ["id"] = "Task id returned by StartSubagent. Only for recovering a missed result: finished tasks are delivered automatically, so do not call this in a polling loop.",
            },
            ["CancelSubagent"] = new(StringComparer.Ordinal)
            {
                ["id"] = "Task id returned by StartSubagent. Only running tasks can be cancelled; finished or unknown ids return an error.",
            },
        };
}
