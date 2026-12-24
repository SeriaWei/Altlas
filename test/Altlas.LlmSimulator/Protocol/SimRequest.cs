using System.Text.Json;

namespace Altlas.LlmSimulator.Protocol;

/// <summary>Role of a normalized conversation item.</summary>
public enum SimRole { System, User, Assistant, Tool }

/// <summary>One conversation item, normalized from either wire format.</summary>
public sealed record SimMessage(SimRole Role, string Text);

/// <summary>A function tool declared by the client, with its JSON Schema parameters.</summary>
public sealed record SimTool(string Name, JsonElement Parameters)
{
    public string ParametersJson => Parameters.ValueKind == JsonValueKind.Undefined ? "" : Parameters.GetRawText();
}

/// <summary>Protocol-neutral view of a request. Each wire format parses into this shape.</summary>
public sealed record SimRequest(
    string Model,
    bool Stream,
    bool IncludeUsage,
    int? MaxOutputTokens,
    IReadOnlyList<SimMessage> Messages,
    IReadOnlyList<SimTool> Tools);

/// <summary>Raised for requests the simulator rejects with HTTP 400.</summary>
public sealed class BadRequestException(string message) : Exception(message);
