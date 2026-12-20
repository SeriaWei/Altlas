using System.Collections.ObjectModel;
using Altlas.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Altlas.Gui.ViewModels;

/// <summary>
/// One structured question rendered in the GUI's question overlay. Options are mutually
/// exclusive for single-select questions; custom text is kept separately so the user can
/// combine a chosen option with their own answer.
/// </summary>
public sealed partial class QuestionPromptVm : ObservableObject
{
    public QuestionPromptVm(int index, QuestionPrompt prompt)
    {
        Index = index;
        Header = prompt.Header;
        Question = prompt.Question;
        IsMultiSelect = prompt.MultiSelect;
        IsSingleSelect = !prompt.MultiSelect;
        AllowCustom = prompt.AllowCustom;

        foreach (var option in prompt.Options)
            Options.Add(new QuestionOptionVm(this, option.Label, option.Description));
    }

    public int Index { get; }
    public string Header { get; }
    public string Question { get; }
    public bool IsMultiSelect { get; }
    public bool IsSingleSelect { get; }
    public bool AllowCustom { get; }

    public string Title => string.IsNullOrWhiteSpace(Header) ? $"Question {Index + 1}" : Header;

    public ObservableCollection<QuestionOptionVm> Options { get; } = new();

    [ObservableProperty]
    private string _customText = string.Empty;

    public IReadOnlyList<string> SelectedLabels =>
        Options.Where(o => o.IsSelected).Select(o => o.Label).ToList();

    public string? CustomAnswer =>
        string.IsNullOrWhiteSpace(CustomText) ? null : CustomText.Trim();

    /// <summary>Called when an option becomes selected; enforces single choice.</summary>
    public void OnOptionSelected(QuestionOptionVm selected)
    {
        if (IsMultiSelect)
            return;

        foreach (var option in Options)
        {
            if (!ReferenceEquals(option, selected) && option.IsSelected)
                option.IsSelected = false;
        }
    }
}

/// <summary>One selectable option of a <see cref="QuestionPromptVm"/>.</summary>
public sealed partial class QuestionOptionVm : ObservableObject
{
    private readonly QuestionPromptVm _owner;

    public QuestionOptionVm(QuestionPromptVm owner, string label, string? description)
    {
        _owner = owner;
        Label = label;
        Description = description ?? string.Empty;
        IsSingleSelect = owner.IsSingleSelect;
        IsMultiSelect = owner.IsMultiSelect;
    }

    public string Label { get; }
    public string Description { get; }
    public bool IsSingleSelect { get; }
    public bool IsMultiSelect { get; }

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
            _owner.OnOptionSelected(this);
    }
}
