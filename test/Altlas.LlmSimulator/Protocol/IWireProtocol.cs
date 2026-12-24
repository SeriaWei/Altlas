using System.Text.Json;
using Altlas.LlmSimulator.Simulation;

namespace Altlas.LlmSimulator.Protocol;

/// <summary>Output-side knobs that only change how a reply is spelled on the wire.</summary>
public sealed record WireOptions(string ReasoningField, bool IncludeUsage);

/// <summary>One server-sent event. Paced events are token pieces and receive the token delay.</summary>
public sealed record SseEvent(string? Event, string Data, bool Paced = false);

/// <summary>Translates one HTTP wire format to and from the protocol-neutral simulator model.</summary>
public interface IWireProtocol
{
    string Name { get; }

    string NewResponseId();

    SimRequest Parse(JsonElement root);

    IEnumerable<SseEvent> StreamEvents(RenderedReply reply, WireOptions options);

    SseEvent StreamError(StreamFault fault);

    object Complete(RenderedReply reply, WireOptions options);
}
