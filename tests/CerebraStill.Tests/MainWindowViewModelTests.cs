using CerebraStill.Data.Entities;
using CerebraStill.Models;
using CerebraStill.ViewModels;
using Xunit;
using CerebraStill.Services.Export.Abstractions;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Output;

namespace CerebraStill.Tests;

/// <summary>
/// Main-window view-model tests for the saved-output history UI (issue: Output History and
/// Generation Metadata UI): history loading, empty state, load-failure state, and the
/// open/delete navigation behaviour with its generation metadata. The view model is constructed
/// with hand-rolled fakes (precedent: PipelineOrchestratorTests); the real
/// DurationCalculationService and LlmSettings are used because the metadata/statistics formatting
/// depends on them. OnSelectedBookChanged fires LoadOutputHistoryAsync fire-and-forget, so the
/// tests synchronize with WaitUntilAsync instead of fixed delays.
/// </summary>
public sealed class MainWindowViewModelTests
{
    private static readonly DateTime CreatedUtc = new(2025, 3, 14, 9, 5, 0, DateTimeKind.Utc);
    private const string CreatedText = "2025-03-14 09:05";

    // ---------- history loading ----------

    [Fact]
    public async Task SelectedBook_LoadsOutputHistory_NewestFirstWithFormattedRows()
    {
        var history = new FakeOutputHistoryService();
        history.BookOutputs.Add(Summary(id: Guid.NewGuid(), title: "2-minute Markdown", targetMinutes: 2,
            wordCount: 260, readingMinutes: 1.3, speakingMinutes: 2.0, model: "test-model"));
        history.BookOutputs.Add(LegacySummary(Guid.NewGuid())); // legacy row: no title/metadata stored
        var vm = CreateViewModel(history);

        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");

        await WaitUntilAsync(() => vm.OutputHistory.Count == 2);
        Assert.Equal(2, vm.OutputHistory.Count);
        Assert.Null(vm.OutputHistoryMessage); // a non-empty history shows no status message

        var first = vm.OutputHistory[0];
        Assert.Equal("2-minute Markdown", first.Title);
        Assert.Equal("target 2 min · ≈2 min speaking · ≈1.3 min reading", first.DurationText);
        Assert.Equal(CreatedText, first.CreatedText);

        var legacy = vm.OutputHistory[1];
        Assert.Equal($"Output — {CreatedText}", legacy.Title); // creation-date fallback for legacy rows
        Assert.Equal("—", legacy.DurationText);
    }

    // ---------- empty state ----------

    [Fact]
    public async Task SelectedBook_WithoutOutputs_ShowsEmptyStateMessage()
    {
        var history = new FakeOutputHistoryService(); // no canned outputs
        var vm = CreateViewModel(history);

        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");

        await WaitUntilAsync(() => history.GetForBookCalls == 1);
        Assert.Empty(vm.OutputHistory);
        Assert.NotNull(vm.OutputHistoryMessage);
        Assert.Contains("No saved outputs", vm.OutputHistoryMessage);
        Assert.True(vm.HasOutputHistoryMessage);
    }

    // ---------- error state ----------

    [Fact]
    public async Task SelectedBook_WhenHistoryLoadFails_ShowsFailureMessageAndDoesNotThrow()
    {
        var history = new FakeOutputHistoryService { ThrowOnGetForBook = true };
        var vm = CreateViewModel(history);

        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");

        await WaitUntilAsync(() => history.GetForBookCalls == 1);
        Assert.Empty(vm.OutputHistory);
        Assert.Equal("Saved outputs could not be loaded.", vm.OutputHistoryMessage);
        Assert.True(vm.HasOutputHistoryMessage);
    }

    // ---------- navigation: open ----------

