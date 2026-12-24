using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Altlas.Core;

/// <summary>
/// Base class for method-backed tools. Parameter binding, JSON schema generation, defaults,
/// and the binding-error behavior still come from <see cref="AIFunctionFactory"/> over an
/// annotated method; the base class exposes that method as an <see cref="ITool"/> and
/// provides default display formatters.
/// </summary>
public abstract class ToolBase : ITool
{
    private readonly AIFunction _binder;

    /// <summary>
    /// Creates a tool bound to <paramref name="methodName"/> on the derived type. The
    /// method must be public, instance, and carry the model-facing <c>[Description]</c>
    /// attributes and parameters.
    /// </summary>
    protected ToolBase(string name, string methodName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var method = GetType().GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            ?? throw new InvalidOperationException(
                $"Tool '{GetType().Name}' declares no public instance method '{methodName}'.");

        _binder = AIFunctionFactory.Create(method, this,
            new AIFunctionFactoryOptions { Name = name });
    }

    public string Name => _binder.Name;

    public string Description => _binder.Description ?? string.Empty;

    public JsonElement JsonSchema => _binder.JsonSchema;

    /// <inheritdoc/>
    public virtual string FormatCall(ToolCallArguments arguments) => ToolDisplay.Generic(arguments);

    /// <inheritdoc/>
    public virtual string FormatResult(object? result) => ToolDisplay.SummarizeResult(result);

    /// <inheritdoc/>
    public virtual ToolProgressSpec? Progress => null;

    /// <inheritdoc/>
    public virtual ToolCapabilities Capabilities => ToolCapabilities.ReadOnly;

    /// <inheritdoc/>
    public virtual CommandSafetyResult? AnalyzeCommand(
        IReadOnlyDictionary<string, object?> arguments,
        WorkspaceContext workspace) => null;

    /// <inheritdoc/>
    public ValueTask<object?> ExecuteAsync(ToolInvocation invocation, CancellationToken ct = default)
    {
        var token = invocation.CancellationToken == default ? ct : invocation.CancellationToken;
        return _binder.InvokeAsync(invocation.ToFunctionArguments(), token);
    }
}
