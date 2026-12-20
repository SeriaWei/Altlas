using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Altlas.Core;

namespace Altlas.Tools;

/// <summary>
/// Asks the user one or more structured questions (headers, options, multi-select and an
/// optional free-text answer) and waits for the reply before the turn continues.
/// </summary>
public sealed class AskQuestionTool : ToolBase
{
    private const int MaxQuestions = 4;
    private const int MaxOptions = 8;

    /// <summary>
    /// Creates the tool. <paramref name="prompt"/> may be null in hosts that wire the
    /// prompt up later (the GUI sets it once its view model exists); calling the tool while
    /// no prompt is available returns an error the model can recover from.
    /// </summary>
    public AskQuestionTool(IQuestionPrompt? prompt = null)
        : base("AskQuestion", nameof(Ask))
    {
        Prompt = prompt;
    }

    /// <summary>Front-end prompt used to ask the user; may be set after construction.</summary>
    public IQuestionPrompt? Prompt { get; set; }

    /// <inheritdoc/>
    public override string FormatCall(ToolCallArguments args)
    {
        var questions = args.Find("questions");
        var summary = TrySummarizeQuestions(questions);
        return string.IsNullOrWhiteSpace(summary) ? ToolDisplay.Generic(args) : summary!;
    }

    [Description(
        "Ask the user one or more structured questions and wait for their answer before " +
        "continuing. Use when you need a decision, preference, or missing information that " +
        "only the user can provide. Each question can offer options, allow multiple " +
        "selections, and/or accept a custom free-text answer.")]
    public async Task<string> Ask(
        [Description("Questions to ask, in order.")] AskQuestionItem[] questions,
        CancellationToken ct = default)
    {
        if (Prompt is null)
            return "[ERROR] Asking the user is not available in this session.";

        if (questions is null || questions.Length == 0)
            return "[ERROR] At least one question is required.";

        if (questions.Length > MaxQuestions)
            return $"[ERROR] Too many questions ({questions.Length}); ask at most {MaxQuestions} at once.";

        var prompts = new List<QuestionPrompt>(questions.Length);
        for (var i = 0; i < questions.Length; i++)
        {
            var item = questions[i];
            if (item is null)
                return $"[ERROR] Question {i + 1} is empty.";

            var question = item.Question?.Trim() ?? string.Empty;
            if (question.Length == 0)
                return $"[ERROR] Question {i + 1} has no question text.";

            var header = item.Header?.Trim() ?? string.Empty;
            if (header.Length == 0)
                header = ToolDisplay.Preview(question, 24) ?? $"Question {i + 1}";

            var options = new List<QuestionOption>();
            if (item.Options is not null)
            {
                foreach (var option in item.Options)
                {
                    if (option is null)
                        continue;

                    var label = option.Label?.Trim() ?? string.Empty;
                    if (label.Length == 0)
                        continue;

                    var description = string.IsNullOrWhiteSpace(option.Description)
                        ? null
                        : option.Description.Trim();
                    options.Add(new QuestionOption(label, description));

                    if (options.Count >= MaxOptions)
                        break;
                }
            }

            if (!item.AllowCustom && options.Count == 0)
                return $"[ERROR] Question {i + 1} has no options and custom answers are disabled.";

            prompts.Add(new QuestionPrompt(
                header,
                question,
                options,
                item.MultiSelect,
                item.AllowCustom));
        }

        QuestionResult result;
        try
        {
            result = await Prompt.AskAsync(new QuestionRequest(prompts), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"[ERROR] Could not ask the user: {ex.Message}";
        }

        if (!result.Answered)
        {
            var reason = string.IsNullOrWhiteSpace(result.Reason)
                ? "The user did not answer."
                : result.Reason!;
            return $"[ERROR] {reason}";
        }

        var answers = result.Answers ?? Array.Empty<QuestionAnswer>();
        var sb = new StringBuilder();
        sb.AppendLine("User answers:");

        for (var i = 0; i < prompts.Count; i++)
        {
            var prompt = prompts[i];
            var answer = i < answers.Count ? answers[i] : null;
            var label = string.IsNullOrWhiteSpace(prompt.Header) ? prompt.Question : prompt.Header;
            var selected = answer?.SelectedOptions?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                ?? new List<string>();
            var custom = answer?.CustomText?.Trim();

            sb.Append("- ").Append(label).Append(": ");
            if (selected.Count == 0 && string.IsNullOrEmpty(custom))
            {
                sb.AppendLine("(no answer)");
                continue;
            }

            var parts = new List<string>();
            if (selected.Count > 0)
                parts.Add(string.Join(", ", selected));
            if (!string.IsNullOrEmpty(custom))
                parts.Add($"custom: {custom}");

            sb.AppendLine(string.Join("; ", parts));
        }

        return sb.ToString().TrimEnd();
    }

    private static string? TrySummarizeQuestions(object? value)
    {
        try
        {
            if (value is not JsonElement element)
                return value is string text
                    ? ToolDisplay.Preview(text, ToolDisplay.DefaultPreviewChars)
                    : null;

            if (element.ValueKind == JsonValueKind.String)
                return ToolDisplay.Preview(element.GetString(), ToolDisplay.DefaultPreviewChars);

            if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
                return null;

            var count = element.GetArrayLength();
            var first = element[0];
            string? header = null;
            string? question = null;

            if (first.ValueKind == JsonValueKind.Object)
            {
                header = ReadString(first, "header");
                question = ReadString(first, "question");
            }

            var title = !string.IsNullOrWhiteSpace(header)
                ? header
                : ToolDisplay.Preview(question, ToolDisplay.DefaultPreviewChars);

            if (string.IsNullOrWhiteSpace(title))
                title = "question";

            title = ToolDisplay.Flatten(title!).Trim();
            if (count > 1)
                title += $" (+{count - 1} more)";

            return ToolDisplay.Clip(title, 80);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>Model-facing input for one question in an <see cref="AskQuestionTool"/> call.</summary>
public sealed class AskQuestionItem
{
    /// <summary>Short heading identifying the question (e.g. "Database").</summary>
    [Description("Short heading for the question, e.g. 'Database' or 'Approach'.")]
    public string? Header { get; set; }

    /// <summary>The question shown to the user.</summary>
    [Description("The question to ask the user.")]
    public string Question { get; set; } = string.Empty;

    /// <summary>Options offered to the user.</summary>
    [Description("Selectable options. May be empty for a free-text question.")]
    public AskQuestionOption[] Options { get; set; } = Array.Empty<AskQuestionOption>();

    /// <summary>Whether more than one option may be selected.</summary>
    [Description("Allow selecting more than one option. Default: false.")]
    public bool MultiSelect { get; set; }

    /// <summary>Whether a free-text answer outside the options is allowed.</summary>
    [Description("Allow a custom free-text answer in addition to the options. Default: true.")]
    public bool AllowCustom { get; set; } = true;
}

/// <summary>One option in an <see cref="AskQuestionItem"/>.</summary>
public sealed class AskQuestionOption
{
    /// <summary>Option label.</summary>
    [Description("Option label.")]
    public string Label { get; set; } = string.Empty;

    /// <summary>Optional explanation for the option.</summary>
    [Description("Optional short explanation of the option.")]
    public string? Description { get; set; }
}
