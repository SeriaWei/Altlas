using Altlas.Cli;
using Altlas.Core;
using Altlas.Tools;
using Altlas.Ui;
using Xunit;

namespace Altlas.Tests;

public class AskQuestionToolTests
{
    private sealed class FakePrompt : IQuestionPrompt
    {
        private readonly QuestionResult _result;
        public FakePrompt(QuestionResult result) => _result = result;

        public QuestionRequest? Request { get; private set; }
        public int Calls { get; private set; }

        public Task<QuestionResult> AskAsync(QuestionRequest request, CancellationToken ct = default)
        {
            Calls++;
            Request = request;
            return Task.FromResult(_result);
        }
    }

    private static AskQuestionItem[] SampleQuestions() =>
    [
        new AskQuestionItem
        {
            Header = "Database",
            Question = "Which database should we use?",
            Options =
            [
                new AskQuestionOption { Label = "Postgres", Description = "Relational" },
                new AskQuestionOption { Label = "SQLite" },
            ],
        },
        new AskQuestionItem
        {
            Header = "Features",
            Question = "Which features do you want?",
            Options =
            [
                new AskQuestionOption { Label = "Auth" },
                new AskQuestionOption { Label = "Search" },
            ],
            MultiSelect = true,
        },
    ];

    [Fact]
    public async Task Ask_ForwardsStructuredQuestionsAndFormatsAnswers()
    {
        var prompt = new FakePrompt(new QuestionResult(true,
        [
            new QuestionAnswer("Database", "Which database should we use?", ["Postgres"], null),
            new QuestionAnswer("Features", "Which features do you want?", ["Auth", "Search"], "audit log"),
        ]));

        var tool = new AskQuestionTool(prompt);
        var result = await tool.Ask(SampleQuestions());

        Assert.Equal(1, prompt.Calls);
        Assert.NotNull(prompt.Request);
        Assert.Equal(2, prompt.Request!.Questions.Count);

        var first = prompt.Request.Questions[0];
        Assert.Equal("Database", first.Header);
        Assert.Equal("Which database should we use?", first.Question);
        Assert.Equal(2, first.Options.Count);
        Assert.False(first.MultiSelect);
        Assert.True(first.AllowCustom);

        var second = prompt.Request.Questions[1];
        Assert.True(second.MultiSelect);

        Assert.Contains("User answers:", result);
        Assert.Contains("- Database: Postgres", result);
        Assert.Contains("- Features: Auth, Search; custom: audit log", result);
    }

    [Fact]
    public async Task Ask_Unanswered_ReturnsErrorToModel()
    {
        var prompt = new FakePrompt(new QuestionResult(false, Array.Empty<QuestionAnswer>(),
            "The user cancelled the question."));
        var tool = new AskQuestionTool(prompt);

        var result = await tool.Ask(SampleQuestions());

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("cancelled", result);
    }

    [Fact]
    public async Task Ask_NoPrompt_ReturnsError()
    {
        var tool = new AskQuestionTool();

        var result = await tool.Ask(SampleQuestions());

        Assert.StartsWith("[ERROR]", result);
        Assert.Contains("not available", result);
    }

    [Fact]
    public async Task Ask_EmptyQuestions_ReturnsError()
    {
        var prompt = new FakePrompt(new QuestionResult(true, Array.Empty<QuestionAnswer>()));
        var tool = new AskQuestionTool(prompt);

        var result = await tool.Ask(Array.Empty<AskQuestionItem>());

        Assert.StartsWith("[ERROR]", result);
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public void FormatCall_ShowsHeaderAndQuestionCount()
    {
        var tool = new AskQuestionTool();
        var args = new ToolCallArguments(new Dictionary<string, object?>
        {
            ["questions"] = System.Text.Json.JsonDocument.Parse("""
                [{"header":"Database","question":"Which?"},{"header":"Features","question":"What?"}]
                """).RootElement.Clone(),
        });

        Assert.Equal("Database (+1 more)", tool.FormatCall(args));
    }

    [Fact]
    public void FormatCall_MalformedQuestions_DoesNotThrow()
    {
        var tool = new AskQuestionTool();
        var args = new ToolCallArguments(new Dictionary<string, object?>
        {
            ["questions"] = "not an array\nsecond line",
        });

        var summary = tool.FormatCall(args);
        Assert.NotNull(summary);
        Assert.DoesNotContain("\n", summary);
    }
}

public class CliQuestionPromptTests
{
    private static readonly ConsoleCapabilities Caps =
        new(Ansi: true, Unicode: false, Interactive: true, Width: 100, Height: 30);

