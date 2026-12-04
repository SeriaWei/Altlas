using Microsoft.Extensions.AI;
using System.Reflection;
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
    public static IList<AITool> CreateTools(string workingDirectory)
    {
        var readFileTool = new ReadFileTool(workingDirectory);
        var writeFileTool = new WriteFileTool(workingDirectory);
        var editFileTool = new EditFileTool(workingDirectory);
        var filePatchTool = new FilePatchTool(workingDirectory);
        var executeCommandTool = new ExecuteCommandTool(workingDirectory);
        var grepTool = new GrepTool(workingDirectory);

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
            description: "Replace an exact string in a file. Supports replaceAll flag.");

        var filePatch = AIFunctionFactory.Create(
            typeof(FilePatchTool).GetMethod(nameof(FilePatchTool.Patch))!,
            filePatchTool,
            name: "FilePatch",
            description: "Replace a range of lines (1-based, inclusive) in a file with new content.");

        var executeCommand = AIFunctionFactory.Create(
            typeof(ExecuteCommandTool).GetMethod(nameof(ExecuteCommandTool.Execute))!,
            executeCommandTool,
            name: "ExecuteCommand",
            description: "Execute a shell command and return stdout/stderr output.");

        var grep = AIFunctionFactory.Create(
            typeof(GrepTool).GetMethod(nameof(GrepTool.Search))!,
            grepTool,
            name: "Grep",
            description: "Search file contents using a regex pattern. Returns matching lines.");

        return new AITool[]
        {
            readFile,
            writeFile,
            editFile,
            filePatch,
            executeCommand,
            grep,
        };
    }
}
