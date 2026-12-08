using Altlas.Core.Configuration;
using System.Text.Json;
using Xunit;

namespace Altlas.Tests;

public class ModelConfigTests
{
    [Fact]
    public void ModelEntry_DefaultValues_AreCorrect()
    {
        var entry = new ModelEntry { Id = "test-model" };
        Assert.Equal("test-model", entry.Id);
        Assert.Equal(128_000, entry.EffectiveMaxContextTokens);
        Assert.Equal("test-model", entry.DisplayName);
    }

    [Fact]
    public void ModelEntry_DisplayName_FallsBackToId()
    {
        var entry = new ModelEntry { Id = "gpt-4o" };
        Assert.Equal("gpt-4o", entry.DisplayName);

        entry.Name = "GPT-4o";
        Assert.Equal("GPT-4o", entry.DisplayName);
    }

    [Fact]
    public void ModelEntry_CustomMaxContextTokens()
    {
        var entry = new ModelEntry { Id = "deepseek-chat", MaxContextTokens = 65536 };
        Assert.Equal(65_536, entry.EffectiveMaxContextTokens);
    }

    [Fact]
    public void ProviderConfig_DefaultValues_AreCorrect()
    {
        var provider = new ProviderConfig();
        Assert.Equal(string.Empty, provider.BaseUrl);
        Assert.Equal(string.Empty, provider.ApiKey);
        Assert.Equal("openai-completions", provider.Api);
        Assert.Empty(provider.Headers);
        Assert.Empty(provider.Models);
    }

    [Fact]
    public void AppConfig_DefaultValues_AreCorrect()
    {
        var config = new AppConfig();
        Assert.Empty(config.Providers);
        Assert.Equal(string.Empty, config.DefaultModel);
        Assert.Equal(0.7, config.CompressionThreshold);
        Assert.Equal(Environment.CurrentDirectory, config.WorkingDirectory);
    }

    [Fact]
    public void AppConfig_CanDeserializeFromJson()
    {
        var json = """
        {
          "Providers": {
            "openai": {
              "BaseUrl": "https://api.openai.com/v1",
              "ApiKey": "sk-test",
              "Headers": {},
              "Models": [
                { "Id": "gpt-4o", "MaxContextTokens": 128000 },
                { "Id": "gpt-4o-mini" }
              ]
            },
            "deepseek": {
              "BaseUrl": "https://api.deepseek.com/v1",
              "ApiKey": "sk-ds",
              "Headers": { "X-Custom": "value" },
              "Models": [
                { "Id": "deepseek-chat", "MaxContextTokens": 65536 }
              ]
            }
          },
          "DefaultModel": "openai:gpt-4o",
          "CompressionThreshold": 0.8,
          "WorkingDirectory": "/tmp"
        }
        """;

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var config = JsonSerializer.Deserialize<AppConfig>(json, options)!;

        Assert.Equal(2, config.Providers.Count);
        Assert.True(config.Providers.ContainsKey("openai"));
        Assert.True(config.Providers.ContainsKey("deepseek"));

        var openai = config.Providers["openai"]!;
        Assert.Equal("https://api.openai.com/v1", openai.BaseUrl);
        Assert.Equal("sk-test", openai.ApiKey);
        Assert.Equal(2, openai.Models.Count);
        Assert.Equal("gpt-4o", openai.Models[0].Id);
        Assert.Equal(128_000, openai.Models[0].EffectiveMaxContextTokens);
        Assert.Equal(128_000, openai.Models[1].EffectiveMaxContextTokens);

        var deepseek = config.Providers["deepseek"]!;
        Assert.Equal("value", deepseek.Headers["X-Custom"]);
        Assert.Single(deepseek.Models);
        Assert.Equal(65_536, deepseek.Models[0].EffectiveMaxContextTokens);

        Assert.Equal("openai:gpt-4o", config.DefaultModel);
        Assert.Equal(0.8, config.CompressionThreshold);
        Assert.Equal("/tmp", config.WorkingDirectory);
    }

