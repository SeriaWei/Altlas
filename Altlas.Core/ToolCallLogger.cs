using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Wraps an AIFunction and reports tool invocations and results via callbacks,
/// producing short console-friendly summaries. If the underlying tool implements
/// IToolFormatter, its FormatResult method is used instead of the generic truncation.
/// </summary>
public sealed class ToolCallLogger : DelegatingAIFunction
{
    private readonly Action<string>? _onCall;
    private readonly Action<string>? _onResult;
    private readonly IToolFormatter? _formatter;

    public ToolCallLogger(
        AIFunction innerFunction,
        Action<string>? onCall = null,
        Action<string>? onResult = null,
        IToolFormatter? formatter = null)
        : base(innerFunction)
    {
        _onCall = onCall;
        _onResult = onResult;
        _formatter = formatter;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken ct)
    {
        // --- Call summary ---
        var argSummary = SummarizeArguments(arguments);
        _onCall?.Invoke($"→ {Name}({argSummary})");

        // --- Invoke ---
        var sw = Stopwatch.StartNew();
        object? result;
        try
        {
            result = await InnerFunction.InvokeAsync(arguments, ct);
        }
        catch (ArgumentException ex)
        {
            // Argument-binding failures (e.g. the model passed wrong or missing
            // parameter names) are returned as tool error results instead of
            // crashing the whole agent run, so the model can retry with
            // corrected arguments.
            sw.Stop();
            var error = BuildInvocationError(ex);
            _onResult?.Invoke($"← {Name}: 异常 {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            _onResult?.Invoke($"← {Name}: {error.Replace("\r", "").Replace("\n", " ⏎ ")} ({sw.ElapsedMilliseconds}ms)");
            return error;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _onResult?.Invoke($"← {Name}: 异常 {ex.GetType().Name}: {ex.Message} ({sw.ElapsedMilliseconds}ms)");
            throw;
        }
        sw.Stop();

        // --- Result summary ---
        var display = _formatter?.FormatResult(result) ?? SummarizeResult(result);
        if (!string.IsNullOrEmpty(display))
        {
            _onResult?.Invoke($"← {Name}: {display} ({sw.ElapsedMilliseconds}ms)");
        }

        return result;
    }

    /// <summary>
    /// Builds a tool error result for argument-binding failures, telling the model
    /// exactly which parameters the tool requires so it can retry correctly.
    /// </summary>
    private string BuildInvocationError(ArgumentException ex)
    {
        var sb = new StringBuilder();
        sb.Append($"[ERROR] Tool '{Name}' invocation failed: {ex.Message}");

        var required = GetRequiredParameters();
        if (required.Count > 0)
            sb.Append($"\nRequired parameters: {string.Join(", ", required)}");

        return sb.ToString();
    }

    /// <summary>
    /// Extracts the required parameter names from the tool's JSON schema.
    /// </summary>
    private IReadOnlyList<string> GetRequiredParameters()
    {
        try
        {
            if (JsonSchema.ValueKind == JsonValueKind.Object &&
                JsonSchema.TryGetProperty("required", out var required) &&
                required.ValueKind == JsonValueKind.Array)
            {
                return required.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // Schema is optional metadata; fall through gracefully.
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// Compresses function arguments into a single-line summary.
    /// </summary>
    private static string SummarizeArguments(AIFunctionArguments? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return "";

        try
        {
            var json = JsonSerializer.Serialize(arguments);
            var flat = json.Replace("\\n", " ").Replace("\\r", "");
            return flat.Length > 120 ? flat[..120] + "…" : flat;
        }
        catch
        {
            return arguments.Keys.Any() ? string.Join(",", arguments.Keys) : "";
        }
    }

    /// <summary>
    /// Generic result summary — used when the tool doesn't implement IToolFormatter.
    /// </summary>
    internal static string SummarizeResult(object? result)
    {
        if (result is null)
            return "(null)";

        if (result is System.Text.Json.JsonElement je)
        {
            if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                return SummarizeString(je.GetString() ?? "");
            return $"(JsonElement:{je.ValueKind})";
        }

        if (result is not string str)
            return $"({result.GetType().Name})";

        return SummarizeString(str);
    }

    private static string SummarizeString(string str)
    {
        if (str is null) return "";
        var singleLine = str.Replace("\r", "").Replace("\n", " ⏎ ");
        var lines = str.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var preview = singleLine.Length > 150 ? singleLine[..150] + "…" : singleLine;
        return lines > 1 ? $"{preview}  (共{lines}行)" : preview;
    }
}
