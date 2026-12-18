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
/// Tool and parameter descriptions are declared on the tool methods themselves with
/// <see cref="System.ComponentModel.DescriptionAttribute"/>, so each tool owns its contract and
/// nothing has to stay in sync with a central table. The registry only supplies the exposed
/// tool name, which may differ from the method name.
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
    public static IList<ToolRegistration> CreateTools(
        string workingDirectory,
        BackgroundCommandManager? backgroundManager = null,
        SubagentManager? subagentManager = null,
        IReadOnlyDictionary<string, SubagentDefinition>? subagentDefinitions = null,
        AppConfig? config = null)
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
            "ReadFile");

        var writeFile = CreateFunction(
            typeof(WriteFileTool).GetMethod(nameof(WriteFileTool.Write))!,
            writeFileTool,
            "WriteFile");

        var editFile = CreateFunction(
            typeof(EditFileTool).GetMethod(nameof(EditFileTool.Edit))!,
            editFileTool,
            "EditFile");

        var filePatch = CreateFunction(
            typeof(FilePatchTool).GetMethod(nameof(FilePatchTool.Patch))!,
            filePatchTool,
            "FilePatch");

        var executeCommand = CreateFunction(
            typeof(ExecuteCommandTool).GetMethod(nameof(ExecuteCommandTool.Execute))!,
            executeCommandTool,
            "ExecuteCommand");

        var background = backgroundManager ?? new BackgroundCommandManager(workingDirectory);
        var backgroundCommandTool = new BackgroundCommandTool(background);

        var backgroundStart = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.StartBackground))!,
            backgroundCommandTool,
            "StartBackgroundCommand");

        var backgroundOutput = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Output))!,
            backgroundCommandTool,
            "GetBackgroundCommandOutput");

        var backgroundList = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.List))!,
            backgroundCommandTool,
            "ListBackgroundCommands");

        var backgroundKill = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Kill))!,
            backgroundCommandTool,
            "KillBackgroundCommand");

        var backgroundCleanup = CreateFunction(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Cleanup))!,
            backgroundCommandTool,
            "CleanupBackgroundCommands");

        var grep = CreateFunction(
            typeof(GrepTool).GetMethod(nameof(GrepTool.Search))!,
            grepTool,
            "Grep");

        var glob = CreateFunction(
            typeof(GlobTool).GetMethod(nameof(GlobTool.Search))!,
            globTool,
            "Glob");

        var listDirectory = CreateFunction(
            typeof(ListDirectoryTool).GetMethod(nameof(ListDirectoryTool.List))!,
            listDirectoryTool,
            "ListDirectory");

        var webFetchTool = new WebFetchTool();

        var webFetch = CreateFunction(
            typeof(WebFetchTool).GetMethod(nameof(WebFetchTool.Fetch))!,
            webFetchTool,
            "WebFetch");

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
            new(webFetch, webFetchTool),
        };

        // Register subagent tools when a manager is provided.
        if (subagentManager is not null)
        {
            var definitions = subagentDefinitions ?? new Dictionary<string, SubagentDefinition>();
            var subagentTool = new RunSubagentTool(definitions, subagentManager, config);

            var startSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Start))!,
                subagentTool,
                "StartSubagent");

            var listSubagents = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.List))!,
                subagentTool,
                "ListSubagents");

            var cancelSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Cancel))!,
                subagentTool,
                "CancelSubagent");

            var messageSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Message))!,
                subagentTool,
                "MessageSubagent");

            var resumeSubagent = CreateFunction(
                typeof(RunSubagentTool).GetMethod(nameof(RunSubagentTool.Resume))!,
                subagentTool,
                "ResumeSubagent");

            registrations.Add(new ToolRegistration(startSubagent, subagentTool));
            registrations.Add(new ToolRegistration(listSubagents, subagentTool));
            registrations.Add(new ToolRegistration(cancelSubagent, subagentTool));
            registrations.Add(new ToolRegistration(messageSubagent, subagentTool));
            registrations.Add(new ToolRegistration(resumeSubagent, subagentTool));
        }

        return registrations;
    }

    /// <summary>
    /// Creates a tool function from a method. The model-facing description and each parameter's
    /// description come from <see cref="System.ComponentModel.DescriptionAttribute"/> on the
    /// method and its parameters; only the exposed name is supplied here.
    /// </summary>
    /// <param name="method">The tool method backing the function.</param>
    /// <param name="target">The tool instance to invoke.</param>
    /// <param name="name">The tool name exposed to the model.</param>
    private static AIFunction CreateFunction(
        MethodInfo method,
        object target,
        string name)
    {
        return AIFunctionFactory.Create(method, target, new AIFunctionFactoryOptions
        {
            Name = name,
        });
    }
}
