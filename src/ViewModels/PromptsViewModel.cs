using CommunityToolkit.Mvvm.Input;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.ViewModels;

/// <summary>
/// View model for the prompt editor dialog. Edits copies of the effective system prompts; Save applies
/// and persists the overrides (a stage whose text equals the built-in default, or is blank, resets to
/// the default), Cancel discards everything.
/// </summary>
public sealed partial class PromptsViewModel : ViewModelBase
{
    private readonly IPromptStore _store;

    public PromptsViewModel(IPromptStore store)
    {
        _store = store;
        Prompts =
        [
            new PromptEditItem(store, PromptKind.KnowledgeExtraction, "Knowledge Extraction"),
            new PromptEditItem(store, PromptKind.NarrativePlanning, "Narrative Planning"),
            new PromptEditItem(store, PromptKind.OutputGeneration, "Output Generation"),
        ];
    }

    /// <summary>One editable prompt per LLM stage, in pipeline order.</summary>
    public IReadOnlyList<PromptEditItem> Prompts { get; }

    /// <summary>Raised when the dialog is done (saved or cancelled); the view closes on it.</summary>
    public event Action? CloseRequested;

    [RelayCommand]
    private async Task SaveAsync()
    {
        // Equal-to-default (or blank) text resets the stage — the store never persists a blank prompt.
        var overrides = Prompts.ToDictionary(p => p.Kind, p => (string?)p.Text);
        await _store.SaveOverridesAsync(overrides);
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();
}