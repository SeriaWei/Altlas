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

    public FakeOpenAiEndpoint(int failFirst, string failBody, string okBody, int failStatus = 429)
    {
        FailFirst = failFirst;
        FailBody = failBody;
        OkBody = okBody;
        FailStatus = failStatus;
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
        var received = headerEnd + 4;
        while (received < bodyLength)
        {
            var read = await stream.ReadAsync(buffer, _cts.Token);
            if (read == 0)
                break;
            received += read;
        }

        Interlocked.Increment(ref _requests);

        var fail = Requests <= FailFirst;
        var payload = Encoding.UTF8.GetBytes(fail ? FailBody : OkBody);
        var status = fail ? $"{FailStatus} Rate Limited" : "200 OK";
        var responseHead = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");

        await stream.WriteAsync(responseHead, _cts.Token);
        await stream.WriteAsync(payload, _cts.Token);
        await stream.FlushAsync(_cts.Token);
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