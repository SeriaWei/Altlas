using Altlas.Core.Configuration;
using Xunit;

namespace Altlas.Tests;

[Collection(ProcessGlobalCollection.Name)]
public class SecretResolverTests
{
    private static readonly Dictionary<string, string?> Vars = new()
    {
        ["TELEAI_API_KEY"] = "sk-real",
        ["EMPTY_VAR"] = string.Empty,
    };

    private static string? Lookup(string name) =>
        Vars.TryGetValue(name, out var value) ? value : null;

    [Fact]
    public void Expand_SinglePlaceholder_ReturnsValue()
    {
        var result = SecretResolver.Expand("${TELEAI_API_KEY}", Lookup);
        Assert.Equal("sk-real", result);
    }

    [Fact]
    public void Expand_Null_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, SecretResolver.Expand(null));
    }

    [Fact]
    public void Expand_NoPlaceholder_ReturnsValueUnchanged()
    {
        Assert.Equal("https://api.example.com/v1",
            SecretResolver.Expand("https://api.example.com/v1", Lookup));
    }

    [Fact]
    public void Expand_MultiplePlaceholders_ExpandsAll()
    {
        var result = SecretResolver.Expand("Bearer ${TELEAI_API_KEY} for ${TELEAI_API_KEY}", Lookup);
        Assert.Equal("Bearer sk-real for sk-real", result);
    }

    [Fact]
    public void Expand_UnsetVariable_BecomesEmptyAndIsRecorded()
    {
        var unresolved = new List<string>();
        var result = SecretResolver.Expand("${MISSING_VAR}", Lookup, unresolved);

        Assert.Equal(string.Empty, result);
        Assert.Contains("MISSING_VAR", unresolved);
    }

    [Fact]
    public void Expand_EmptyVariable_IsRecordedAsUnresolved()
    {
        var unresolved = new List<string>();
        var result = SecretResolver.Expand("${EMPTY_VAR}", Lookup, unresolved);

        Assert.Equal(string.Empty, result);
        Assert.Contains("EMPTY_VAR", unresolved);
    }

    [Fact]
    public void Expand_Fallback_UsedWhenVariableUnset()
    {
        var result = SecretResolver.Expand("${MISSING_VAR:-fallback}", Lookup);
        Assert.Equal("fallback", result);
    }

    [Fact]
    public void Expand_Fallback_IgnoredWhenVariableSet()
    {
        var result = SecretResolver.Expand("${TELEAI_API_KEY:-fallback}", Lookup);
        Assert.Equal("sk-real", result);
    }

    [Fact]
    public void Expand_EmptyFallback_IsAllowed()
    {
        var unresolved = new List<string>();
        var result = SecretResolver.Expand("${MISSING_VAR:-}", Lookup, unresolved);

        Assert.Equal(string.Empty, result);
        Assert.DoesNotContain("MISSING_VAR", unresolved);
    }

    [Fact]
    public void Expand_MultipleUnresolved_AllRecorded()
    {
        var unresolved = new List<string>();
        SecretResolver.Expand("${A_VAR} ${B_VAR}", Lookup, unresolved);

        Assert.Contains("A_VAR", unresolved);
        Assert.Contains("B_VAR", unresolved);
    }

    [Fact]
    public void ExpandHeaders_ExpandsValuesAndKeys()
    {
        var headers = new Dictionary<string, string>
        {
            ["X-Auth-${TELEAI_API_KEY}"] = "${TELEAI_API_KEY}",
        };

        var result = SecretResolver.ExpandHeaders(headers, Lookup);

        Assert.Equal("sk-real", result["X-Auth-sk-real"]);
    }

    [Fact]
    public void ExpandHeaders_Null_ReturnsEmptyDictionary()
    {
        Assert.Empty(SecretResolver.ExpandHeaders(null, Lookup));
    }

    [Fact]
    public void TryGetSingleVariable_PureReference_ReturnsName()
    {
        Assert.True(SecretResolver.TryGetSingleVariable("${TELEAI_API_KEY}", out var name));
        Assert.Equal("TELEAI_API_KEY", name);
    }

    [Fact]
    public void TryGetSingleVariable_EmbeddedReference_ReturnsFalse()
    {
        Assert.False(SecretResolver.TryGetSingleVariable("Bearer ${TELEAI_API_KEY}", out _));
    }

    [Fact]
    public void TryGetSingleVariable_Literal_ReturnsFalse()
    {
        Assert.False(SecretResolver.TryGetSingleVariable("sk-real", out _));
        Assert.False(SecretResolver.TryGetSingleVariable(null, out _));
    }

    [Fact]
    public void TryGetSingleVariable_WithFallback_ReturnsFalse()
    {
        Assert.False(SecretResolver.TryGetSingleVariable("${VAR:-fallback}", out _));
    }
}

[Collection(ProcessGlobalCollection.Name)]
public class UserAuthStoreTests : IDisposable
{
    private readonly string _dir;

