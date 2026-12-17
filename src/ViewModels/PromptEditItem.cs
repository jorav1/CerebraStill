using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.ViewModels;

/// <summary>
/// One editable prompt in the prompts dialog: the effective system prompt as an editable text copy,
/// plus reset-to-default. Deliberately not a ViewModelBase — bound via the tabs' DataTemplate
/// (StageStatusItem precedent).
/// </summary>
public sealed partial class PromptEditItem : ObservableObject
{
    public PromptEditItem(IPromptStore store, PromptKind kind, string displayName)
    {
        Kind = kind;
        DisplayName = displayName;
        DefaultText = store.GetDefaultSystemPrompt(kind);
        _text = store.GetSystemPrompt(kind);
    }

    public PromptKind Kind { get; }

    public string DisplayName { get; }

    /// <summary>The built-in default prompt — the reset target and the "unmodified" baseline.</summary>
    public string DefaultText { get; }

    /// <summary>True while the edited text differs from the built-in default.</summary>
    public bool IsModified => !string.Equals(Text, DefaultText, StringComparison.Ordinal);

    [ObservableProperty]
    private string _text;

    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(IsModified));

    [RelayCommand]
    private void Reset() => Text = DefaultText;
}