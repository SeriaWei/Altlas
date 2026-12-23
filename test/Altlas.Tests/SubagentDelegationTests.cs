using Altlas.Core.Configuration;
using Altlas.Core.Subagents;
using Altlas.Host;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// The main agent can only delegate well if it knows which subagents exist, so the
/// composed system instructions must carry the configured names and descriptions.
/// </summary>
public class SubagentDelegationTests
{
    private static AppConfig ConfigWith(params SubagentDefinition[] definitions)
    {
        var config = new AppConfig
        {
            DefaultModel = "main:default-model",
            CompressionThreshold = 0.7,
            WorkingDirectory = Path.GetTempPath(),
        };

        config.Providers["main"] = new ProviderConfig
        {
            BaseUrl = "https://main.example.com/v1",
            Models = { new ModelEntry { Id = "default-model", Name = "Default" } },
        };

        config.Subagents.AddRange(definitions);
        return config;
    }

    [Fact]
    public void DelegationInstructions_ListConfiguredNamesAndDescriptions()
    {
        var factory = new SubagentFactory(
            ConfigWith(
                new SubagentDefinition { Name = "explorer", Description = "Explores a codebase." },
                new SubagentDefinition { Name = "worker", Description = "Does bulk mechanical edits." }),
            Path.GetTempPath());

        var text = factory.BuildDelegationInstructions();

        Assert.Contains("explorer", text);
        Assert.Contains("Explores a codebase.", text);
        Assert.Contains("worker", text);
        Assert.Contains("Does bulk mechanical edits.", text);
        Assert.Contains("StartSubagent", text);
    }

    [Fact]
    public void DelegationInstructions_DescribeTheBuiltInFallback_WhenNothingIsConfigured()
    {
        var factory = new SubagentFactory(ConfigWith(), Path.GetTempPath());

        var text = factory.BuildDelegationInstructions();

        Assert.Contains("general-purpose", text);
    }

    [Fact]
    public void DelegationInstructions_FlattenMultilineDescriptions()
    {
        var factory = new SubagentFactory(
            ConfigWith(new SubagentDefinition
            {
                Name = "researcher",
                Description = "Finds answers.\nReports sources.",
            }),
            Path.GetTempPath());

        var text = factory.BuildDelegationInstructions();

        Assert.Contains("Finds answers. Reports sources.", text);
    }
}