    [Fact]
    public async Task OpenOutput_LoadsContentAndGenerationMetadata()
    {
        var history = new FakeOutputHistoryService();
        var outputId = Guid.NewGuid();
        history.BookOutputs.Add(Summary(outputId, "In-depth Summary", targetMinutes: 20,
            wordCount: 2600, readingMinutes: 13, speakingMinutes: 20, model: "test-model"));
        history.Details[outputId] = new GeneratedOutputDetail(
            outputId, Guid.NewGuid(), "In-depth Summary", OutputType.Markdown,
            TargetMinutes: 20, WordCount: 2600, EstimatedReadingMinutes: 13, EstimatedSpeakingMinutes: 20,
            CreatedUtc, Model: "test-model", PromptVersion: "3",
            Content: "saved content", FocusInstructions: "focus on the graph stages");
        var vm = CreateViewModel(history);
        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");
        await WaitUntilAsync(() => vm.OutputHistory.Count == 1);

        vm.SelectedOutput = vm.OutputHistory[0];
        await vm.OpenOutputCommand.ExecuteAsync(null);

        Assert.Equal("saved content", vm.OutputText);
        Assert.True(vm.HasOutput);
        Assert.True(vm.HasOutputMetadata);
        Assert.Equal("In-depth Summary", vm.OutputTitleText);
        Assert.Equal("20.0 min", vm.OutputTargetDurationText);
        Assert.Equal("20.0 min", vm.OutputActualDurationText); // stored speaking-based estimate
        Assert.Equal("2600", vm.OutputWordCountText);
        Assert.Equal(CreatedText, vm.OutputGeneratedText);
        Assert.Equal("test-model", vm.OutputModelText);
        Assert.True(vm.HasOutputFocus);
        Assert.Equal("focus on the graph stages", vm.OutputFocusText);
    }

    [Fact]
    public async Task OpenOutput_LegacyDetail_RendersDashesAndHidesFocusRow()
    {
        var history = new FakeOutputHistoryService();
        var outputId = Guid.NewGuid();
        history.BookOutputs.Add(LegacySummary(outputId));
        // A legacy row: no title, target, estimates, model or focus stored.
        history.Details[outputId] = new GeneratedOutputDetail(
            outputId, Guid.NewGuid(), null, OutputType.Markdown,
            null, null, null, null, CreatedUtc, null, null,
            Content: "alpha beta gamma", FocusInstructions: null);
        var vm = CreateViewModel(history);
        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");
        await WaitUntilAsync(() => vm.OutputHistory.Count == 1);

        vm.SelectedOutput = vm.OutputHistory[0];
        await vm.OpenOutputCommand.ExecuteAsync(null);

        Assert.True(vm.HasOutputMetadata);
        Assert.Equal($"Output — {CreatedText}", vm.OutputTitleText);
        Assert.Equal("—", vm.OutputTargetDurationText);
        Assert.Equal("—", vm.OutputWordCountText);
        Assert.Equal("—", vm.OutputModelText);
        Assert.False(vm.HasOutputFocus); // the Focus row hides for outputs generated without focus
        // The actual duration falls back to the value recomputed for the statistics panel — never "—".
        Assert.NotEqual("—", vm.OutputActualDurationText);
        Assert.Equal(vm.ActualDurationText, vm.OutputActualDurationText);
    }

    [Fact]
    public async Task OpenOutput_WhenDetailIsMissing_RefreshesListWithoutThrowing()
    {
        var history = new FakeOutputHistoryService();
        var outputId = Guid.NewGuid();
        history.BookOutputs.Add(Summary(outputId, "Gone", targetMinutes: 2, wordCount: 10,
            readingMinutes: 1, speakingMinutes: 1, model: "m"));
        // No Details entry — GetAsync returns null, as for a since-deleted output.
        var vm = CreateViewModel(history);
        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");
        await WaitUntilAsync(() => vm.OutputHistory.Count == 1);

        vm.SelectedOutput = vm.OutputHistory[0];
        await vm.OpenOutputCommand.ExecuteAsync(null); // must not throw

        Assert.False(vm.HasOutput);
        Assert.False(vm.HasOutputMetadata);
        Assert.Equal(2, history.GetForBookCalls); // the list was refreshed
        Assert.Single(vm.OutputHistory);
    }

    // ---------- navigation: delete ----------

    [Fact]
    public async Task DeleteOutput_RemovesItem_ClearsDisplayedPaneAndMetadata_ShowsFeedback()
    {
        var history = new FakeOutputHistoryService();
        var outputId = Guid.NewGuid();
        history.BookOutputs.Add(Summary(outputId, "Doomed", targetMinutes: 2, wordCount: 260,
            readingMinutes: 1.3, speakingMinutes: 2.0, model: "test-model"));
        history.Details[outputId] = new GeneratedOutputDetail(
            outputId, Guid.NewGuid(), "Doomed", OutputType.Markdown,
            2, 260, 1.3, 2.0, CreatedUtc, "test-model", "3", "saved content", null);
        var vm = CreateViewModel(history);
        vm.SelectedBook = new BookItem(Guid.NewGuid(), "Test Book");
        await WaitUntilAsync(() => vm.OutputHistory.Count == 1);

        vm.SelectedOutput = vm.OutputHistory[0];
        await vm.OpenOutputCommand.ExecuteAsync(null);
        Assert.True(vm.HasOutputMetadata);

        await vm.DeleteOutputCommand.ExecuteAsync(null);

        Assert.Contains(outputId, history.Deleted);
        Assert.Empty(vm.OutputHistory);
        Assert.Null(vm.OutputText);          // the displayed content is cleared …
        Assert.False(vm.HasOutput);
        Assert.False(vm.HasDurationStats);   // … the statistics …
        Assert.False(vm.HasOutputMetadata);  // … and the metadata panel — no phantom block.
        Assert.Equal("Output deleted.", vm.OutputHistoryMessage);
    }

