using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using Altlas.Core.Logging;

namespace Altlas.Core;

/// <summary>
/// Wraps an <see cref="ITool"/> and reports invocations and results.
///
/// Display goes through the <c>onCall</c>/<c>onResult</c> callbacks (kept for callers
/// that only want console text); structured traffic goes through the optional
/// <see cref="ToolGuard"/>, which also snapshots files before they change.
/// The tool owns its own call/result formatting (<see cref="ITool.FormatCall"/> and
/// <see cref="ITool.FormatResult"/>), with a generic fallback if formatting fails.
/// </summary>
public sealed class ToolCallLogger : DelegatingAIFunction
{
    private readonly ITool _tool;
    private readonly Action<string>? _onCall;
    private readonly Action<string>? _onResult;
    private readonly ToolGuard? _guard;

    public ToolCallLogger(
        ITool tool,
        Action<string>? onCall = null,
        Action<string>? onResult = null,
        ToolGuard? guard = null)
        : base(new ToolFunction(tool))
    {
        _tool = tool;
        _onCall = onCall;
        _onResult = onResult;
        _guard = guard;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken ct)
    {
        // --- Notify observers, confirm flagged commands, snapshot files before mutating ---
        var callSummary = FormatCallSafe(ToolCallArguments.From(arguments));
        var sw = Stopwatch.StartNew();

        if (_guard is not null)
        {
            var denial = await _guard.BeforeInvokeAsync(_tool, callSummary, arguments, ct);
            if (denial is not null)
            {
                sw.Stop();
                Report(_tool.Name, denial, denial, sw.Elapsed, ToolOutcome.Error);
                return denial;
            }
        }
        else
        {
            _onCall?.Invoke($"→ {_tool.Name}({callSummary})");
        }

        // --- Invoke ---
        sw.Restart();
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

            // The most common tool malfunction there is: log the arguments the model
            // actually sent, since the schema alone does not say what went wrong. Full
            // detail, not the display summary — the summary is exactly what hides the
            // parameter the model got wrong.
            Log.Warning("tool",
                "{0} invocation failed (bad arguments): {1} | sent: {2}",
                _tool.Name,
                ex.Message,
                ToolGuard.DescribeArguments(ToolGuard.ToDictionary(arguments)));

            Report(_tool.Name, error, error, sw.Elapsed, ToolOutcome.Error);
            return error;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Log.Info("tool", "{0} was cancelled after {1}", _tool.Name, FormatElapsed(sw.Elapsed));
            Report(_tool.Name, "cancelled", "cancelled", sw.Elapsed, ToolOutcome.Error);
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var error = $"{ex.GetType().Name}: {ex.Message}";

            // An escaping tool exception ends the turn, so this is the record of what ran.
            Log.Error("tool", $"{_tool.Name} threw after {FormatElapsed(sw.Elapsed)}", ex);

            Report(_tool.Name, error, error, sw.Elapsed, ToolOutcome.Error);
            throw;
        }

        sw.Stop();

        // --- Result ---
        var outcome = IsErrorResult(result) ? ToolOutcome.Error : ToolOutcome.Success;
        var display = FormatResultSafe(result);

        // Summary is what the console shows; RawResult is what the model gets. A tool may
        // legitimately blank the display for a successful read/write/edit, but the engine
        // writes RawResult into the session history, so it must keep the real text.
        Report(_tool.Name, display, AsRawText(result), sw.Elapsed, outcome);

        return result;
    }

    private string FormatCallSafe(ToolCallArguments arguments)
    {
        try
        {
            return _tool.FormatCall(arguments) ?? string.Empty;
        }
        catch (Exception ex)
        {
            Log.Warning("tool", "{0} FormatCall failed: {1}", _tool.Name, ex.Message);
            return ToolDisplay.Generic(arguments);
        }
    }

    private string FormatResultSafe(object? result)
    {
        try
        {
            return _tool.FormatResult(result) ?? string.Empty;
        }
        catch (Exception ex)
        {
            Log.Warning("tool", "{0} FormatResult failed: {1}", _tool.Name, ex.Message);
            return ToolDisplay.SummarizeResult(result);
        }
    }

    private void Report(string toolName, string display, string raw, TimeSpan elapsed, ToolOutcome outcome)
    {
        if (_guard is not null)
        {
            _guard.AfterInvoke(toolName, display, raw, elapsed, outcome, _tool.Capabilities);
            return;
        }

        if (string.IsNullOrEmpty(display))
            return;

        _onResult?.Invoke($"← {toolName}: {display} ({FormatElapsed(elapsed)})");
    }

    /// <summary>Full result text as the model receives it, without display truncation.</summary>
    private static string AsRawText(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.String
            => e.GetString() ?? string.Empty,
        _ => result.ToString() ?? string.Empty,
    };

    /// <summary>
    /// Builds a tool error result for argument-binding failures, telling the model
    /// exactly which parameters the tool requires so it can retry correctly.
    /// </summary>
    private string BuildInvocationError(ArgumentException ex)
    {
        var sb = new StringBuilder();
        sb.Append($"[ERROR] Tool '{_tool.Name}' invocation failed: {ex.Message}");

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
            if (JsonSchema.ValueKind == System.Text.Json.JsonValueKind.Object &&
                JsonSchema.TryGetProperty("required", out var required) &&
                required.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return required.EnumerateArray()
                    .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Schema is optional metadata; fall through gracefully.
        }

        return Array.Empty<string>();
    }

    /// <summary>True when the tool signalled a failure through its result text.</summary>
    private static bool IsErrorResult(object? result)
    {
        var text = result switch
        {
            string s => s,
            System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.String => e.GetString(),
            _ => null,
        };

        return text is not null && text.StartsWith("[ERROR]", StringComparison.Ordinal);
    }

    /// <summary>Generic result summary, exposed for tests.</summary>
    internal static string SummarizeResult(object? result) => ToolDisplay.SummarizeResult(result);

    internal static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds < 1000
            ? $"{elapsed.TotalMilliseconds:0}ms"
            : $"{elapsed.TotalSeconds:0.#}s";
}
