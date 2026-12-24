using System.Text.Json;
using Altlas.Core;
using Microsoft.Extensions.AI;
using Xunit;
using static Altlas.Tests.TestJson;

namespace Altlas.Tests;

/// <summary>JSON helpers shared by the tool-argument tests.</summary>
internal static class TestJson
{
    public static JsonElement Json(string value) => JsonSerializer.SerializeToElement(value);
    public static JsonElement Json(int value) => JsonSerializer.SerializeToElement(value);
    public static JsonElement Json(bool value) => JsonSerializer.SerializeToElement(value);
}

/// <summary>
/// The Microsoft extension SDK binds tool arguments as raw <see cref="JsonElement"/>
/// values. These tests pin the behaviour that path extraction and snapshots
/// depend on.
/// </summary>
public class ToolArgumentsTests
{
    [Theory]
    [InlineData("plain")]
    public void AsString_ReadsClrStrings(string value) => Assert.Equal(value, ToolArguments.AsString(value));

    [Fact]
    public void AsString_UnwrapsJsonStrings()
    {
        Assert.Equal("src/a.cs", ToolArguments.AsString(Json("src/a.cs")));
        Assert.Equal("", ToolArguments.AsString(Json("")));
    }

    [Fact]
    public void AsString_HandlesNullAndNumbers()
    {
        Assert.Null(ToolArguments.AsString(null));
        Assert.Equal("42", ToolArguments.AsString(Json(42)));
        Assert.Equal("7", ToolArguments.AsString(7));
    }

    [Fact]
    public void AsBoolean_ReadsAllRepresentations()
    {
        Assert.True(ToolArguments.AsBoolean(true));
        Assert.True(ToolArguments.AsBoolean(Json(true)));
        Assert.True(ToolArguments.AsBoolean("true"));
        Assert.False(ToolArguments.AsBoolean(false));
        Assert.False(ToolArguments.AsBoolean(Json(false)));
        Assert.False(ToolArguments.AsBoolean(null));
        Assert.False(ToolArguments.AsBoolean("maybe"));
    }

    [Fact]
    public void AsInt_ReadsAllRepresentations()
    {
        Assert.Equal(12, ToolArguments.AsInt(Json(12)));
        Assert.Equal(12, ToolArguments.AsInt("12"));
        Assert.Equal(12, ToolArguments.AsInt(12));
        Assert.Null(ToolArguments.AsInt(null));
        Assert.Null(ToolArguments.AsInt("abc"));
    }

    [Fact]
    public void GetHelpers_ReadNamedParameters()
    {
        var arguments = new Dictionary<string, object?>
        {
            ["path"] = Json("a.txt"),
            ["replaceAll"] = Json(true),
            ["startLine"] = Json(3),
        };

        Assert.Equal("a.txt", ToolArguments.GetString(arguments, "path"));
        Assert.True(ToolArguments.GetBoolean(arguments, "replaceAll"));
        Assert.Equal(3, ToolArguments.GetInt(arguments, "startLine"));
        Assert.Null(ToolArguments.GetString(arguments, "missing"));
        Assert.False(ToolArguments.GetBoolean(arguments, "missing"));
        Assert.Null(ToolArguments.GetInt(arguments, "missing"));
    }

    [Fact]
    public void ExtractPaths_FindsJsonElementPaths()
    {
        var arguments = new AIFunctionArguments
        {
            ["path"] = Json("src/a.cs"),
            ["content"] = Json("hello"),
        };

        var paths = ToolArguments.ExtractPaths(arguments);

        Assert.Single(paths);
        Assert.Equal("src/a.cs", paths[0]);
    }

    [Fact]
    public void ExtractPaths_IgnoresOtherKeys()
    {
        var arguments = new AIFunctionArguments
        {
            ["pattern"] = Json("**/*.cs"),
            ["command"] = Json("ls"),
        };

        Assert.Empty(ToolArguments.ExtractPaths(arguments));
    }
}
