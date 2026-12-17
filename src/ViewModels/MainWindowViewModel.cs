using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CerebraStill.Models;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Export.Abstractions;

namespace CerebraStill.ViewModels;

/// <summary>A project entry in the sidebar. Plain record — the ViewLocator only renders ViewModelBase types.</summary>
public sealed record ProjectItem(Guid Id, string Name, string? RootDirectory = null);

/// <summary>A book entry in the sidebar. Plain record — the ViewLocator only renders ViewModelBase types.</summary>
public sealed record BookItem(Guid Id, string Title);

/// <summary>
/// A duration preset in the target-duration selector (issue: Output Duration Presets and Duration Estimation).
/// Plain record — presets are UI convenience only; selecting one sets TargetMinutes, which is the value
/// handed to the pipeline. Minutes is null for the Custom entry (the user types the value).
/// </summary>
public sealed record DurationPreset(string Name, double? Minutes);

/// <summary>
/// One saved output in the history list (issue: Multiple Saved Output Versions). Plain record —
/// the ViewLocator only renders ViewModelBase types. The display strings are precomputed so the
/// view stays logic-free; Title carries a creation-date fallback for legacy rows without a stored title.
/// </summary>
public sealed record OutputHistoryItem(Guid Id, string Title, string DurationText, string CreatedText);

/// <summary>
/// The MVP control panel view model (issue: Build the MVP Avalonia UI). Owns no business logic — every
/// pipeline, import and persistence operation is delegated to the registered services; the view only binds.
/// </summary>
public partial class MainWindowViewModel : ViewModelBase
{
    private readonly IProjectService _projects;
    private readonly IBookService _books;
    private readonly IDocumentImportService _documentImport;
    private readonly IPipelineOrchestrator _pipeline;
    private readonly LlmSettings _llmSettings;
    private readonly ILlmSettingsStore _llmSettingsStore;
    private readonly IPromptStore _prompts;
    private readonly IDurationCalculationService _durations;
    private readonly IExportService _export;
    private readonly IOutputHistoryService _history;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Stopwatch _elapsed = new();
    private CancellationTokenSource? _runCancellation;
    private Guid? _openedOutputId; // the output currently shown in the pane — deleted ones must clear it.
    private long? _currentOutputWordCount; // script-only word count of the displayed output — the duration statistics and export metadata must exclude the pipeline metadata sections.

    public MainWindowViewModel(
        IProjectService projects,
        IBookService books,
        IDocumentImportService documentImport,
        IPipelineOrchestrator pipeline,
        LlmSettings llmSettings,
        ILlmSettingsStore llmSettingsStore,
        IPromptStore prompts,
        IDurationCalculationService durations,
        IExportService export,
        IOutputHistoryService history)
    {
        _projects = projects;
        _books = books;
        _documentImport = documentImport;
        _pipeline = pipeline;
        _llmSettings = llmSettings;
        _llmSettingsStore = llmSettingsStore;
        _prompts = prompts;
        _durations = durations;
        _export = export;
        _history = history;

        Stages = new ObservableCollection<StageStatusItem>(
            PipelineDisplayStages.Names.Select((name, index) => new StageStatusItem(index, name)));

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) => ElapsedText = "Elapsed " + FormatElapsed(_elapsed.Elapsed);

