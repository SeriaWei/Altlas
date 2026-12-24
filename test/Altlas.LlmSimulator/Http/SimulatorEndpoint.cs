using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Altlas.LlmSimulator.Protocol;
using Altlas.LlmSimulator.Simulation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Altlas.LlmSimulator.Http;

/// <summary>
/// The request pipeline shared by both wire formats: log the request, pick a case, render the
/// reply, then answer with JSON or a paced server-sent event stream.
/// </summary>
public sealed class SimulatorEndpoint(RequestLogger log, TokenSimulator tokens, IOptions<SimulatorOptions> options)
{
    // Per-conversation attempt counter, so flaky-429 can fail only the first try of a request.
    private readonly ConcurrentDictionary<string, int> _attempts = new();

    public async Task HandleAsync(HttpContext context, IWireProtocol protocol)
    {
        var id = log.NextId();
        var clock = Stopwatch.StartNew();
        var body = await ReadBodyAsync(context.Request);
        log.LogRequest(id, context.Request, body);

        try
        {
            using var document = ParseBody(body);
            var request = protocol.Parse(document.RootElement);
            var directive = Directive.From(request.Messages);
            if (!SimulatorCases.TryFind(directive.CaseName, out var scenario))
            {
                throw new BadRequestException(
                    $"Unknown simulator case '{directive.CaseName}'. Available: {string.Join(", ", SimulatorCases.All.Select(c => c.Name))}.");
            }

            var attempt = _attempts.AddOrUpdate(ConversationKey(request), 1, (_, n) => n + 1);
            var plan = scenario.Build(new ScenarioContext(request, directive.Parameters, attempt));
            log.LogLine(id, $"route   case={directive.CaseName}{(directive.Explicit ? " (directive)" : " (default)")} " +
                            $"attempt={attempt} stream={request.Stream} messages={request.Messages.Count} tools={request.Tools.Count}");

            if (plan.HttpError is { } httpError)
            {
                await WriteErrorAsync(context, protocol, httpError);
                log.LogLine(id, $"<- {httpError.Status} {httpError.Code} after {clock.Elapsed.TotalSeconds:0.00}s");
                return;
            }

            var reply = tokens.Render(plan, request, protocol.NewResponseId());
            var wire = new WireOptions(
                ReasoningField: directive.Parameters.GetValueOrDefault("field", "reasoning_content"),
                IncludeUsage: request.IncludeUsage);
            var delayMs = ParseDelay(directive) ?? options.Value.TokenDelayMs;

            if (plan.InitialDelayMs > 0)
                await Task.Delay(plan.InitialDelayMs, context.RequestAborted);

            string how;
            if (request.Stream)
            {
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
                var outcome = await StreamAsync(context, protocol, protocol.StreamEvents(reply, wire), plan.StreamError, delayMs);
                how = $"stream events={outcome.Events} pieces={outcome.Pieces} {outcome.Result}";
            }
            else
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(WireJson.Serialize(protocol.Complete(reply, wire)));
                how = "json";
            }

            var usage = reply.Usage;
            log.LogLine(id, $"<- 200 {protocol.Name} {how} finish={reply.FinishReason} " +
                            $"in={usage.InputTokens} out={usage.OutputTokens} reasoning={usage.ReasoningTokens} " +
                            $"{clock.Elapsed.TotalSeconds:0.00}s");
        }
        catch (BadRequestException e)
        {
            await WriteErrorAsync(context, protocol, new HttpFault(400, "invalid_request_error", "invalid_request", e.Message, null));
            log.LogLine(id, $"<- 400 {e.Message}");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            log.LogLine(id, $"<- client went away after {clock.Elapsed.TotalSeconds:0.00}s");
        }
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static JsonDocument ParseBody(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new BadRequestException("Request body is not valid JSON.");
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new BadRequestException("Request body must be a JSON object.");
        }
        return document;
    }

    private static int? ParseDelay(Directive directive) =>
        directive.Parameters.TryGetValue("delay", out var value)
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            ? ms
            : null;

    private static string ConversationKey(SimRequest request)
    {
        var text = request.Model + "\n" + string.Join("\n", request.Messages.Select(m => $"{m.Role}:{m.Text}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    private static async Task<StreamOutcome> StreamAsync(
        HttpContext context,
        IWireProtocol protocol,
        IEnumerable<SseEvent> events,
        StreamFault? fault,
        int delayMs)
    {
        var pieces = 0;
        var written = 0;
        foreach (var ev in events)
        {
            if (ev.Paced)
            {
                if (fault is not null && pieces == fault.AfterPieces)
                {
                    if (fault.Abort)
                    {
                        context.Abort();
                        return new StreamOutcome(written, pieces, "connection dropped by simulator");
                    }

                    await WriteEventAsync(context.Response, protocol.StreamError(fault), context.RequestAborted);
                    return new StreamOutcome(written + 1, pieces, "ended with in-stream error");
                }

                if (delayMs > 0)
                    await Task.Delay(delayMs, context.RequestAborted);
                pieces++;
            }

            await WriteEventAsync(context.Response, ev, context.RequestAborted);
            written++;
        }
        return new StreamOutcome(written, pieces, "completed");
    }

    private static async Task WriteEventAsync(HttpResponse response, SseEvent ev, CancellationToken ct)
    {
        if (ev.Event is not null)
            await response.WriteAsync($"event: {ev.Event}\n", ct);
        await response.WriteAsync($"data: {ev.Data}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task WriteErrorAsync(HttpContext context, IWireProtocol protocol, HttpFault fault)
    {
        context.Response.StatusCode = fault.Status;
        context.Response.ContentType = "application/json";
        if (fault.RetryAfterSeconds is { } seconds)
            context.Response.Headers["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture);
        await context.Response.WriteAsync(WireJson.Serialize(WireJson.ErrorBody(fault)));
    }

    private sealed record StreamOutcome(int Events, int Pieces, string Result);
}
