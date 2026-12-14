using CommunityToolkit.Mvvm.ComponentModel;

namespace CerebraStill.ViewModels;

/// <summary>
/// The five user-facing stage states (issue: Build the MVP Avalonia UI). The persisted
/// <see cref="Models.PipelineStatus"/> enum has since gained a Pending member (MVP pipeline
/// integration ticket), but the UI keeps its own display enum — the view is driven by progress
/// reports, never by persisted status values directly.
/// </summary>
public enum UiStageStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One display stage in the pipeline status list. Deliberately NOT a <see cref="ViewModelBase"/>: the
/// ViewLocator would try to render a missing *View for it. Plain observable item bound through an
/// ItemsControl DataTemplate (issue: Build the MVP Avalonia UI).
/// </summary>
public sealed partial class StageStatusItem : ObservableObject
{
    public StageStatusItem(int index, string name)
    {
        Index = index;
        Name = name;
    }

    /// <summary>Zero-based position in the nine-stage display list.</summary>
    public int Index { get; }

    /// <summary>The stage's user-facing name.</summary>
    public string Name { get; }

    [ObservableProperty]
    private UiStageStatus _status = UiStageStatus.Pending;

    /// <summary>The status symbol (✓ ● ○ ✗ ⊘) — computed here so the XAML stays logic-free.</summary>
    public string Symbol => Status switch
    {
        UiStageStatus.Completed => "✓",
        UiStageStatus.Running => "●",
        UiStageStatus.Failed => "✗",
        UiStageStatus.Cancelled => "⊘",
        _ => "○",
    };

    partial void OnStatusChanged(UiStageStatus value) => OnPropertyChanged(nameof(Symbol));
}