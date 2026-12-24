using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Altlas.LlmSimulator.Http;

/// <summary>Prints every incoming request in full, followed by one line per routing decision and answer.</summary>
public sealed class RequestLogger(TextWriter output)
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private int _sequence;

    public int NextId() => Interlocked.Increment(ref _sequence);

    public void LogRequest(int id, HttpRequest request, string body)
    {
        var connection = request.HttpContext.Connection;
        var text = new StringBuilder();
        text.AppendLine(new string('=', 88));
        text.AppendLine($"#{id}  {DateTime.Now:HH:mm:ss.fff}  {request.Method} {request.Path}{request.QueryString}  {request.Protocol}");
        text.AppendLine($"scheme:  {request.Scheme}");
        text.AppendLine($"remote:  {connection.RemoteIpAddress}:{connection.RemotePort}");
        text.AppendLine($"trace:   {request.HttpContext.TraceIdentifier}");
        text.AppendLine("-- headers --");
        foreach (var header in request.Headers)
            text.AppendLine($"  {header.Key}: {string.Join(", ", header.Value.ToArray())}");
        text.AppendLine($"-- body ({Encoding.UTF8.GetByteCount(body)} bytes) --");
        text.AppendLine(Pretty(body));
        Write(text.ToString());
    }

    public void LogLine(int id, string message) => Write($"   #{id}  {message}{Environment.NewLine}");

    private static string Pretty(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "(empty)";
        try
        {
            using var document = JsonDocument.Parse(body);
            return JsonSerializer.Serialize(document.RootElement, PrettyOptions);
        }
        catch (JsonException)
        {
            return body;
        }
    }

    private void Write(string text)
    {
        lock (_gate)
        {
            output.Write(text);
            output.Flush();
        }
    }
}