    // ---------- export (issue: Markdown and Plain Text Export — project-folder default + reading window) ----------

    [Fact]
    public void BuildSuggestedFileName_SanitizesTheBookTitle()
    {
        Assert.Equal("My Book", MainWindowViewModel.BuildSuggestedFileName("My Book"));
        Assert.Equal("a_b", MainWindowViewModel.BuildSuggestedFileName("a" + Path.DirectorySeparatorChar + "b"));
        Assert.Equal("output", MainWindowViewModel.BuildSuggestedFileName("   "));
        Assert.Equal("output", MainWindowViewModel.BuildSuggestedFileName(null));
    }

    [Fact]
    public void UniquePath_AppendsACounterSuffix_InsteadOfOverwriting()
    {
        var dir = Directory.CreateTempSubdirectory("cerebrastill-unique").FullName;
        try
        {
            var first = MainWindowViewModel.UniquePath(dir, "Book", ".md");
            Assert.Equal(Path.Combine(dir, "Book.md"), first);
            File.WriteAllText(first, "x");

            var second = MainWindowViewModel.UniquePath(dir, "Book", ".md");
            Assert.Equal(Path.Combine(dir, "Book (2).md"), second);
            File.WriteAllText(second, "y");

            Assert.Equal(Path.Combine(dir, "Book (3).md"), MainWindowViewModel.UniquePath(dir, "Book", ".md"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Save_WithProjectFolderSet_WritesIntoTheFolder_WithoutADialog()
    {
        var export = new RecordingExportService();
        var vm = CreateViewModel(new FakeOutputHistoryService(), export);
        var folder = Directory.CreateTempSubdirectory("cerebrastill-export").FullName;
        try
        {
            vm.SelectedProject = new ProjectItem(Guid.NewGuid(), "Test Project", folder);
            vm.BookTitle = "Test Book";
            vm.OutputText = "alpha beta";

            await vm.SaveCommand.ExecuteAsync(null);

            var written = Assert.Single(export.Written);
            Assert.Equal(Path.Combine(folder, "Test Book.md"), written.Path);
            Assert.Equal("alpha beta", written.Content);
            Assert.Equal(ExportFormat.Markdown, written.Format);
            Assert.Contains("Exported to", vm.OutputHistoryMessage);

            // A second save never overwrites: the collision counter kicks in and both files exist.
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(2, export.Written.Count);
            Assert.Equal(Path.Combine(folder, "Test Book (2).md"), export.Written[1].Path);
            Assert.True(File.Exists(Path.Combine(folder, "Test Book.md")));
            Assert.True(File.Exists(Path.Combine(folder, "Test Book (2).md")));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Save_WithoutProjectFolder_DoesNotWriteAnywhere()
    {
        // No project folder and no host window: the save dialog cannot open, and the export must
        // not write anywhere — the silent no-op is the documented behavior.
        var export = new RecordingExportService();
        var vm = CreateViewModel(new FakeOutputHistoryService(), export);
        vm.OutputText = "alpha beta";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Empty(export.Written);
    }

    // ---------- helpers ----------

    private static MainWindowViewModel CreateViewModel(FakeOutputHistoryService history, IExportService? export = null) =>
        new(
            new FakeProjectService(),
            new FakeBookService(),
            new FakeDocumentImportService(),
            new FakePipelineOrchestrator(),
            new LlmSettings(),
            new FakeLlmSettingsStore(),
            new FakePromptStore(),
            new DurationCalculationService(new LlmSettings()),
            export ?? new FakeExportService(),
            history);

    private static GeneratedOutputSummary Summary(Guid id, string? title, int? targetMinutes,
        long? wordCount, double? readingMinutes, double? speakingMinutes, string? model) =>
        new(id, Guid.NewGuid(), title, OutputType.Markdown, targetMinutes, wordCount,
            readingMinutes, speakingMinutes, model, "1", CreatedUtc);

    private static GeneratedOutputSummary LegacySummary(Guid id) =>
        new(id, Guid.NewGuid(), null, OutputType.Markdown, null, null, null, null, null, null, CreatedUtc);

    /// <summary>Waits until <c>condition</c> holds (the history loads fire-and-forget) or times out.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition(), "The expected state was not reached within the timeout.");
    }

    private sealed class FakeOutputHistoryService : IOutputHistoryService
    {
        public List<GeneratedOutputSummary> BookOutputs { get; } = [];
        public Dictionary<Guid, GeneratedOutputDetail> Details { get; } = [];
        public List<Guid> Deleted { get; } = [];
        public bool ThrowOnGetForBook { get; set; }
        public int GetForBookCalls { get; private set; }

        public Task<IReadOnlyList<GeneratedOutputSummary>> GetForBookAsync(Guid bookId, CancellationToken cancellationToken = default)
        {
            GetForBookCalls++;
            if (ThrowOnGetForBook)
                return Task.FromException<IReadOnlyList<GeneratedOutputSummary>>(new InvalidOperationException("database unavailable"));
            return Task.FromResult<IReadOnlyList<GeneratedOutputSummary>>(BookOutputs.ToList());
        }

        public Task<GeneratedOutputDetail?> GetAsync(Guid outputId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Details.TryGetValue(outputId, out var detail) ? detail : null);

        public Task DeleteAsync(Guid outputId, CancellationToken cancellationToken = default)
        {
            Deleted.Add(outputId);
            BookOutputs.RemoveAll(o => o.Id == outputId);
            Details.Remove(outputId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProjectService : IProjectService
    {
        public Task<ProjectEntity> CreateProjectAsync(string name, string? description = null, string? rootDirectory = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectEntity?> SetRootDirectoryAsync(Guid id, string rootDirectory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProjectEntity?> GetProjectByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ProjectEntity>> GetAllProjectsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProjectEntity>>(Array.Empty<ProjectEntity>());
    }

    private sealed class FakeBookService : IBookService
    {
        public Task<BookEntity> AddBookToProjectAsync(Guid projectId, string title, string sourceFile, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<BookEntity?> FindBookByHashAsync(Guid projectId, string fileHash, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BookEntity>> GetBooksByProjectAsync(Guid projectId, CancellationToken cancellationToken =default) =>
            Task.FromResult<IReadOnlyList<BookEntity>>(Array.Empty<BookEntity>());

        public Task<BookEntity?> GetBookByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<BookEntity?>(null);

        public Task<int> GetChunkCountAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class FakeDocumentImportService : IDocumentImportService
    {
        public Task<DocumentImportResult> ImportAsync(Guid projectId, string pdfPath, string? title = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakePipelineOrchestrator : IPipelineOrchestrator
    {
        public Task<GeneratedOutput> RunAsync(Guid bookId, double targetMinutes, IProgress<PipelineProgress>? progress, CancellationToken cancellationToken = default, string? focusInstructions = null) =>
            throw new NotSupportedException();
    }

    private sealed class FakeLlmSettingsStore : ILlmSettingsStore
    {
        public Task LoadAsync(LlmSettings target, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(LlmSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakePromptStore : IPromptStore
    {
        public string GetSystemPrompt(PromptKind kind) => "";
        public string GetDefaultSystemPrompt(PromptKind kind) => "";
        public string GetPromptVersion(PromptKind kind) => "0";
        public bool IsOverridden(PromptKind kind) => false;
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveOverridesAsync(IReadOnlyDictionary<PromptKind, string?> overrides, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeExportService : IExportService
    {
        public string Format(string? content, ExportFormat format, ExportMetadata metadata) => "";
        public Task ExportAsync(string filePath, string? content, ExportFormat format, ExportMetadata metadata, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    /// <summary>Records every export call and writes the file for real — the project-folder export
    /// test relies on File.Exists to exercise the collision counter.</summary>
    private sealed class RecordingExportService : IExportService
    {
        public List<(string Path, string Content, ExportFormat Format)> Written { get; } = [];

        public string Format(string? content, ExportFormat format, ExportMetadata metadata) => "";

        public Task ExportAsync(string filePath, string? content, ExportFormat format, ExportMetadata metadata, CancellationToken cancellationToken = default)
        {
            Written.Add((filePath, content ?? "", format));
            File.WriteAllText(filePath, content ?? "");
            return Task.CompletedTask;
        }
    }
}