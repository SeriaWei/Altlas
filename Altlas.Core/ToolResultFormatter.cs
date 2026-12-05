namespace Altlas.Core;

/// <summary>
/// Implemented by tools that want to control how their results are displayed
/// in the console. Tools that don't implement this interface get a generic
/// truncated preview.
/// </summary>
public interface IToolFormatter
{
    /// <summary>
    /// Formats the tool result for console display.
    /// Return an empty string to suppress output (e.g. for successful read/write).
    /// </summary>
    string FormatResult(object? result);
}

/// <summary>
/// Pairs an AITool with its optional result formatter.
/// </summary>
public sealed record ToolRegistration(
    Microsoft.Extensions.AI.AITool Tool,
    IToolFormatter? Formatter);
