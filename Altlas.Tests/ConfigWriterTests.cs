using Altlas.Host;
using Xunit;

namespace Altlas.Tests;

public class ConfigWriterTests
{
    private const string SampleConfig = """
        {
          "Providers": {
            "foundry": {
              "BaseUrl": "https://example.com/v1",
              "ApiKey": "${FOUNDRY_KEY}",
              "Models": [
                { "Id": "gpt-6-luna", "ThinkingEffort": "low", "Reasoning": true },
                { "Id": "gpt-6-mini" }
              ]
            },
            "other": {
              "BaseUrl": "https://other.example.com/v1",
              "ApiKey": "sk-other",
              "Models": [
                { "Id": "gpt-6-luna" }
              ]
            }
          },
          "DefaultModel": "foundry:gpt-6-luna",
          "CompressionThreshold": 0.55
        }
        """;

    [Fact]
    public void SaveDefaultModel_UpdatesExistingValue()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(path, SampleConfig);

        ConfigWriter.SaveDefaultModel(path, "foundry", "gpt-6-mini");

        var config = ConfigLocator.Load(new ConfigLocation(path, "test"));
        Assert.Equal("foundry:gpt-6-mini", config.DefaultModel);
        // Unrelated settings survive the edit.
        Assert.Equal(0.55, config.CompressionThreshold);
        Assert.Equal("${FOUNDRY_KEY}", config.Providers["foundry"].ApiKey);
    }

    [Fact]
    public void SaveDefaultModel_AddsWhenMissing()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "altlas.json");
        File.WriteAllText(path, """{ "Providers": {} }""");

        ConfigWriter.SaveDefaultModel(path, "openai", "gpt-4o");

        var config = ConfigLocator.Load(new ConfigLocation(path, "test"));
        Assert.Equal("openai:gpt-4o", config.DefaultModel);
    }

    [Fact]
    public void SaveThinkingEffort_WritesSelectedModelOnly()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(path, SampleConfig);

        ConfigWriter.SaveThinkingEffort(path, "foundry", "gpt-6-mini", "max");

        var config = ConfigLocator.Load(new ConfigLocation(path, "test"));
        Assert.Equal("max", config.Providers["foundry"].Models[1].ThinkingEffort);
        // The same model id under another provider is untouched.
        Assert.Null(config.Providers["other"].Models[0].ThinkingEffort);
        // An unrelated model under the same provider is untouched.
        Assert.Equal("low", config.Providers["foundry"].Models[0].ThinkingEffort);
    }

    [Fact]
    public void SaveThinkingEffort_MatchesProviderCaseInsensitively()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(path, SampleConfig);

        ConfigWriter.SaveThinkingEffort(path, "FOUNDRY", "gpt-6-mini", "high");

        var config = ConfigLocator.Load(new ConfigLocation(path, "test"));
        Assert.Equal("high", config.Providers["foundry"].Models[1].ThinkingEffort);
    }

    [Fact]
    public void SaveThinkingEffort_NullRemovesProperty()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(path, SampleConfig);

        ConfigWriter.SaveThinkingEffort(path, "foundry", "gpt-6-luna", null);

        var config = ConfigLocator.Load(new ConfigLocation(path, "test"));
        Assert.Null(config.Providers["foundry"].Models[0].ThinkingEffort);
        Assert.DoesNotContain("ThinkingEffort", File.ReadAllText(path));
    }

    [Fact]
    public void SaveThinkingEffort_UnknownModel_Throws()
    {
        using var dir = TempDirectory.Create();
        var path = Path.Combine(dir.Path, "appsettings.json");
        File.WriteAllText(path, SampleConfig);

        Assert.Throws<InvalidOperationException>(() =>
            ConfigWriter.SaveThinkingEffort(path, "foundry", "missing", "high"));
    }
}