    public UserAuthStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "altlas_auth_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    private string WriteAuth(string json)
    {
        var path = Path.Combine(_dir, "auth.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmptyStoreWithoutWarnings()
    {
        var store = UserAuthStore.Load(Path.Combine(_dir, "nope.json"));

        Assert.False(store.IsLoaded);
        Assert.Null(store.SourcePath);
        Assert.Empty(store.Credentials);
        Assert.Empty(store.Warnings);
    }

    [Fact]
    public void Load_ValidFile_ReadsCredentials()
    {
        var path = WriteAuth("""
        {
          "teleai":    { "type": "api_key", "key": "sk-y238Hapv" },
          "modelscope": { "type": "api_key", "key": "ms-e14b665c" }
        }
        """);

        var store = UserAuthStore.Load(path);

        Assert.True(store.IsLoaded);
        Assert.Equal(2, store.Credentials.Count);
        Assert.True(store.TryGet("teleai", out var teleai));
        Assert.Equal("sk-y238Hapv", teleai.Key);
        Assert.Equal("api_key", teleai.Type);
    }

    [Fact]
    public void Load_IsCaseInsensitiveOnProviderId()
    {
        var path = WriteAuth("""
        { "TeleAI": { "type": "api_key", "key": "sk-x" } }
        """);

        var store = UserAuthStore.Load(path);

        Assert.True(store.TryGet("teleai", out var credential));
        Assert.Equal("sk-x", credential.Key);
    }

    [Fact]
    public void Load_UnsupportedType_IsSkippedWithWarning()
    {
        var path = WriteAuth("""
        { "teleai": { "type": "oauth", "key": "sk-x" } }
        """);

        var store = UserAuthStore.Load(path);

        Assert.Empty(store.Credentials);
        Assert.Single(store.Warnings);
        Assert.Contains("unsupported type", store.Warnings[0]);
    }

    [Fact]
    public void Load_EmptyKey_IsSkippedWithWarning()
    {
        var path = WriteAuth("""
        { "teleai": { "type": "api_key", "key": "" } }
        """);

        var store = UserAuthStore.Load(path);

        Assert.Empty(store.Credentials);
        Assert.Single(store.Warnings);
        Assert.Contains("empty key", store.Warnings[0]);
    }

    [Fact]
    public void Load_MalformedJson_ReturnsWarningAndEmptyStore()
    {
        var path = WriteAuth("{ not json");

        var store = UserAuthStore.Load(path);

        Assert.True(store.IsLoaded);
        Assert.Empty(store.Credentials);
        Assert.Single(store.Warnings);
    }

    [Fact]
    public void Load_KeyWithEnvPlaceholder_IsExpanded()
    {
        var path = WriteAuth("""
        { "teleai": { "type": "api_key", "key": "${TELEAI_AUTH_KEY}" } }
        """);
        var previous = Environment.GetEnvironmentVariable("TELEAI_AUTH_KEY");
        try
        {
            Environment.SetEnvironmentVariable("TELEAI_AUTH_KEY", "sk-from-env");
            var store = UserAuthStore.Load(path);

            Assert.True(store.TryGet("teleai", out var credential));
            Assert.Equal("sk-from-env", credential.Key);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TELEAI_AUTH_KEY", previous);
        }
    }

    [Fact]
    public void ResolvePath_ExplicitPath_Wins()
    {
        var previous = Environment.GetEnvironmentVariable(UserAuthStore.PathVariable);
        try
        {
            Environment.SetEnvironmentVariable(UserAuthStore.PathVariable, "/from/env/auth.json");
            Assert.Equal("/explicit/auth.json", UserAuthStore.ResolvePath("/explicit/auth.json"));
            Assert.Equal("/from/env/auth.json", UserAuthStore.ResolvePath(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable(UserAuthStore.PathVariable, previous);
        }
    }

    [Fact]
    public void DefaultPath_PointsToAltlasDirectory()
    {
        Assert.EndsWith(Path.Combine(".altlas", "auth.json"), UserAuthStore.DefaultPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}

public class CredentialResolverTests : IDisposable
{
    private readonly string _dir;

    public CredentialResolverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "altlas_cred_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    private static Func<string, string?> Lookup(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value);
        return name => map.TryGetValue(name, out var value) ? value : null;
    }

    private UserAuthStore AuthStoreWith(string providerId, string key)
    {
        var path = Path.Combine(_dir, "auth.json");
        File.WriteAllText(path, $$"""
        { "{{providerId}}": { "type": "api_key", "key": "{{key}}" } }
        """);
        return UserAuthStore.Load(path);
    }

    private static AppConfig Config(string providerId, string apiKey) => new()
    {
        Providers = new Dictionary<string, ProviderConfig>
        {
            [providerId] = new ProviderConfig { ApiKey = apiKey, BaseUrl = "https://x/v1" },
        },
    };

    [Fact]
    public void Resolve_LiteralKey_UsesAppSettings()
    {
        var config = Config("teleai", "sk-literal");
        var result = CredentialResolver.Resolve(config, Lookup(), UserAuthStore.Load(Path.Combine(_dir, "none.json")));

        Assert.Equal("sk-literal", config.Providers["teleai"].ApiKey);
        Assert.Equal(ApiKeySource.AppSettings, result.Reports[0].Source);
        Assert.Empty(result.MissingProviders);
    }

    [Fact]
    public void Resolve_EnvPlaceholder_UsesEnvironment()
    {
        var config = Config("teleai", "${TELEAI_API_KEY}");
        var result = CredentialResolver.Resolve(
            config,
            Lookup(("TELEAI_API_KEY", "sk-from-env")),
            UserAuthStore.Load(Path.Combine(_dir, "none.json")));

        Assert.Equal("sk-from-env", config.Providers["teleai"].ApiKey);
        Assert.Equal(ApiKeySource.Environment, result.Reports[0].Source);
        Assert.Equal("TELEAI_API_KEY", result.Reports[0].VariableName);
    }

    [Fact]
    public void Resolve_PlaceholderKey_FallsBackToUserAuth()
    {
        var config = Config("teleai", "YOUR_API_KEY_HERE");
        var auth = AuthStoreWith("teleai", "sk-from-auth");

        var result = CredentialResolver.Resolve(config, Lookup(), auth);

        Assert.Equal("sk-from-auth", config.Providers["teleai"].ApiKey);
        Assert.Equal(ApiKeySource.UserAuth, result.Reports[0].Source);
        Assert.Empty(result.MissingProviders);
    }

    [Fact]
    public void Resolve_EmptyKey_FallsBackToUserAuth()
    {
        var config = Config("teleai", "");
        var auth = AuthStoreWith("teleai", "sk-from-auth");

        var result = CredentialResolver.Resolve(config, Lookup(), auth);

        Assert.Equal("sk-from-auth", config.Providers["teleai"].ApiKey);
        Assert.Equal(ApiKeySource.UserAuth, result.Reports[0].Source);
    }

    [Fact]
    public void Resolve_UnsetEnvVar_FallsBackToUserAuth()
    {
        var config = Config("teleai", "${TELEAI_API_KEY}");
        var auth = AuthStoreWith("teleai", "sk-from-auth");

        var result = CredentialResolver.Resolve(config, Lookup(), auth);

        Assert.Equal("sk-from-auth", config.Providers["teleai"].ApiKey);
        Assert.Equal(ApiKeySource.UserAuth, result.Reports[0].Source);
    }

    [Fact]
    public void Resolve_LiteralKey_WinsOverUserAuth()
    {
        var config = Config("teleai", "sk-literal");
        var auth = AuthStoreWith("teleai", "sk-from-auth");

        CredentialResolver.Resolve(config, Lookup(), auth);

        Assert.Equal("sk-literal", config.Providers["teleai"].ApiKey);
    }

    [Fact]
    public void Resolve_NoKeyAnywhere_ReportsMissing()
    {
        var config = Config("teleai", "YOUR_API_KEY_HERE");
        var result = CredentialResolver.Resolve(
            config, Lookup(), UserAuthStore.Load(Path.Combine(_dir, "none.json")));

        Assert.Equal(ApiKeySource.None, result.Reports[0].Source);
        Assert.Contains("teleai", result.MissingProviders);
        Assert.Contains(result.Warnings, w => w.Contains("teleai"));
    }

    [Fact]
    public void Resolve_ExpandsBaseUrlAndHeaders()
    {
        var config = new AppConfig
        {
            Providers =
            {
                ["teleai"] = new ProviderConfig
                {
                    BaseUrl = "${BASE_URL}",
                    ApiKey = "sk-literal",
                    Headers = { ["X-Key"] = "${HEADER_KEY}" },
                    Models =
                    {
                        new ModelEntry
                        {
                            Id = "m1",
                            Headers = new Dictionary<string, string>
                            {
                                ["X-Model"] = "${MODEL_KEY}",
                            },
                        },
                    },
                },
            },
        };

        CredentialResolver.Resolve(
            config,
            Lookup(("BASE_URL", "https://real/v1"), ("HEADER_KEY", "hv"), ("MODEL_KEY", "mv")),
            UserAuthStore.Load(Path.Combine(_dir, "none.json")));

        var provider = config.Providers["teleai"];
        Assert.Equal("https://real/v1", provider.BaseUrl);
        Assert.Equal("hv", provider.Headers["X-Key"]);
        Assert.NotNull(provider.Models[0].Headers);
        Assert.Equal("mv", provider.Models[0].Headers!["X-Model"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("YOUR_API_KEY_HERE")]
    [InlineData("your_api_key_here")]
    [InlineData("sk-your-key")]
    [InlineData("changeme")]
    public void IsPlaceholder_RecognizesSentinelValues(string value)
    {
        Assert.True(CredentialResolver.IsPlaceholder(value));
    }

    [Theory]
    [InlineData("sk-real")]
    [InlineData("${SOME_VAR}")]
    public void IsPlaceholder_RealValuesAreNotPlaceholders(string value)
    {
        Assert.False(CredentialResolver.IsPlaceholder(value));
    }

    [Fact]
    public void Resolve_NullConfig_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => CredentialResolver.Resolve(null!, Lookup()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}