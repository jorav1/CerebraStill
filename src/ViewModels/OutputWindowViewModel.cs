using CommunityToolkit.Mvvm.Input;

namespace CerebraStill.ViewModels;

/// <summary>
/// DataContext of the dedicated reading window for the generated output: a wide, wrapped, read-only
/// view of the script. A passive snapshot — title and content are captured when the window opens —
/// and the Export command delegates to the main window's project-folder-aware export so both entry
/// points behave identically. The view only binds.
/// </summary>
public sealed partial class OutputWindowViewModel : ViewModelBase
{
    private readonly Func<Task> _export;

    public OutputWindowViewModel(string titleText, string contentText, Func<Task> export)
    {
        TitleText = titleText;
        ContentText = contentText;
        _export = export;
    }

    /// <summary>Window title — captured when the window opened.</summary>
    public string TitleText { get; }

    /// <summary>The generated output, verbatim — captured when the window opened.</summary>
    public string ContentText { get; }

    /// <summary>Raised by the Close button; the window subscribes (SettingsWindow pattern).</summary>
    public event Action? CloseRequested;

    /// <summary>Runs the main window's export: the project folder when one is set, the save dialog otherwise.</summary>
    [RelayCommand]
    private async Task ExportAsync() => await _export();

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();
}