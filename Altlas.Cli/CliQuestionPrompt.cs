using Altlas.Core;
using Altlas.Ui;

namespace Altlas.Cli;

/// <summary>
/// Console implementation of <see cref="IQuestionPrompt"/>: prints each structured question
/// with numbered options and waits for the user to pick numbers or type a custom answer.
/// </summary>
public sealed class CliQuestionPrompt : IQuestionPrompt
{
    private readonly IRenderer _renderer;
    private readonly LineEditor _editor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CliQuestionPrompt(IRenderer renderer, LineEditor editor)
    {
        _renderer = renderer;
        _editor = editor;
    }

    public async Task<QuestionResult> AskAsync(QuestionRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!_editor.Interactive)
        {
            _renderer.Warn(
                "AskQuestion requires an interactive terminal, but standard input is not interactive.");
            return new QuestionResult(false, Array.Empty<QuestionAnswer>(),
                "Standard input is not interactive, so the user cannot answer.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The spinner must not paint over the prompt rows while the user answers.
            using var promptScope = _renderer.BeginPrompt();

            var answers = new List<QuestionAnswer>(request.Questions.Count);
            for (var i = 0; i < request.Questions.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var question = request.Questions[i];
                var answer = ReadQuestion(question, i, request.Questions.Count, ct);
                if (answer is null)
                {
                    return new QuestionResult(false, Array.Empty<QuestionAnswer>(),
                        ct.IsCancellationRequested
                            ? "The question was cancelled."
                            : "The user cancelled the question.");
                }

                answers.Add(answer);
            }

            return new QuestionResult(true, answers);
        }
        finally
        {
            _gate.Release();
        }
    }

    private QuestionAnswer? ReadQuestion(
        QuestionPrompt question,
        int index,
        int total,
        CancellationToken ct)
    {
        _renderer.WriteLine();
        var title = string.IsNullOrWhiteSpace(question.Header)
            ? $"Question {index + 1}/{total}"
            : $"[{question.Header}] ({index + 1}/{total})";
        _renderer.Info(title);
        _renderer.WriteLine($"  {question.Question}");

        for (var i = 0; i < question.Options.Count; i++)
        {
            var option = question.Options[i];
            var description = string.IsNullOrWhiteSpace(option.Description)
                ? string.Empty
                : $" — {option.Description}";
            _renderer.WriteLine($"    {i + 1}. {option.Label}{description}");
        }

        var hint = BuildHint(question);
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var read = _editor.Read($"  {hint} ", ignoreWake: true);
            if (read.Status == LineReadStatus.Cancelled)
            {
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();

                return null;
            }

            if (read.Status == LineReadStatus.Eof)
                return null;

            if (read.Status != LineReadStatus.Submitted)
                continue;

            var text = read.Text.Trim();
            if (text.Length == 0)
            {
                _renderer.Warn("Enter an option number" +
                    (question.AllowCustom ? " or type a custom answer." : "."));
                continue;
            }

            if (TryParseSelection(text, question.Options.Count, out var indices))
            {
                if (!question.MultiSelect && indices.Count > 1)
                {
                    _renderer.Warn("Choose only one option.");
                    continue;
                }

                var selected = indices
                    .Distinct()
                    .Select(i => question.Options[i].Label)
                    .ToList();

                return new QuestionAnswer(
                    question.Header,
                    question.Question,
                    selected,
                    null);
            }

            if (question.AllowCustom)
            {
                return new QuestionAnswer(
                    question.Header,
                    question.Question,
                    Array.Empty<string>(),
                    text);
            }

            if (question.Options.Count == 0)
            {
                _renderer.Warn("This question requires an answer, but custom answers are disabled.");
                return null;
            }

            _renderer.Warn($"Enter a number from 1 to {question.Options.Count}.");
        }
    }

    private static string BuildHint(QuestionPrompt question)
    {
        if (question.Options.Count == 0)
            return "Answer:";

        if (question.MultiSelect)
        {
            return question.AllowCustom
                ? "Select numbers (e.g. 1,3) or type a custom answer:"
                : "Select one or more numbers (e.g. 1,3):";
        }

        return question.AllowCustom
            ? "Select a number or type a custom answer:"
            : "Select a number:";
    }

    private static bool TryParseSelection(string text, int optionCount, out List<int> indices)
    {
        indices = new List<int>();
        if (optionCount == 0)
            return false;

        var tokens = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return false;

        foreach (var token in tokens)
        {
            if (!int.TryParse(token, out var number) || number < 1 || number > optionCount)
                return false;

            indices.Add(number - 1);
        }

        return indices.Count > 0;
    }
}
