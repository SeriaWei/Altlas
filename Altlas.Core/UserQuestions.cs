namespace Altlas.Core;

/// <summary>One selectable option in a structured question shown to the user.</summary>
/// <param name="Label">Short text for the option.</param>
/// <param name="Description">Optional explanation shown beside the label.</param>
public sealed record QuestionOption(string Label, string? Description = null);

/// <summary>
/// One question presented to the user. A question may offer choices, allow a free-text
/// answer, or both; <paramref name="MultiSelect"/> controls whether more than one option
/// may be chosen.
/// </summary>
/// <param name="Header">Short heading identifying the question.</param>
/// <param name="Question">The full question text.</param>
/// <param name="Options">Choices offered to the user (may be empty for a free-text question).</param>
/// <param name="MultiSelect">True when the user may pick more than one option.</param>
/// <param name="AllowCustom">True when the user may type an answer not in the option list.</param>
public sealed record QuestionPrompt(
    string Header,
    string Question,
    IReadOnlyList<QuestionOption> Options,
    bool MultiSelect,
    bool AllowCustom);

/// <summary>A batch of structured questions asked in one tool call.</summary>
public sealed record QuestionRequest(IReadOnlyList<QuestionPrompt> Questions);

/// <summary>The user's answer to one question.</summary>
/// <param name="Header">Header of the question that was answered.</param>
/// <param name="Question">Full text of the question that was answered.</param>
/// <param name="SelectedOptions">Labels of the options the user selected.</param>
/// <param name="CustomText">Free-text answer typed by the user, if any.</param>
public sealed record QuestionAnswer(
    string Header,
    string Question,
    IReadOnlyList<string> SelectedOptions,
    string? CustomText);

/// <summary>Outcome of asking the user a batch of questions.</summary>
/// <param name="Answered">True when the user submitted answers; false when cancelled/unavailable.</param>
/// <param name="Answers">One answer per question, in the order asked.</param>
/// <param name="Reason">Why the questions were not answered, when <paramref name="Answered"/> is false.</param>
public sealed record QuestionResult(
    bool Answered,
    IReadOnlyList<QuestionAnswer> Answers,
    string? Reason = null);

/// <summary>
/// Front end hook that presents structured questions to the user and waits for the answer.
/// Implementations live in the CLI and GUI; the core only knows how to ask.
/// </summary>
public interface IQuestionPrompt
{
    Task<QuestionResult> AskAsync(QuestionRequest request, CancellationToken ct = default);
}
