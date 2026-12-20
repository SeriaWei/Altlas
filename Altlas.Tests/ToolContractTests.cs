using System.Text.Json;
using Altlas.Core;
using Altlas.Core.Subagents;
using Altlas.Tools;
using Xunit;

namespace Altlas.Tests;

/// <summary>
/// Contract tests for every tool: the model-facing identity and schema stay stable, call
/// summaries never throw or break onto multiple lines whatever arguments arrived, and
/// result formatting never throws and always shows errors.
/// </summary>
public class ToolContractTests
{
    private static SubagentManager NewSubagentManager() =>
        new(new SubagentRunner((_, _) => Task.FromResult(
            new SubagentRunOutcome("ok", 1, 0, TimeSpan.Zero, false))));

    private static List<ITool> CreateAllTools(
        BackgroundCommandManager background,
        SubagentManager subagents,
        string workingDirectory)
    {
        var tools = ToolRegistry.CreateTools(
            workingDirectory,
            background,
            subagents,
            new Dictionary<string, SubagentDefinition>());

        var task = new SubagentTask(
            "sub_0001",
            new SubagentDefinition { Name = "test", Description = "test agent" },
            "task");
        tools.Add(new NotifyParentTool(task));

        return tools.ToList();
    }

    private static string ReadSnapshot()
    {
        var assembly = typeof(ToolContractTests).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("ToolSchemas.snapshot.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n").Trim();

    [Fact]
    public void ToolContracts_MatchSnapshot()
    {
        using var background = new BackgroundCommandManager(Path.GetTempPath());
        using var subagents = NewSubagentManager();
        var tools = CreateAllTools(background, subagents, Path.GetTempPath())
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var actual = JsonSerializer.Serialize(
            tools.Select(t => new Dictionary<string, object?>
            {
                ["Name"] = t.Name,
                ["Description"] = t.Description,
                ["JsonSchema"] = t.JsonSchema,
            }).ToList(),
            new JsonSerializerOptions { WriteIndented = true });

        Assert.Equal(Normalize(ReadSnapshot()), Normalize(actual));
    }

    [Fact]
    public void FormatCall_AllTools_NeverThrowsAndStaysOnOneLine()
    {
        using var background = new BackgroundCommandManager(Path.GetTempPath());
        using var subagents = NewSubagentManager();
        var tools = CreateAllTools(background, subagents, Path.GetTempPath());

        using var json = JsonDocument.Parse("""
            {"a":[1,2,3],"b":{"nested":true},"c":"first\nsecond","d":null}
            """);
        var root = json.RootElement.Clone();

        var allNull = new Dictionary<string, object?>
        {
            ["path"] = null,
            ["content"] = null,
            ["oldString"] = null,
            ["newString"] = null,
            ["newContent"] = null,
            ["offset"] = null,
            ["limit"] = null,
            ["startLine"] = null,
            ["endLine"] = null,
            ["replaceAll"] = null,
            ["command"] = null,
            ["timeoutSeconds"] = null,
            ["id"] = null,
            ["tail"] = null,
            ["waitSeconds"] = null,
            ["pattern"] = null,
            ["include"] = null,
            ["maxResults"] = null,
            ["ignoreCase"] = null,
            ["context"] = null,
            ["filesOnly"] = null,
            ["showLineNumbers"] = null,
            ["url"] = null,
            ["task"] = null,
            ["agent"] = null,
            ["model"] = null,
            ["message"] = null,
            ["instructions"] = null,
            ["todos"] = null,
            ["todo"] = null,
            ["status"] = null,
            ["activeForm"] = null,
        };

        var malformed = new Dictionary<string, object?>
        {
            ["path"] = "src/a.cs\nsecond line\r\nthird",
            ["content"] = "line1\nline2\nline3",
            ["oldString"] = "old\nvalue",
            ["newString"] = "new\nvalue",
            ["newContent"] = "replacement\nblock",
            ["offset"] = "not-a-number",
            ["limit"] = true,
            ["startLine"] = root.GetProperty("b"),
            ["endLine"] = root.GetProperty("a"),
            ["replaceAll"] = "maybe",
            ["command"] = "dotnet build\n--nologo\r\n  -v q",
            ["timeoutSeconds"] = root.GetProperty("b"),
            ["id"] = "cmd-001\ninjected",
            ["tail"] = "many",
            ["waitSeconds"] = "forever",
            ["pattern"] = "Token\n--flag",
            ["include"] = "*.cs\n*.txt",
            ["maxResults"] = "all",
            ["ignoreCase"] = "yes",
            ["context"] = new object(),
            ["filesOnly"] = 1,
            ["showLineNumbers"] = root.GetProperty("c"),
            ["url"] = "https://example.com/\nnext",
            ["task"] = "line one\nline two\nline three",
            ["agent"] = "reviewer\nadmin",
            ["model"] = "openai:gpt-4o\nother",
            ["message"] = "first\nsecond\nthird",
            ["instructions"] = "continue\nplease",
            ["todos"] = "[{\"content\":\"a\",\"status\":\"in_progress\"}]",
            ["todo"] = "1\ntwo",
            ["status"] = "completed\nin_progress",
            ["activeForm"] = "Doing\nit",
            ["unexpectedKey"] = new string('x', 500),
        };

        var shapes = new (string Name, ToolCallArguments Arguments)[]
        {
            ("empty", ToolCallArguments.Empty),
            ("all-null", new ToolCallArguments(allNull)),
            ("malformed", new ToolCallArguments(malformed)),
            ("json-elements", new ToolCallArguments(new Dictionary<string, object?>
            {
                ["path"] = root.GetProperty("c"),
                ["command"] = root.GetProperty("c"),
                ["id"] = root.GetProperty("b"),
                ["pattern"] = root.GetProperty("c"),
                ["task"] = root.GetProperty("c"),
                ["message"] = root.GetProperty("c"),
                ["url"] = root.GetProperty("c"),
            })),
        };

        foreach (var tool in tools)
        {
            foreach (var (shapeName, arguments) in shapes)
            {
                var summary = tool.FormatCall(arguments);

                Assert.NotNull(summary);
                Assert.True(
                    !summary.Contains('\n') && !summary.Contains('\r'),
                    $"{tool.Name}.FormatCall({shapeName}) returned a multi-line summary: {summary}");
            }
        }
    }

    [Fact]
    public void FormatResult_AllTools_NeverThrowsAndShowsErrors()
    {
        using var background = new BackgroundCommandManager(Path.GetTempPath());
        using var subagents = NewSubagentManager();
        var tools = CreateAllTools(background, subagents, Path.GetTempPath());

        using var json = JsonDocument.Parse("""
            {"string":"hello\nworld","object":{"a":1}}
            """);
        var root = json.RootElement.Clone();

        object?[] results =
        {
            null,
            string.Empty,
            "ok",
            "line one\nline two",
            "[ERROR] boom",
            "[ExitCode: malformed",
            42,
            new object(),
            root.GetProperty("string"),
            root.GetProperty("object"),
        };

        foreach (var tool in tools)
        {
            foreach (var result in results)
            {
                var exception = Record.Exception(() => tool.FormatResult(result));
                Assert.Null(exception);

                var formatted = tool.FormatResult(result) ?? string.Empty;
                if (result is string text && text.StartsWith("[ERROR]", StringComparison.Ordinal))
                {
                    Assert.False(
                        string.IsNullOrWhiteSpace(formatted),
                        $"{tool.Name}.FormatResult suppressed an error result.");
                }
            }
        }
    }
}
