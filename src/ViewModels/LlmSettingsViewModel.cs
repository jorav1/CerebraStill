using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CerebraStill.Models;
using CerebraStill.Services.Llm.Abstractions;

namespace CerebraStill.ViewModels;

/// <summary>
/// View model for the LLM server settings dialog. Edits a copy of the live settings; Save applies
/// the changes to the singleton and persists them, Cancel discards everything.
/// </summary>
public sealed partial class LlmSettingsViewModel : ViewModelBase
{
    private readonly LlmSettings _target;
    private readonly ILlmSettingsStore _store;

    public LlmSettingsViewModel(LlmSettings target, ILlmSettingsStore store)
    {
        _target = target;
        _store = store;
        _endpoint = target.Endpoint;
        _apiKey = target.ApiKey;
        _model = target.Model;
        _temperature = target.Temperature;
        _maxTokens = target.MaxTokens;
        _timeoutSeconds = target.Timeout.TotalSeconds;
        _readingWordsPerMinute = target.ReadingWordsPerMinute;
        _speakingWordsPerMinute = target.SpeakingWordsPerMinute;
        _enableFigureVision = target.EnableFigureVision;
    }

    /// <summary>Raised when the dialog is done (saved or cancelled); the view closes on it.</summary>
    public event Action? CloseRequested;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private string _endpoint;

    [ObservableProperty]
    private string? _apiKey;
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private string _model;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private double _temperature;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private int _maxTokens;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private double _timeoutSeconds;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private double _readingWordsPerMinute;

    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [ObservableProperty]
    private double _speakingWordsPerMinute;

    [ObservableProperty]
    private bool _enableFigureVision;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        _target.Endpoint = Endpoint.Trim();
        _target.ApiKey = string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim();
        _target.Model = Model.Trim();
        _target.Temperature = Temperature;
        _target.MaxTokens = MaxTokens;
        _target.Timeout = TimeSpan.FromSeconds(TimeoutSeconds);
        _target.ReadingWordsPerMinute = ReadingWordsPerMinute;
        _target.SpeakingWordsPerMinute = SpeakingWordsPerMinute;
        _target.EnableFigureVision = EnableFigureVision;
        await _store.SaveAsync(_target);
        CloseRequested?.Invoke();
    }

    private bool CanSave() =>
        !string.IsNullOrWhiteSpace(Endpoint) &&
        !string.IsNullOrWhiteSpace(Model) &&
        Temperature is >= 0 and <= 2 &&
        MaxTokens > 0 &&
        TimeoutSeconds > 0 &&
        ReadingWordsPerMinute > 0 &&
        SpeakingWordsPerMinute > 0;

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();
}