    /// <summary>Returns the queued reads in order; reports end of input once they run out.</summary>
    private sealed class ScriptedPrompt(params LineRead[] reads) : IPrompt
    {
        private readonly Queue<LineRead> _reads = new(reads);

        public LineRead Read(
            string prompt,
            Func<string, IEnumerable<string>>? complete = null,
            string? initialText = null,
            bool ignoreWake = false) =>
            _reads.Count > 0 ? _reads.Dequeue() : new LineRead(LineReadStatus.Eof, string.Empty);
    }

    private static LineRead Line(string text) => new(LineReadStatus.Submitted, text);

    private static (CliQuestionPrompt Prompt, StringWriter Output) Create(
        ConsoleCapabilities caps,
        IPrompt input)
    {
        var writer = new StringWriter();
        var renderer = new SpectreRenderer(caps, writer);
        return (new CliQuestionPrompt(renderer, input), writer);
    }

    private static QuestionRequest Request() => new(
    [
        new QuestionPrompt("Database", "Which database?",
            [new QuestionOption("Postgres", "Relational"), new QuestionOption("SQLite")],
            MultiSelect: false,
            AllowCustom: true),
        new QuestionPrompt("Features", "Which features?",
            [new QuestionOption("Auth"), new QuestionOption("Search"), new QuestionOption("Billing")],
            MultiSelect: true,
            AllowCustom: true),
    ]);

    [Fact]
    public async Task Ask_NumberedSelections_ForSingleAndMultiSelect()
    {
        var input = new ScriptedPrompt(Line("2"), Line("1,3"));
        var (prompt, _) = Create(Caps, input);

        var result = await prompt.AskAsync(Request());

        Assert.True(result.Answered);
        Assert.Equal(2, result.Answers.Count);
        Assert.Equal(["SQLite"], result.Answers[0].SelectedOptions);
        Assert.Equal(["Auth", "Billing"], result.Answers[1].SelectedOptions);
    }

    [Fact]
    public async Task Ask_CustomText_IsAccepted()
    {
        var input = new ScriptedPrompt(Line("my own answer"), Line("only auth"));
        var (prompt, _) = Create(Caps, input);

        var result = await prompt.AskAsync(Request());

        Assert.True(result.Answered);
        Assert.Equal("my own answer", result.Answers[0].CustomText);
        Assert.Equal("only auth", result.Answers[1].CustomText);
    }

    [Fact]
    public async Task Ask_SingleSelectRejectsMultipleNumbers()
    {
        var input = new ScriptedPrompt(Line("1,2"), Line("1"), Line("2"));
        var (prompt, output) = Create(Caps, input);

        var result = await prompt.AskAsync(Request());

        Assert.True(result.Answered);
        Assert.Equal(["Postgres"], result.Answers[0].SelectedOptions);
        Assert.Equal(["Search"], result.Answers[1].SelectedOptions);
        Assert.Contains("Choose only one option", output.ToString());
    }

    [Fact]
    public async Task Ask_Escape_ReturnsUnanswered()
    {
        var input = new ScriptedPrompt(new LineRead(LineReadStatus.Cancelled, string.Empty));
        var (prompt, _) = Create(Caps, input);

        var result = await prompt.AskAsync(Request());

        Assert.False(result.Answered);
        Assert.Contains("cancelled", result.Reason);
    }

    [Fact]
    public async Task Ask_NonInteractive_ReturnsUnanswered()
    {
        var input = new ScriptedPrompt();
        var (prompt, _) = Create(ConsoleCapabilities.Plain, input);

        var result = await prompt.AskAsync(Request());

        Assert.False(result.Answered);
        Assert.Contains("not interactive", result.Reason);
    }
}
