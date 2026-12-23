using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Host;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The runtime owns the plan and hands it to the tools, so a resumed session, a model
/// switch and a new session all behave the way the front ends assume.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class RuntimeTodoTests
{
    private const string OkBody =
        """
        {"id":"1","object":"chat.completion","created":0,"model":"test","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
        """;

    /// <summary>Builds a runtime against a local endpoint, using the given model ids.</summary>
    private static AgentRuntime NewRuntime(
        FakeOpenAiEndpoint server,
        string tempDir,
        params string[] modelIds)
    {
        var config = new AppConfig { DefaultModel = $"test:{modelIds[0]}" };
        var provider = new ProviderConfig { BaseUrl = server.Url, ApiKey = "test" };
        foreach (var id in modelIds)
            provider.Models.Add(new ModelEntry { Id = id });
        config.Providers["test"] = provider;

        return new AgentRuntime(
            config,
            new ConfigLocation("test.json", "test"),
            new CredentialResolution([], UserAuthStore.Load("missing-test-auth.json")),
            tempDir,
            store: new SessionStore(tempDir));
    }

    [Fact]
    public void Runtime_ExposesTheSessionsPlan_AndTheToolsEditIt()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model");

        var write = (TodoWriteTool)runtime.Tools.Single(t => t.Name == "TodoWrite");
        write.Write([new TodoWriteItem { Content = "From the runtime" }]);

        Assert.Equal("From the runtime", runtime.Todos.Snapshot.Items.Single().Content);
        Assert.Same(runtime.Session.Todos, runtime.Todos);

        // A new session starts a fresh plan, and the tools follow it because they resolve
        // the list per call.
        runtime.NewSession();
        Assert.True(runtime.Todos.Snapshot.IsEmpty);

        write.Write([new TodoWriteItem { Content = "In the new session" }]);
        Assert.Equal("In the new session", runtime.Todos.Snapshot.Items.Single().Content);
    }

    [Fact]
    public async Task FinishedPlan_IsClearedWhenTheTurnEnds()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model");

        runtime.Todos.Add([new TodoInput("Done already")]);
        runtime.Todos.TryUpdate("1", TodoStatus.Completed, content: null, activeForm: null, out _, out _);

        await runtime.Engine.RunTurnAsync("hello");

        Assert.True(runtime.Todos.Snapshot.IsEmpty);
    }

    [Fact]
    public async Task UnfinishedPlan_SurvivesTheTurnEnd()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model");

        runtime.Todos.Add([new TodoInput("Still pending")]);

        await runtime.Engine.RunTurnAsync("hello");

        Assert.Single(runtime.Todos.Snapshot.Items);
    }

    [Fact]
    public void ModelSwitch_KeepsTheSamePlanObject()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model", "second-model");

        runtime.Todos.Add([new TodoInput("Survives the switch")]);
        var before = runtime.Todos;

        Assert.True(runtime.TrySelectModel("test:second-model", out var error), error);

        // Same object, not a copy: the GUI panel and the tools stay attached.
        Assert.Same(before, runtime.Todos);
        Assert.Equal("Survives the switch", runtime.Todos.Snapshot.Items.Single().Content);
    }

    [Fact]
    public async Task ToolsCommand_ShowsToolSourcesAndAvailableBuiltInTools()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model");

        var writer = new StringWriter();
        using var renderer = new Altlas.Ui.SpectreRenderer(Altlas.Ui.ConsoleCapabilities.Plain, writer);
        var history = new Altlas.Ui.HistoryStore(System.IO.Path.Combine(dir.Path, "history.txt"));
        var registry = Altlas.Cli.CommandLibrary.Build(runtime, history);
        var command = registry.Find("tools");
        Assert.NotNull(command);

        await command!.Handler(new Altlas.Cli.CommandContext(renderer, runtime, () => false, []));
        renderer.Flush();

        var output = Altlas.Ui.Ansi.Strip(writer.ToString());
        Assert.Contains("Tools", output);
        Assert.Contains("Source", output);
        Assert.Contains("Built-in", output);
        Assert.Contains("ReadFile", output);
    }

    /// <summary>
    /// Drives the real <c>/todo</c> command through the CLI's command registry, so the
    /// hand-editing path is covered end to end rather than by inspection.
    /// </summary>
    [Fact]
    public async Task TodoCommand_ShowsAndEditsThePlan()
    {
        var dir = TempDirectory.Create();
        using var server = new FakeOpenAiEndpoint(0, "{}", OkBody);
        server.Start();
        using var runtime = NewRuntime(server, dir.Path, "test-model");

        var writer = new StringWriter();
        using var renderer = new Altlas.Ui.SpectreRenderer(Altlas.Ui.ConsoleCapabilities.Plain, writer);

        var history = new Altlas.Ui.HistoryStore(
            System.IO.Path.Combine(dir.Path, "history.txt"));
        var registry = Altlas.Cli.CommandLibrary.Build(runtime, history);

        async Task Run(string expression)
        {
            var parts = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var command = registry.Find(parts[0])!;
            await command.Handler(new Altlas.Cli.CommandContext(
                renderer, runtime, () => false, parts.Skip(1).ToList()));
            renderer.Flush();
        }

        // Nothing yet: the command says so instead of printing an empty table.
        await Run("todo");
        Assert.Contains("empty", Altlas.Ui.Ansi.Strip(writer.ToString()));
        writer.GetStringBuilder().Clear();

        await Run("todo add Write the parser test");
        Assert.Contains("Write the parser test", Altlas.Ui.Ansi.Strip(writer.ToString()));
        Assert.Single(runtime.Todos.Snapshot.Items);
        writer.GetStringBuilder().Clear();

        await Run("todo done 1");
        Assert.Equal(TodoStatus.Completed, runtime.Todos.Snapshot.Items[0].Status);
        Assert.Contains("1/1 completed", Altlas.Ui.Ansi.Strip(writer.ToString()));
        writer.GetStringBuilder().Clear();

        await Run("todo start 1");
        Assert.Equal(TodoStatus.InProgress, runtime.Todos.Snapshot.Items[0].Status);

        await Run("todo clear");
        Assert.True(runtime.Todos.Snapshot.IsEmpty);
    }
}
