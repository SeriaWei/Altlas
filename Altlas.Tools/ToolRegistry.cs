using Microsoft.Extensions.AI;
using System.Reflection;
using Altlas.Core;
using Altlas.Core.Configuration;

namespace Altlas.Tools;

/// <summary>
/// Central registry that creates all built-in tools.
/// </summary>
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
    public static IList<ToolRegistration> CreateTools(
        string workingDirectory,
        BackgroundCommandManager? backgroundManager = null)
    {
        var readFileTool = new ReadFileTool(workingDirectory);
        var writeFileTool = new WriteFileTool(workingDirectory);
        var editFileTool = new EditFileTool(workingDirectory);
        var filePatchTool = new FilePatchTool(workingDirectory);
        var executeCommandTool = new ExecuteCommandTool(workingDirectory);
        var grepTool = new GrepTool(workingDirectory);
        var globTool = new GlobTool(workingDirectory);

        var readFile = AIFunctionFactory.Create(
            typeof(ReadFileTool).GetMethod(nameof(ReadFileTool.Read))!,
            readFileTool,
            name: "ReadFile",
            description: "Read a file's contents with line numbers. Supports offset/limit for large files.");

        var writeFile = AIFunctionFactory.Create(
            typeof(WriteFileTool).GetMethod(nameof(WriteFileTool.Write))!,
            writeFileTool,
            name: "WriteFile",
            description: "Write content to a file. Creates parent directories if needed.");

        var editFile = AIFunctionFactory.Create(
            typeof(EditFileTool).GetMethod(nameof(EditFileTool.Edit))!,
            editFileTool,
            name: "EditFile",
            description: "Replace an exact string in a file. Required parameters: path, oldString, newString. Set replaceAll=true to replace all occurrences.");

        var filePatch = AIFunctionFactory.Create(
            typeof(FilePatchTool).GetMethod(nameof(FilePatchTool.Patch))!,
            filePatchTool,
            name: "FilePatch",
            description: "Replace a range of lines (1-based, inclusive) in a file with new content. Required parameters: path, startLine, endLine, newContent.");

        var executeCommand = AIFunctionFactory.Create(
            typeof(ExecuteCommandTool).GetMethod(nameof(ExecuteCommandTool.Execute))!,
            executeCommandTool,
            name: "ExecuteCommand",
            description: "Execute a shell command and return stdout/stderr output.");

        var background = backgroundManager ?? new BackgroundCommandManager(workingDirectory);
        var backgroundCommandTool = new BackgroundCommandTool(background);

        var backgroundStart = AIFunctionFactory.Create(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.StartBackground))!,
            backgroundCommandTool,
            name: "StartBackgroundCommand",
            description: "Start a shell command in the background so long-running work (builds, tests, dev servers) does not block the conversation. Returns immediately with a task id; read results later with GetBackgroundCommandOutput.");

        var backgroundOutput = AIFunctionFactory.Create(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Output))!,
            backgroundCommandTool,
            name: "GetBackgroundCommandOutput",
            description: "Read the current state and accumulated stdout/stderr of a background command by id. Pass tail>0 for only the last N characters, or waitSeconds>0 to block until the command exits (bounded, returns early when it finishes).");

        var backgroundList = AIFunctionFactory.Create(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.List))!,
            backgroundCommandTool,
            name: "ListBackgroundCommands",
            description: "List all tracked background commands, newest first, with their state and elapsed time.");

        var backgroundKill = AIFunctionFactory.Create(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Kill))!,
            backgroundCommandTool,
            name: "KillBackgroundCommand",
            description: "Kill a running background command by id, terminating its whole process tree.");

        var backgroundCleanup = AIFunctionFactory.Create(
            typeof(BackgroundCommandTool).GetMethod(nameof(BackgroundCommandTool.Cleanup))!,
            backgroundCommandTool,
            name: "CleanupBackgroundCommands",
            description: "Remove finished background commands from tracking. Running tasks are unaffected.");

        var grep = AIFunctionFactory.Create(
            typeof(GrepTool).GetMethod(nameof(GrepTool.Search))!,
            grepTool,
            name: "Grep",
            description: "Search file contents by regex pattern (ripgrep-style). Output format: file:line: content. Optional: include (file glob filter, e.g. \"**/*.cs\"), ignoreCase (-i), context (lines around match, -C), filesOnly (-l, list files only). Invalid regexes return [ERROR].");

        var glob = AIFunctionFactory.Create(
            typeof(GlobTool).GetMethod(nameof(GlobTool.Search))!,
            globTool,
            name: "Glob",
            description: "Find files by glob pattern. Supports ** (recursive), * , ?, and {a,b} braces (e.g. \"**/*.cs\", \"{src,tests}/**/*.{cs,js}\").");

        return new ToolRegistration[]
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
        };
    }
}
