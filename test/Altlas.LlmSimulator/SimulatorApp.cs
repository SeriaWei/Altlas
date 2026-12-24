using Altlas.LlmSimulator.Http;
using Altlas.LlmSimulator.Protocol;
using Altlas.LlmSimulator.Simulation;
using Microsoft.AspNetCore.Http;

namespace Altlas.LlmSimulator;

/// <summary>Builds the simulator host. Kept separate from Program so tests can start it in-process.</summary>
public static class SimulatorApp
{
    public const string DefaultUrl = "http://127.0.0.1:5187";

    /// <param name="args">Host arguments, e.g. <c>--urls http://127.0.0.1:5187 --Simulator:TokenDelayMs=0</c>.</param>
    /// <param name="output">Where request dumps go. Defaults to the console.</param>
    public static WebApplication Create(string[] args, TextWriter? output = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(builder.Configuration["urls"] ?? DefaultUrl);

        builder.Services.Configure<SimulatorOptions>(builder.Configuration.GetSection("Simulator"));
        builder.Services.AddSingleton<TextWriter>(output ?? Console.Out);
        builder.Services.AddSingleton<RequestLogger>();
        builder.Services.AddSingleton<TokenSimulator>();
        builder.Services.AddSingleton<SimulatorEndpoint>();

        var app = builder.Build();

        app.MapPost("/v1/chat/completions", (HttpContext http, SimulatorEndpoint sim) =>
            sim.HandleAsync(http, new ChatCompletionsProtocol()));
        app.MapPost("/v1/responses", (HttpContext http, SimulatorEndpoint sim) =>
            sim.HandleAsync(http, new ResponsesProtocol()));
        app.MapGet("/sim/cases", () => SimulatorCases.All.Select(c => new { c.Name, c.Description }));

        return app;
    }

    public static string Banner(IEnumerable<string> urls)
    {
        var lines = new List<string>
        {
            "Altlas LLM simulator",
            $"  listening: {string.Join(", ", urls)}",
            "  POST /v1/chat/completions   Chat Completions (stream or not)",
            "  POST /v1/responses          Responses API (stream or not)",
            "  GET  /sim/cases             list simulated cases",
            "",
            "Pick a case with [sim:<case>] in the latest user message, e.g.",
            "  \"[sim:tool-call] what's the weather in Shanghai?\"",
            "  \"[sim:reasoning field=thinking delay=40] explain\"   (field= renames the chat reasoning field)",
            "",
            "Cases:",
        };
        lines.AddRange(SimulatorCases.All.Select(c => $"  {c.Name,-18} {c.Description}"));
        return string.Join(Environment.NewLine, lines);
    }
}
