using Altlas.Core;
using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Host;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Tests for the per-run model override on subagents: the three-level priority
/// (override > definition > main default), rejection of unknown overrides, and
/// the manager passing the override through to the task.
/// </summary>
public class SubagentModelOverrideTests
{
    private static AppConfig ConfigWith(params (string Provider, string Model)[] models)
    {
        var config = new AppConfig
        {
            DefaultModel = "main:default-model",
            CompressionThreshold = 0.7,
            WorkingDirectory = Path.GetTempPath(),
        };

        foreach (var (provider, model) in models)
        {
            config.Providers[provider] = new ProviderConfig
            {
                BaseUrl = $"https://{provider}.example.com/v1",
                Models =
                {
                    new ModelEntry { Id = model, Name = model, MaxContextTokens = 128_000 },
                },
            };
        }

        // The default model must resolve too, so every config gets a "main" provider.
        config.Providers["main"] = new ProviderConfig
        {
            BaseUrl = "https://main.example.com/v1",
            Models = { new ModelEntry { Id = "default-model", Name = "Default" } },
        };

        return config;
    }

    private static SubagentDefinition Def(string? model = null) => new()
    {
        Name = "test",
        Description = "test agent",
        Model = model,
        MaxTurns = SubagentRunner.DefaultMaxTurns,
        MaxResultChars = SubagentRunner.DefaultMaxResultChars,
    };

    [Fact]
    public void Override_Wins_OverDefinitionAndMainModel()
    {
        var factory = new SubagentFactory(
            ConfigWith(("alpha", "alpha-model"), ("beta", "beta-model")),
            Path.GetTempPath());

        var (model, provider) = factory.ResolveSubagentModel(Def(model: "alpha:alpha-model"), "beta:beta-model");

        Assert.Equal("beta-model", model.Id);
        Assert.Contains("beta.example.com", provider.BaseUrl);
    }

    [Fact]
    public void DefinitionModel_Used_WhenNoOverride()
    {
        var factory = new SubagentFactory(
            ConfigWith(("alpha", "alpha-model")),
            Path.GetTempPath());

        var (model, _) = factory.ResolveSubagentModel(Def(model: "alpha:alpha-model"), null);

        Assert.Equal("alpha-model", model.Id);
    }

    [Fact]
    public void MainModel_Used_WhenNeitherOverrideNorDefinition()
    {
        var factory = new SubagentFactory(ConfigWith(("alpha", "alpha-model")), Path.GetTempPath());

        var (model, _) = factory.ResolveSubagentModel(Def(), modelOverride: null);

        Assert.Equal("default-model", model.Id);
    }

    [Fact]
    public void UnknownOverride_Throws_WithAvailableModels()
    {
        var factory = new SubagentFactory(
            ConfigWith(("alpha", "alpha-model")),
            Path.GetTempPath());

        var ex = Assert.Throws<InvalidOperationException>(
            () => factory.ResolveSubagentModel(Def(), "ghost:ghost-model"));

        Assert.Contains("ghost:ghost-model", ex.Message);
        Assert.Contains("alpha:alpha-model", ex.Message);
    }

    [Fact]
    public void EmptyOverride_FallsBackToDefinition()
    {
        var factory = new SubagentFactory(
            ConfigWith(("alpha", "alpha-model")),
            Path.GetTempPath());

        var (model, _) = factory.ResolveSubagentModel(Def(model: "alpha:alpha-model"), "   ");

        Assert.Equal("alpha-model", model.Id);
    }

    [Fact]
    public void ManagerStart_PassesModelOverride_ToTask()
    {
        var runner = new SubagentRunner((_, _) => Task.FromResult(
            new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false)));
        using var mgr = new SubagentManager(runner);

        var id = mgr.Start(Def(), "the task", modelOverride: "alpha:alpha-model");

        Assert.Equal("alpha:alpha-model", mgr.Get(id)!.ModelOverride);
    }

    [Fact]
    public void StartSubagentTool_RejectsUnknownModel_BeforeStarting()
    {
        var config = ConfigWith(("alpha", "alpha-model"));
        var runner = new SubagentRunner((_, _) => Task.FromResult(
            new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false)));
        using var mgr = new SubagentManager(runner);
        var tool = new StartSubagentTool(
            new Dictionary<string, SubagentDefinition> { ["test"] = Def() },
            mgr,
            config);

        var result = tool.Start("the task", "test", "ghost:ghost-model");

        Assert.Contains("[ERROR]", result);
        Assert.Contains("ghost:ghost-model", result);
        // Nothing was started.
        Assert.Empty(mgr.List());
    }

    [Fact]
    public void StartSubagentTool_StartsWithKnownOverride_AndReportsIt()
    {
        var config = ConfigWith(("alpha", "alpha-model"));
        var runner = new SubagentRunner((_, _) => Task.FromResult(
            new SubagentRunOutcome("done", 1, 0, TimeSpan.Zero, false)));
        using var mgr = new SubagentManager(runner);
        var tool = new StartSubagentTool(
            new Dictionary<string, SubagentDefinition> { ["test"] = Def() },
            mgr,
            config);

        var result = tool.Start("the task", "test", "alpha:alpha-model");

        Assert.Contains("[Started:", result);
        Assert.Contains("model: alpha:alpha-model", result);
        var task = Assert.Single(mgr.List());
        Assert.Equal("alpha:alpha-model", task.ModelOverride);
    }
}