    [Fact]
    public void ResolveModel_ProviderColonModel_Format()
    {
        var config = new AppConfig();
        config.Providers["openai"] = new ProviderConfig
        {
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = "sk-test",
            Models = new List<ModelEntry>
            {
                new() { Id = "gpt-4o" },
                new() { Id = "gpt-4o-mini" },
            },
        };

        var resolved = config.ResolveModel("openai:gpt-4o");
        Assert.NotNull(resolved);
        Assert.Equal("gpt-4o", resolved!.Id);
    }

    [Fact]
    public void ResolveModel_BareModelId_SearchesAllProviders()
    {
        var config = new AppConfig();
        config.Providers["openai"] = new ProviderConfig
        {
            Models = new List<ModelEntry> { new() { Id = "gpt-4o" } },
        };
        config.Providers["deepseek"] = new ProviderConfig
        {
            Models = new List<ModelEntry> { new() { Id = "deepseek-chat" } },
        };

        var resolved = config.ResolveModel("deepseek-chat");
        Assert.NotNull(resolved);
        Assert.Equal("deepseek-chat", resolved!.Id);
    }

    [Fact]
    public void ResolveModel_DisplayName_Matches()
    {
        var config = new AppConfig();
        config.Providers["openai"] = new ProviderConfig
        {
            Models = new List<ModelEntry> { new() { Id = "gpt-4o", Name = "GPT-4 Omni" } },
        };

        Assert.NotNull(config.ResolveModel("GPT-4 Omni"));
        Assert.NotNull(config.ResolveModel("openai:gpt-4o"));
        Assert.Null(config.ResolveModel("nonexistent"));
    }

    [Fact]
    public void ResolveModelWithProvider_ReturnsBoth()
    {
        var config = new AppConfig();
        config.Providers["openai"] = new ProviderConfig
        {
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = "sk-test",
            Headers = new Dictionary<string, string> { ["X-Test"] = "1" },
            Models = new List<ModelEntry> { new() { Id = "gpt-4o", MaxContextTokens = 64000 } },
        };

        var resolved = config.ResolveModelWithProvider("openai:gpt-4o");
        Assert.NotNull(resolved);
        Assert.Equal("gpt-4o", resolved!.Value.Model.Id);
        Assert.Equal(64_000, resolved.Value.Model.EffectiveMaxContextTokens);
        Assert.Equal("https://api.openai.com/v1", resolved.Value.Provider.BaseUrl);
        Assert.Equal("sk-test", resolved.Value.Provider.ApiKey);
        Assert.Equal("1", resolved.Value.Provider.Headers["X-Test"]);
    }

    [Fact]
    public void ModelEntry_ReasoningAndThinkingEffort()
    {
        var entry = new ModelEntry { Id = "gpt-6-luna", Reasoning = true, ThinkingEffort = "high" };
        Assert.True(entry.Reasoning);
        Assert.Equal("high", entry.ThinkingEffort);

        var plain = new ModelEntry { Id = "gpt-4o" };
        Assert.False(plain.Reasoning);
        Assert.Null(plain.ThinkingEffort);
    }

    [Fact]
    public void ModelEntry_SupportsReasoningEffort_Deserializes()
    {
        var json = """
        {
          "Providers": {
            "modelscope": {
              "BaseUrl": "https://example.com/v1",
              "ApiKey": "key",
              "Compat": { "SupportsDeveloperRole": false },
              "Models": [{
                "Id": "deepseek-chat",
                "Reasoning": true,
                "SupportsReasoningEffort": ["off", "low", "high", "max"],
                "MaxTokens": 65536
              }]
            }
          }
        }
        """;

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var config = JsonSerializer.Deserialize<AppConfig>(json, options)!;

        var provider = config.Providers["modelscope"]!;
        Assert.False(provider.Compat!.SupportsDeveloperRole);

        var model = provider.Models[0];
        Assert.Equal(new[] { "off", "low", "high", "max" }, model.SupportsReasoningEffort);
        Assert.Equal(new[] { "off", "low", "high", "max" }, model.ThinkingEfforts);
        Assert.Equal(new[] { "off", "low", "high", "max" }, model.ThinkingEffortChoices);
        Assert.Equal(65_536, model.MaxTokens);
    }

