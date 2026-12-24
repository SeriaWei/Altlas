using Altlas.LlmSimulator;
using Microsoft.AspNetCore.Builder;

namespace Altlas.LlmSimulator.Tests;

/// <summary>Runs the simulator in-process on a random loopback port and keeps its console output.</summary>
public sealed class SimulatorServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private SimulatorServer(WebApplication app, StringWriter output)
    {
        _app = app;
        Output = output;
        Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>Everything the simulator printed: request dumps and routing lines.</summary>
    public StringWriter Output { get; }

    public HttpClient Http { get; }

    public string BaseUrl => _app.Urls.First();

    public static async Task<SimulatorServer> StartAsync()
    {
        var output = new StringWriter();
        var app = SimulatorApp.Create(
            ["--urls", "http://127.0.0.1:0", "--Simulator:TokenDelayMs=0", "--Logging:LogLevel:Default=Warning"],
            output);
        await app.StartAsync();
        return new SimulatorServer(app, output);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
