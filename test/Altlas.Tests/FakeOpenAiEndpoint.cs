using System.Net.Sockets;
using System.Text;

namespace Altlas.Tests;

/// <summary>
/// Minimal OpenAI-compatible HTTP server used to exercise provider failures without
/// touching the network. Answers the first <c>FailFirst</c> requests with
/// <c>FailStatus</c>/<c>FailBody</c>, then replies with <c>OkBody</c> and 200.
/// </summary>
public sealed class FakeOpenAiEndpoint : IDisposable
{
    private readonly TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private Task? _loop;
    private int _requests;
    private readonly List<IReadOnlyDictionary<string, string>> _requestHeaders = new();

    public FakeOpenAiEndpoint(int failFirst, string failBody, string okBody, int failStatus = 429)
    {
        FailFirst = failFirst;
        FailBody = failBody;
        OkBody = okBody;
        FailStatus = failStatus;
    }

    /// <summary>
    /// When true, every response is an SSE stream (one text chunk then [DONE]) instead of
    /// a JSON body, so the streaming request path can be exercised against real HTTP.
    /// </summary>
    public bool Streaming { get; set; }

    /// <summary>
    /// Raw SSE body used when <see cref="Streaming"/> is set. Null keeps the default
    /// single-text-delta stream.
    /// </summary>
    public string? StreamingBody { get; set; }

    /// <summary>
    /// Delay between SSE events when <see cref="StreamingBody"/> is set, so tests can
    /// observe that data reaches the client before the whole response is written.
    /// </summary>
    public int StreamingEventDelayMs { get; set; }

    /// <summary>Headers of every request the server has received, oldest first.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> RequestHeaders
    {
        get
        {
            lock (_requestHeaders)
                return _requestHeaders.ToArray();
        }
    }

    /// <summary>Headers of the most recent request, or null before the first one.</summary>
    public IReadOnlyDictionary<string, string>? LastRequestHeaders
    {
        get
        {
            lock (_requestHeaders)
                return _requestHeaders.Count == 0 ? null : _requestHeaders[^1];
        }
    }

    /// <summary>How many leading requests are answered with the failure response.</summary>
    public int FailFirst { get; }

    public int FailStatus { get; }

    public string FailBody { get; }

    public string OkBody { get; }

    /// <summary>Number of requests the server has answered.</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>Base URL to hand to the OpenAI client.</summary>
    public string Url => $"http://127.0.0.1:{((System.Net.IPEndPoint)_listener.LocalEndpoint).Port}/v1";

    public void Start()
    {
        _listener.Start();
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return; // listener stopped
            }

            using (client)
            {
                try
                {
                    await HandleAsync(client);
                }
                catch (Exception)
                {
                    // A dropped connection must not take the server down.
                }
            }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var buffer = new byte[8192];
        var head = new StringBuilder();
        var headerEnd = -1;

        // Read until the request head is complete, then drain its declared body so the
        // client is never left writing into a closed socket.
        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, _cts.Token);
            if (read == 0)
                return;

            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            headerEnd = head.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
        }

        var headerText = head.ToString();
        var bodyLength = ParseContentLength(headerText);
        var bodyEnd = headerEnd + 4 + bodyLength;
        var received = head.Length;
        while (received < bodyEnd)
        {
            var read = await stream.ReadAsync(buffer, _cts.Token);
            if (read == 0)
                break;
            received += read;
        }

        lock (_requestHeaders)
            _requestHeaders.Add(ParseHeaders(headerText));

        Interlocked.Increment(ref _requests);

        var fail = Requests <= FailFirst;

        if (Streaming && !fail)
        {
            await WriteStreamingAsync(stream);
            return;
        }

        var payload = Encoding.UTF8.GetBytes(fail ? FailBody : OkBody);
        var status = fail ? $"{FailStatus} Rate Limited" : "200 OK";
        var responseHead = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");

        await stream.WriteAsync(responseHead, _cts.Token);
        await stream.WriteAsync(payload, _cts.Token);
        await stream.FlushAsync(_cts.Token);
    }

    /// <summary>Writes a minimal SSE chat-completions stream: one content delta, then [DONE].</summary>
    private async Task WriteStreamingAsync(NetworkStream stream)
    {
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n" +
            "Cache-Control: no-cache\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, _cts.Token);

        if (StreamingBody is { } bodyText)
        {
            if (StreamingEventDelayMs > 0)
            {
                var events = bodyText.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
                foreach (var eventText in events)
                {
                    var bytes = Encoding.UTF8.GetBytes(eventText + "\n\n");
                    await stream.WriteAsync(bytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    await Task.Delay(StreamingEventDelayMs, _cts.Token);
                }

                return;
            }

            var custom = Encoding.UTF8.GetBytes(bodyText);
            await stream.WriteAsync(custom, _cts.Token);
            await stream.FlushAsync(_cts.Token);
            return;
        }

        const string chunk =
            """
            {"id":"1","object":"chat.completion.chunk","created":0,"model":"test","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":null}]}
            """;
        var body = Encoding.UTF8.GetBytes($"data: {chunk}\n\ndata: [DONE]\n\n");
        await stream.WriteAsync(body, _cts.Token);
        await stream.FlushAsync(_cts.Token);
    }

    private static IReadOnlyDictionary<string, string> ParseHeaders(string headerText)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Only the request head, not any body bytes that arrived in the same read.
        var end = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = end >= 0 ? headerText[..end] : headerText;

        foreach (var line in head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
                result[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        return result;
    }

    private static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line["Content-Length:".Length..].Trim(), out var length))
            {
                return length;
            }
        }

        return 0;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Expected: the accept loop is torn down with the cancellation token.
        }

        _cts.Dispose();
    }
}