    [Fact]
    public void ModelEntry_ThinkingEfforts_FallsBackToBuiltIn()
    {
        var entry = new ModelEntry { Id = "gpt-4o" };

        Assert.Null(entry.SupportsReasoningEffort);
        Assert.Equal(ModelEntry.SupportedThinkingEfforts, entry.ThinkingEfforts);
        Assert.Equal(ModelEntry.SupportedThinkingEfforts, entry.ThinkingEffortChoices);

        // An empty list also falls back to the built-in levels
        entry.SupportsReasoningEffort = new List<string>();
        Assert.Equal(ModelEntry.SupportedThinkingEfforts, entry.ThinkingEfforts);
    }

    [Fact]
    public void Compat_Defaults_ArePermissive()
    {
        var compat = new CompatConfig();
        Assert.True(compat.SupportsDeveloperRole);
        Assert.Null(compat.MaxTokensField);
    }

    [Fact]
    public void ProviderApi_CanBeDeserialized()
    {
        var json = """
        {
          "Providers": {
            "foundry": {
              "BaseUrl": "https://example.com/v1",
              "ApiKey": "key",
              "Api": "openai-responses",
              "Models": [{
                "Id": "gpt-6-luna",
                "Reasoning": true,
                "ThinkingEffort": "xhigh",
                "SupportsReasoningEffort": ["off", "low", "high", "xhigh"],
                "MaxContextTokens": 256000
              }]
            },
            "openai": {
              "BaseUrl": "https://api.openai.com/v1",
              "ApiKey": "key",
              "Models": [{ "Id": "gpt-4o" }]
            }
          }
        }
        """;

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var config = JsonSerializer.Deserialize<AppConfig>(json, options)!;

        Assert.Equal("openai-responses", config.Providers["foundry"]!.Api);
        // Default when not specified
        Assert.Equal("openai-completions", config.Providers["openai"]!.Api);

        var model = config.Providers["foundry"]!.Models[0];
        Assert.True(model.Reasoning);
        Assert.Equal("xhigh", model.ThinkingEffort);
        Assert.Equal(new[] { "off", "low", "high", "xhigh" }, model.ThinkingEfforts);
        Assert.Equal(256_000, model.EffectiveMaxContextTokens);
    }

    [Fact]
    public void GetAllModelRefs_ListsAll()
    {
        var config = new AppConfig();
        config.Providers["openai"] = new ProviderConfig
        {
            Models = new List<ModelEntry> { new() { Id = "gpt-4o" }, new() { Id = "gpt-4o-mini" } },
        };
        config.Providers["deepseek"] = new ProviderConfig
        {
            Models = new List<ModelEntry> { new() { Id = "deepseek-chat" } },
        };

        var refs = config.GetAllModelRefs().ToList();
        Assert.Equal(3, refs.Count);
        Assert.Contains("openai:gpt-4o", refs);
        Assert.Contains("openai:gpt-4o-mini", refs);
        Assert.Contains("deepseek:deepseek-chat", refs);
    }

    [Fact]
    public void ModelLevelHeadersOverrideProviderHeaders()
    {
        var provider = new ProviderConfig
        {
            Headers = new Dictionary<string, string> { ["X-Shared"] = "provider", ["X-OnlyProvider"] = "p" },
        };
        var model = new ModelEntry
        {
            Id = "test",
            Headers = new Dictionary<string, string> { ["X-Shared"] = "model" },
        };

        var headers = new Dictionary<string, string>(provider.Headers);
        if (model.Headers != null)
        {
            foreach (var h in model.Headers)
                headers[h.Key] = h.Value;
        }

        // Model-level header overrides provider-level
        Assert.Equal("model", headers["X-Shared"]);
        // Provider-level-only header is preserved
        Assert.Equal("p", headers["X-OnlyProvider"]);
    }
}