        _ = LoadProjectsAsync(); // fire-and-forget: the sidebar list simply stays empty until the workspace DB answers.
    }

    /// <summary>
    /// Set by App after construction — file dialogs and the clipboard need the window's TopLevel.
    /// Kept out of the view so the view itself contains no logic.
    /// </summary>
    public Window? HostWindow { get; set; }

    // ---------- sidebar ----------

    /// <summary>All workspace projects.</summary>
    public ObservableCollection<ProjectItem> Projects { get; } = new();

    /// <summary>Books of the current project.</summary>
    public ObservableCollection<BookItem> Books { get; } = new();

    [ObservableProperty]
    private ProjectItem? _selectedProject;

    [NotifyCanExecuteChangedFor(nameof(StartProcessingCommand), nameof(RetryCommand), nameof(RegenerateCommand), nameof(CancelCommand))]
    [ObservableProperty]
    private BookItem? _selectedBook;

    [ObservableProperty]
    private string? _currentProjectText;

    [ObservableProperty]
    private string _newProjectName = "";

    partial void OnSelectedProjectChanged(ProjectItem? value) => _ = LoadBooksAsync(value);

    partial void OnSelectedBookChanged(BookItem? value)
    {
        _ = LoadBookInfoAsync(value);
        _ = LoadOutputHistoryAsync(value); // the saved-output history belongs to the selected book.
    }

    // ---------- book information ----------

    [ObservableProperty]
    private string? _bookTitle;

    [ObservableProperty]
    private string? _bookAuthor;

    [ObservableProperty]
    private string? _bookPagesText;

    [ObservableProperty]
    private string? _bookWordsText;

    [ObservableProperty]
    private string? _bookChunksText;

    [ObservableProperty]
    private string? _bookFile;

    [ObservableProperty]
    private string? _bookHash;

    // ---------- pipeline run state ----------

    /// <summary>Arbitrary positive target duration in minutes — the UI is deliberately not restricted to 1–2 minutes.</summary>
    [NotifyCanExecuteChangedFor(nameof(StartProcessingCommand), nameof(RetryCommand), nameof(RegenerateCommand))]
    [ObservableProperty]
    private double _targetMinutes = 2.0;

    /// <summary>
    /// Optional user guidance for what the distillation should focus on (issue: Custom Focus Instructions).
    /// Untrusted user input: the orchestrator normalizes it, enforces the length limit, and never lets it
    /// override system-level constraints. Empty behaves exactly like no focus at all.
    /// </summary>
    [ObservableProperty]
    private string _focusInstructions = "";

    /// <summary>
    /// The four fixed presets plus the Custom entry (issue: Output Duration Presets and Duration Estimation).
    /// Presets are convenient configurations for the existing duration-based distillation — selecting one
    /// simply sets <see cref="TargetMinutes"/>, the same value the pipeline already receives.
    /// </summary>
    public static IReadOnlyList<DurationPreset> DurationPresets { get; } =
    [
        new("Quick Overview", 2),
        new("Key Takeaways", 5),
        new("Short Read", 10),
        new("In-depth Summary", 20),
        new("Custom", null),
    ];

    private bool _applyingPreset;

    /// <summary>The currently selected preset; typing a value that matches no preset switches the selection to Custom.</summary>
    [ObservableProperty]
    private DurationPreset? _selectedPreset = DurationPresets[0];

    partial void OnSelectedPresetChanged(DurationPreset? value)
    {
        // One-directional: a preset selection overwrites the target value. The Custom entry leaves the
        // value untouched — the existing TextBox is the Custom input.
        if (value?.Minutes is double minutes)
        {
            _applyingPreset = true;
            TargetMinutes = minutes;
            _applyingPreset = false;
        }
    }

    partial void OnTargetMinutesChanged(double value)
    {
        if (!_applyingPreset && !DurationPresets.Any(p => p.Minutes == value))
            SelectedPreset = DurationPresets[^1]; // reflect a hand-typed value in the selector
    }

    [NotifyCanExecuteChangedFor(nameof(StartProcessingCommand), nameof(RetryCommand), nameof(RegenerateCommand), nameof(CancelCommand))]
    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private double _overallProgress;

    [ObservableProperty]
    private string _currentStageText = "Idle";

    [ObservableProperty]
    private string _elapsedText = "Elapsed 00:00";

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string? _errorMessage;

    [NotifyCanExecuteChangedFor(nameof(CopyCommand), nameof(SaveCommand))]
    [ObservableProperty]
    private bool _hasOutput;

    [ObservableProperty]
    private string? _outputText;

    // ---------- duration statistics (issue: Output Duration Presets and Duration Estimation) ----------
    // Computed by IDurationCalculationService from the final generated text; the view model only formats.

    [ObservableProperty]
    private bool _hasDurationStats;

    [ObservableProperty]
    private string _wordCountText = "";

    [ObservableProperty]
    private string _readingDurationText = "";

    [ObservableProperty]
    private string _speakingDurationText = "";

    [ObservableProperty]
    private string _targetDurationText = "";

    [ObservableProperty]
    private string _actualDurationText = "";

    [ObservableProperty]
    private string _differenceDurationText = "";
    /// <summary>The nine display stages, in execution order.</summary>
    public ObservableCollection<StageStatusItem> Stages { get; }

    // ---------- saved outputs (issue: Multiple Saved Output Versions) ----------

    /// <summary>The selected book's saved outputs, newest first.</summary>
    public ObservableCollection<OutputHistoryItem> OutputHistory { get; } = new();

    /// <summary>The history entry the Open/Delete commands act on.</summary>
    [NotifyCanExecuteChangedFor(nameof(OpenOutputCommand), nameof(DeleteOutputCommand))]
    [ObservableProperty]
    private OutputHistoryItem? _selectedOutput;

    /// <summary>
    /// Status message for the Saved Outputs section (issue: Output History and Generation Metadata UI):
    /// empty-state, load-failure or deletion feedback. Null hides the hint. Reserved for the history
    /// section — pipeline run failures keep using the HasError/ErrorMessage panel with its Retry button.
    /// </summary>
    [ObservableProperty]
    private string? _outputHistoryMessage;

    /// <summary>True when a Saved Outputs status message is shown — the view binds IsVisible to this.</summary>
    public bool HasOutputHistoryMessage => OutputHistoryMessage is not null;

    partial void OnOutputHistoryMessageChanged(string? value) => OnPropertyChanged(nameof(HasOutputHistoryMessage));

    // ---------- generation metadata of the opened output (issue: Output History and Generation Metadata UI) ----------
    // Precomputed display strings, populated only by OpenOutputAsync from the stored GeneratedOutputDetail.

    /// <summary>True while the generation-metadata panel of an opened output is shown.</summary>
    [ObservableProperty]
    private bool _hasOutputMetadata;

    [ObservableProperty]
    private string _outputTitleText = "—";

    [ObservableProperty]
    private string _outputTargetDurationText = "—";

    [ObservableProperty]
    private string _outputActualDurationText = "—";

    [ObservableProperty]
    private string _outputWordCountText = "—";

    [ObservableProperty]
    private string _outputGeneratedText = "—";

    [ObservableProperty]
    private string _outputModelText = "—";

    /// <summary>True when the opened output was generated with focus instructions — the Focus row hides otherwise.</summary>
    [ObservableProperty]
    private bool _hasOutputFocus;

    [ObservableProperty]
    private string _outputFocusText = "";

    /// <summary>Resets the generation-metadata panel and the tracked script word count to their hidden state (new run starts, or the displayed output is deleted).</summary>
    private void ClearOutputMetadata()
    {
        HasOutputMetadata = false;
        HasOutputFocus = false;
        OutputTitleText = OutputTargetDurationText = OutputActualDurationText =
            OutputWordCountText = OutputGeneratedText = OutputModelText = "—";
        OutputFocusText = "";
        _currentOutputWordCount = null;
    }

    // ---------- commands ----------

    [RelayCommand]
    private async Task CreateProjectAsync()
    {
        var name = NewProjectName.Trim();
        if (name.Length == 0)
            return;

        var project = await _projects.CreateProjectAsync(name);
        NewProjectName = "";
        await LoadProjectsAsync();
        SelectProject(project.Id);
    }

    /// <summary>
    /// Opens a project by folder: a project whose name matches the folder is selected and re-pointed at
    /// it, otherwise a new project named after the folder is created. The folder path is stored on the
    /// project (RootDirectory) so the PDF import picker can start inside it. Projects live in the
    /// workspace database, so the folder name is the only naming convention available without a
    /// settings UI (out of scope for the MVP).
    /// </summary>
    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        var storage = TopLevel.GetTopLevel(HostWindow)?.StorageProvider;
        if (storage is null)
            return;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open project folder" });
        var folder = folders.FirstOrDefault();
        if (folder is null)
            return;

        var name = folder.Name;
        var folderPath = folder.Path.LocalPath;
        var existing = (await _projects.GetAllProjectsAsync()).FirstOrDefault(p => p.Name == name);

        Guid projectId;
        if (existing is null)
            projectId = (await _projects.CreateProjectAsync(name, rootDirectory: folderPath)).Id;
        else
        {
            // Re-point an existing project at the newly selected folder.
            await _projects.SetRootDirectoryAsync(existing.Id, folderPath);
            projectId = existing.Id;
        }

        await LoadProjectsAsync();
        SelectProject(projectId);
    }

    private void SelectProject(Guid id)
    {
        var item = Projects.FirstOrDefault(p => p.Id == id);
        if (item is not null)
            SelectedProject = item;
    }

    private async Task LoadProjectsAsync()
    {
        try
        {
            var all = await _projects.GetAllProjectsAsync();
            Projects.Clear();
            foreach (var project in all)
                Projects.Add(new ProjectItem(project.Id, project.Name, project.RootDirectory));
        }
        catch (Exception ex)
        {
            // The workspace database may still be migrating at startup — the list simply stays empty.
            Debug.WriteLine($"Project list could not be loaded: {ex}");
        }
    }

    private async Task LoadBooksAsync(ProjectItem? project)
    {
        CurrentProjectText = project?.RootDirectory is null ? project?.Name : $"{project.Name} — {project.RootDirectory}";
        Books.Clear();
        SelectedBook = null;
        if (project is null)
            return;

        try
        {
            var books = await _books.GetBooksByProjectAsync(project.Id);
            foreach (var book in books)
                Books.Add(new BookItem(book.Id, book.Title));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Book list could not be loaded: {ex}");
        }
    }

    private async Task LoadBookInfoAsync(BookItem? book)
    {
        if (book is null)
        {
            BookTitle = BookAuthor = BookPagesText = BookWordsText = BookChunksText = BookFile = BookHash = null;
            return;
        }

        try
        {
            var entity = await _books.GetBookByIdAsync(book.Id);
            if (entity is null)
                return;

            BookTitle = entity.Title;
            BookAuthor = entity.Author;
            BookPagesText = entity.PageCount?.ToString() ?? "—";
            BookWordsText = entity.WordCount?.ToString() ?? "—";
            BookChunksText = (await _books.GetChunkCountAsync(book.Id)).ToString();
            BookFile = entity.SourceFile;
            BookHash = entity.FileHash;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Book information could not be loaded: {ex}");
        }
    }

    private async Task LoadOutputHistoryAsync(BookItem? book)
    {
        OutputHistory.Clear();
        SelectedOutput = null;
        if (book is null)
        {
            OutputHistoryMessage = null;
            return;
        }

        try
        {
            var outputs = await _history.GetForBookAsync(book.Id);
            foreach (var output in outputs)
                OutputHistory.Add(ToHistoryItem(output));
            OutputHistoryMessage = outputs.Count == 0
                ? "No saved outputs yet for this book — run the pipeline to generate one."
                : null;
        }
        catch (Exception ex)
        {
            // The workspace database may still be migrating at startup — report it in the section instead of staying silent.
            Debug.WriteLine($"Output history could not be loaded: {ex}");
            OutputHistoryMessage = "Saved outputs could not be loaded.";
        }
    }

    /// <summary>Maps a summary to its list item; legacy rows without a stored title fall back to the creation date.</summary>
    private static OutputHistoryItem ToHistoryItem(GeneratedOutputSummary output)
    {
        var created = output.CreatedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var title = string.IsNullOrWhiteSpace(output.Title) ? $"Output — {created}" : output.Title;

        var parts = new List<string>();
        if (output.TargetMinutes is int target)
            parts.Add($"target {target.ToString(CultureInfo.InvariantCulture)} min");
        if (output.EstimatedSpeakingMinutes is double speaking)
            parts.Add("≈" + speaking.ToString("0.#", CultureInfo.InvariantCulture) + " min speaking");
        if (output.EstimatedReadingMinutes is double reading)
            parts.Add("≈" + reading.ToString("0.#", CultureInfo.InvariantCulture) + " min reading");

        return new OutputHistoryItem(output.Id, title, parts.Count == 0 ? "—" : string.Join(" · ", parts), created);
    }

    /// <summary>
    /// Fills the generation-metadata panel of the opened output (issue: Output History and Generation
    /// Metadata UI) from the stored detail — stored values, never recomputed. Null/missing legacy fields
    /// render "—" (matching LoadBookInfoAsync); the focus row hides when no focus was provided.
    /// </summary>
    private void PopulateOutputMetadata(GeneratedOutputDetail detail)
    {
        var created = detail.CreatedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        OutputTitleText = string.IsNullOrWhiteSpace(detail.Title) ? $"Output — {created}" : detail.Title;
        OutputTargetDurationText = detail.TargetMinutes is int target ? FormatMinutes(target) : "—";
        // "Actual" duration is the speaking-based estimate (the Duration statistics convention); legacy
        // rows without a stored estimate fall back to the value just recomputed for the statistics panel.
        OutputActualDurationText = detail.EstimatedSpeakingMinutes is double speaking
            ? FormatMinutes(speaking)
            : ActualDurationText;
        OutputWordCountText = detail.WordCount?.ToString(CultureInfo.InvariantCulture) ?? "—";
        OutputGeneratedText = created;
        OutputModelText = string.IsNullOrWhiteSpace(detail.Model) ? "—" : detail.Model;
        HasOutputFocus = !string.IsNullOrWhiteSpace(detail.FocusInstructions);
        OutputFocusText = detail.FocusInstructions ?? "";
        HasOutputMetadata = true;
    }

    [RelayCommand]
    private async Task ImportDocumentAsync()
    {
        if (SelectedProject is null)
            return;

        var storage = TopLevel.GetTopLevel(HostWindow)?.StorageProvider;
        if (storage is null)
            return;

        var options = new FilePickerOpenOptions
        {
            Title = "Import Document",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Documents") { Patterns = ["*.pdf", "*.docx", "*.odt"] }],
        };

        // Start the picker inside the project's folder when one is set and still exists.
        var projectFolder = SelectedProject.RootDirectory;
        if (projectFolder is not null && Directory.Exists(projectFolder))
        {
            var startFolder = await storage.TryGetFolderFromPathAsync(new Uri(projectFolder));
            if (startFolder is not null)
                options.SuggestedStartLocation = startFolder;
        }

        var files = await storage.OpenFilePickerAsync(options);
        var file = files.FirstOrDefault();
        if (file is null)
            return;

        try
        {
            var result = await _documentImport.ImportAsync(SelectedProject.Id, file.Path.LocalPath);
            if (!result.Success || result.Book is null)
            {
                ShowError(result.ErrorMessage ?? "The document could not be imported.");
                return;
            }

            await LoadBooksAsync(SelectedProject);
            var imported = new BookItem(result.Book.Id, result.Book.Title);
            if (Books.Any(b => b.Id == imported.Id))
                SelectedBook = imported;
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    /// <summary>Opens the LLM server settings dialog (endpoint + token) over the main window.</summary>
    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        if (HostWindow is null)
            return;

        // The dialog edits a copy of the settings; only Save applies and persists (LlmSettingsViewModel).
        var window = new Views.SettingsWindow(new LlmSettingsViewModel(_llmSettings, _llmSettingsStore));
        await window.ShowDialog(HostWindow);
    }
    /// <summary>Opens the prompt editor dialog (the system prompt of each LLM stage) over the main window.</summary>
    [RelayCommand]
    private async Task OpenPromptsAsync()
    {
        if (HostWindow is null)
            return;

        // The dialog edits copies of the effective prompts; only Save applies and persists (PromptsViewModel).
        var window = new Views.PromptsWindow(new PromptsViewModel(_prompts));
        await window.ShowDialog(HostWindow);
    }
    [RelayCommand(CanExecute = nameof(CanStartProcessing))]
    private Task StartProcessingAsync() => RunPipelineAsync();

    [RelayCommand(CanExecute = nameof(CanStartProcessing))]
    private Task RetryAsync() => RunPipelineAsync();

    /// <summary>Re-runs the pipeline for the same book and duration; resumable stages make this safe.</summary>
    [RelayCommand(CanExecute = nameof(CanStartProcessing))]
    private Task RegenerateAsync() => RunPipelineAsync();

    private bool CanStartProcessing() => !IsRunning && SelectedBook is not null && TargetMinutes > 0;

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _runCancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(HasOutput))]
    private async Task CopyAsync()
    {
        if (OutputText is null)
            return;
        var clipboard = TopLevel.GetTopLevel(HostWindow)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(OutputText);
    }

    /// <summary>
    /// Exports the generated output (issue: Markdown and Plain Text Export). A project with a folder
    /// set exports straight into that folder — the deterministic default, because Avalonia's save
    /// dialog cannot be pre-seeded to a directory (FilePickerSaveOptions has no such property);
    /// otherwise the native save dialog picks the file. The extension decides the format
    /// (.txt → plain text, anything else → Markdown); the file carries a metadata header via
    /// IExportService. Failures report through ShowError.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasOutput))]
    private Task SaveAsync() => ExportCurrentOutputAsync();

    /// <summary>
    /// The export behind both entry points — the Save button and the reading window's Export button:
    /// the project folder when one is set, the native save dialog otherwise. One behavior, no drift.
    /// </summary>
    private async Task ExportCurrentOutputAsync()
    {
        if (OutputText is null)
            return;

        var folder = ExportFolder;
        if (folder is not null)
        {
            // Collision-safe: "Book.md", then "Book (2).md", … — an export never overwrites a file.
            var path = UniquePath(folder, BuildSuggestedFileName(BookTitle), ".md");
            try
            {
                await ExportToPathAsync(path);
                OutputHistoryMessage = $"Exported to {path}.";
            }
            catch (Exception ex) // IOException, UnauthorizedAccessException and anything else — never crash the app.
            {
                ShowError(ex.Message);
            }
            return;
        }

        var storage = TopLevel.GetTopLevel(HostWindow)?.StorageProvider;
        if (storage is null)
            return;

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save generated output",
            SuggestedFileName = BuildSuggestedFileName(BookTitle),
            DefaultExtension = "md", // format is decided by the typed extension: .txt → plain text, anything else Markdown
        });
        if (file is null)
            return; // user cancelled

        try
        {
            var localPath = file.Path.LocalPath;
            if (string.IsNullOrEmpty(localPath))
            {
                ShowError("The selected location could not be written to.");
                return;
            }

            await ExportToPathAsync(localPath);
        }
        catch (Exception ex) // IOException, UnauthorizedAccessException and anything else — never crash the app.
        {
            ShowError(ex.Message);
        }
    }

    /// <summary>
    /// Writes the output to an explicit path: the extension decides the format, and the metadata
    /// describes the generated script via the tracked script-only word count (legacy outputs without
    /// a tracked count fall back to the full text).
    /// </summary>
    private async Task ExportToPathAsync(string localPath)
    {
        var format = string.Equals(Path.GetExtension(localPath), ".txt", StringComparison.OrdinalIgnoreCase)
            ? ExportFormat.PlainText
            : ExportFormat.Markdown;

        // The metadata describes the generated script: the tracked word count (set on run completion
        // and when opening a saved output) excludes the appendix and omission section. Outputs without
        // a tracked count (legacy) fall back to the full text.
        var estimate = _currentOutputWordCount is long words
            ? _durations.Estimate((int)words, TargetMinutes > 0 ? TargetMinutes : 1)
            : _durations.Estimate(OutputText, TargetMinutes > 0 ? TargetMinutes : 1);
        var metadata = new ExportMetadata(
            BookTitle,
            BookAuthor,
            TargetMinutes,
            estimate.WordCount,
            estimate.EstimatedReadingMinutes,
            estimate.EstimatedSpeakingMinutes,
            DateTime.UtcNow);

        await _export.ExportAsync(localPath, OutputText, format, metadata);
    }

    /// <summary>The selected project's folder when it is set and exists — the export default; null routes to the save dialog.</summary>
    private string? ExportFolder =>
        SelectedProject?.RootDirectory is { Length: > 0 } folder && Directory.Exists(folder) ? folder : null;

    /// <summary>Filesystem-safe base name from the book title (invalid characters → '_', empty → "output").</summary>
    internal static string BuildSuggestedFileName(string? bookTitle)
    {
        var suggested = (bookTitle ?? "output").Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            suggested = suggested.Replace(c, '_');
        return suggested.Length == 0 ? "output" : suggested;
    }

    /// <summary>Collision-safe destination: "name.md", then "name (2).md", "name (3).md", … — never overwrites.</summary>
    internal static string UniquePath(string folder, string baseName, string extension)
    {
        var candidate = Path.Combine(folder, baseName + extension);
        for (var n = 2; File.Exists(candidate); n++)
            candidate = Path.Combine(folder, $"{baseName} ({n}){extension}");
        return candidate;
    }

    private Window? _outputWindow; // the dedicated reading window, when open — reopening activates it instead of stacking windows.

    /// <summary>
    /// Opens the generated output in a dedicated reading window (easier to read than the control
    /// pane). Its Export button runs the same project-folder-aware export as the Save button; the
    /// content is a snapshot taken when the window opens.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasOutput))]
    private void OpenOutputWindow()
    {
        if (OutputText is null)
            return;

        if (_outputWindow is { IsVisible: true })
        {
            _outputWindow.Activate();
            return;
        }

        var window = new Views.OutputWindow(new OutputWindowViewModel(
            BookTitle is { Length: > 0 } title ? $"{title} — Distillation" : "Generated output",
            OutputText,
            ExportCurrentOutputAsync));
        window.Closed += (_, _) => _outputWindow = null;
        _outputWindow = window;
        window.Show();
    }

    // ---------- saved outputs commands (issue: Multiple Saved Output Versions) ----------

    private bool CanOpenOutput() => SelectedOutput is not null;

    /// <summary>Opens the selected saved output: loads its content into the pane and refreshes the statistics.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenOutput))]
    private async Task OpenOutputAsync()
    {
        var item = SelectedOutput;
        if (item is null)
            return;

        try
        {
            var detail = await _history.GetAsync(item.Id);
            if (detail is null)
            {
                await LoadOutputHistoryAsync(SelectedBook); // the row is gone — just refresh the list.
                return;
            }

            _openedOutputId = detail.Id;
            OutputText = detail.Content;
            HasOutput = true;
            // The stored whole-minute target drives the statistics; legacy rows fall back to the
            // current TextBox value (guarded positive, matching SaveAsync's estimate guard).
            var target = detail.TargetMinutes is int stored && stored > 0 ? stored : (TargetMinutes > 0 ? TargetMinutes : 1);
            // The persisted word count measures the script only; a legacy row without it falls back to
            // the full text (whose statistics then include the metadata sections, as before).
            _currentOutputWordCount = detail.WordCount;
            if (detail.WordCount is long words)
                UpdateDurationStats((int)words, target);
            else
                UpdateDurationStats(detail.Content, target);
            PopulateOutputMetadata(detail);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private bool CanDeleteOutput() => SelectedOutput is not null;

    /// <summary>Deletes the selected saved output — only its GeneratedOutputs row; the book and all
    /// pipeline artifacts survive. Deleting the currently displayed output clears the pane.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteOutput))]
    private async Task DeleteOutputAsync()
    {
        var item = SelectedOutput;
        if (item is null)
            return;

        try
        {
            await _history.DeleteAsync(item.Id);
            if (_openedOutputId == item.Id)
            {
                _openedOutputId = null;
                OutputText = null;
                HasOutput = false;
                HasDurationStats = false;
                ClearOutputMetadata();
            }
            await LoadOutputHistoryAsync(SelectedBook);
            OutputHistoryMessage = "Output deleted.";
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    // ---------- pipeline run ----------

    private async Task RunPipelineAsync()
    {
        var book = SelectedBook;
        if (book is null || IsRunning || TargetMinutes <= 0)
            return;

        IsRunning = true;
        HasError = false;
        ErrorMessage = null;
        HasOutput = false;
        OutputText = null;
        HasDurationStats = false;
        ClearOutputMetadata();
        OutputHistoryMessage = null;
        OverallProgress = 0;
        ResetStages();

        _elapsed.Restart();
        ElapsedText = "Elapsed 00:00";
        _elapsedTimer.Start();
        _runCancellation = new CancellationTokenSource();

        try
        {
            // Progress<T> captures the UI sync context, so reports land back on the UI thread.
            var progress = new Progress<PipelineProgress>(OnProgress);
            var output = await Task.Run(() => _pipeline.RunAsync(book.Id, TargetMinutes, progress, _runCancellation.Token, FocusInstructions));

            OutputText = output.Content;
            HasOutput = true;
            _currentOutputWordCount = output.WordCount;
            UpdateDurationStats(output);
            OverallProgress = 100;
            CurrentStageText = "Completed";
            foreach (var stage in Stages)
                stage.Status = UiStageStatus.Completed;
            _openedOutputId = output.OutputId;
            await LoadOutputHistoryAsync(book); // the fresh generation is now a saved output.
        }
        catch (OperationCanceledException)
        {
            // Cancellation and LLM timeouts both surface here, by design (see IPipelineOrchestrator).
            CurrentStageText = "Cancelled";
            foreach (var stage in Stages.Where(s => s.Status == UiStageStatus.Running))
                stage.Status = UiStageStatus.Cancelled;
        }
        catch (PipelineFailedException ex)
        {
            var stageName = PipelineDisplayStages.Names[(int)ex.Stage];
            foreach (var stage in Stages.Where(s => s.Status == UiStageStatus.Running))
                stage.Status = UiStageStatus.Failed;
            CurrentStageText = stageName + " failed";
            ShowError($"{stageName} failed\n\n{ex.Message}");
        }
        catch (Exception ex)
        {
            CurrentStageText = "Failed";
            ShowError(ex.Message);
        }
        finally
        {
            _elapsedTimer.Stop();
            _elapsed.Stop();
            IsRunning = false;
            _runCancellation?.Dispose();
            _runCancellation = null;
        }
    }

    private void OnProgress(PipelineProgress progress)
    {
        CurrentStageText = progress.Message;
        OverallProgress = progress.OverallProgress;
        foreach (var stage in Stages)
        {
            if (stage.Index < progress.StageIndex)
                stage.Status = UiStageStatus.Completed;
            else if (stage.Index == progress.StageIndex)
                stage.Status = UiStageStatus.Running;
        }
    }

    private void ResetStages()
    {
        foreach (var stage in Stages)
            stage.Status = UiStageStatus.Pending;
    }

    private void ShowError(string message)
    {
        ErrorMessage = message;
        HasError = true;
    }

    /// <summary>Computes the six duration statistics from the output's script-only word count and formats them for display.</summary>
    private void UpdateDurationStats(GeneratedOutput output)
    {
        // The displayed target is the very value handed to the pipeline (the TextBox double), not the
        // whole-minute value stored on the GeneratedOutputs row.
        UpdateDurationStats(output.WordCount, TargetMinutes);
    }

    /// <summary>The same six statistics for text without a persisted script-only word count (legacy rows):
    /// the full text is measured, pipeline metadata sections included.</summary>
    private void UpdateDurationStats(string content, double targetMinutes) =>
        UpdateDurationStats(_durations.CountWords(content), targetMinutes);

    /// <summary>The six statistics for a measured script-only word count and target minutes (issue: Multiple
    /// Saved Output Versions — opening a saved output uses its stored target; a fresh run uses the TextBox value).</summary>
    private void UpdateDurationStats(int wordCount, double targetMinutes)
    {
        var estimate = _durations.Estimate(wordCount, targetMinutes);
        WordCountText = estimate.WordCount.ToString(CultureInfo.InvariantCulture);
        ReadingDurationText = FormatMinutes(estimate.EstimatedReadingMinutes);
        SpeakingDurationText = FormatMinutes(estimate.EstimatedSpeakingMinutes);
        TargetDurationText = FormatMinutes(estimate.TargetMinutes);
        ActualDurationText = FormatMinutes(estimate.ActualEstimatedMinutes);
        DifferenceDurationText = (estimate.DifferenceMinutes >= 0 ? "+" : string.Empty) + FormatMinutes(estimate.DifferenceMinutes);
        HasDurationStats = true;
    }

    /// <summary>One rounding rule for every displayed duration: one decimal place, away from zero, invariant culture — never NaN.</summary>
    private static string FormatMinutes(double minutes) =>
        Math.Round(minutes, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture) + " min";

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
}