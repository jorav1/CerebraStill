using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Project;
using CerebraStill.Services.Figures;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Figures.Abstractions;
using CerebraStill.Services.Llm;

namespace CerebraStill.Tests;

/// <summary>
/// Figure vision enrichment tests (issue: Figure Information Pipeline, phase 2). The LLM and the image
/// extractor are hand-rolled fakes (repo convention: no mocking library); the database setup follows
/// <see cref="KnowledgeExtractionTests"/>: one temp directory per test, deleted afterwards.
/// </summary>
public sealed class FigureDescriptionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public FigureDescriptionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-figure-description-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private DatabaseService CreateDatabaseService() => new(_dbPath);

    private async Task InitializeAsync() => await CreateDatabaseService().InitializeDatabaseAsync();

    /// <summary>Seeds Project → Book (with a real source file) → figure rows.</summary>
    private async Task<Guid> SeedBookAsync(params (int Page, int Index, string? Caption, int Width, int Height)[] figures)
    {
        var sourceFile = Path.Combine(_tempDir, "book.pdf");
        await File.WriteAllTextAsync(sourceFile, "not-a-real-pdf"); // existence is all the service checks; pixels come from the fake parser.

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = sourceFile, FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        foreach (var (page, index, caption, width, height) in figures)
            context.BookFigures.Add(new BookFigureEntity { BookId = book.Id, PageNumber = page, FigureIndex = index, CaptionText = caption, WidthInSamples = width, HeightInSamples = height });
        await context.SaveChangesAsync();
        return book.Id;
    }

    private async Task<List<BookFigureEntity>> LoadFiguresAsync(Guid bookId)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        return await context.BookFigures.AsNoTracking().OrderBy(f => f.PageNumber).ThenBy(f => f.FigureIndex).ToListAsync();
    }

    private FigureDescriptionService CreateService(FakeLLMService llm, FakeParser parser, bool enableVision = true) =>
        new(CreateDatabaseService(), llm, parser, new PromptStore(Path.Combine(_tempDir, "prompts.json")),
            new LlmSettings { Endpoint = "http://localhost:1234/v1", Model = "test-model", EnableFigureVision = enableVision });

    private static FigureDescription Description(string text) => new(text, null, 0.9);

    // ---------- the happy path ----------

    [Fact]
    public async Task DescribeBook_CommitsEachFigureDescription()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100), (2, 0, null, 100, 100));
        var llm = new FakeLLMService().Queue(Description("A pipeline diagram.")).Queue(Description("A habit loop chart."));
        var parser = new FakeParser();

        var summary = await CreateService(llm, parser).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(2, 0), summary);
        var figures = await LoadFiguresAsync(bookId);
        Assert.Equal("A pipeline diagram.", figures[0].Description);
        Assert.Equal("A habit loop chart.", figures[1].Description);
        Assert.Equal("test-model", figures[0].DescriptionModel); // provenance: which model and prompt version produced it
        Assert.Equal(FigureDescriptionPrompt.PromptVersion, figures[0].DescriptionPromptVersion);
        Assert.NotNull(figures[0].DescribedUtc);

        Assert.All(llm.Prompts, p => Assert.NotNull(p.Images)); // every call carried the figure's image
        Assert.Equal("image/png", llm.Prompts[0].Images![0].MimeType);
        Assert.Equal([(1, 0), (2, 0)], parser.Calls); // figures were read in page order, with their own indices
    }

    // ---------- eligibility ----------

    [Fact]
    public async Task DescribeBook_SkipsCaptionedAndTinyFigures()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync(
            (1, 0, "Figure 1: The distillation pipeline overview.", 100, 100), // a real caption: the text already carries the figure
            (1, 1, null, 32, 32), // decoration-sized: icons and rules are not content
            (2, 0, null, 100, 100)); // eligible
        var llm = new FakeLLMService().Queue(Description("A chart."));
        var parser = new FakeParser();

        var summary = await CreateService(llm, parser).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(1, 2), summary);
        Assert.Single(parser.Calls); // only the eligible figure's pixels were read
        var figures = await LoadFiguresAsync(bookId);
        Assert.Null(figures[0].Description);
        Assert.Null(figures[1].Description);
        Assert.Equal("A chart.", figures[2].Description);
    }

    [Fact]
    public async Task DescribeBook_ShortCaption_StillDescribes()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, "Figure 1.", 100, 100)); // two words: no information for extraction
        var llm = new FakeLLMService().Queue(Description("A photo."));

        var summary = await CreateService(llm, new FakeParser()).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(1, 0), summary);
    }

    // ---------- failure handling: one figure never aborts the pass ----------

    [Fact]
    public async Task DescribeBook_RetryRecoversFromABadFirstResponse()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        var llm = new FakeLLMService()
            .FailWith(new LlmInvalidResponseException("not json"))
            .Queue(Description("A chart."));

        var summary = await CreateService(llm, new FakeParser()).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(1, 0), summary);
        Assert.Equal(2, llm.Prompts.Count); // one failed attempt + one corrective retry
        var figures = await LoadFiguresAsync(bookId);
        Assert.Equal("A chart.", figures[0].Description);
    }

    [Fact]
    public async Task DescribeBook_FailureAfterRetries_SkipsFigureAndContinues()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100), (2, 0, null, 100, 100));
        var logLines = new List<string>();
        var llm = new FakeLLMService().FailAlways(new LlmInvalidResponseException("always bad"));
        var parser = new FakeParser();

        var summary = await CreateService(llm, parser).DescribeBookAsync(bookId, default, new RecordingLog(logLines));

        Assert.Equal(new FigureDescriptionSummary(0, 2), summary);
        Assert.Equal(2, parser.Calls.Count); // the second figure was still attempted after the first failed
        var figures = await LoadFiguresAsync(bookId);
        Assert.Null(figures[0].Description);
        Assert.Null(figures[1].Description);
        Assert.Contains(logLines, l => l.Contains("Figure description failed"));
    }

    [Fact]
    public async Task DescribeBook_InvalidConfidence_RetriesThenSkips()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        var llm = new FakeLLMService().RepeatAll(new FigureDescription("A chart.", null, 5.0)); // confidence outside 0..1

        var summary = await CreateService(llm, new FakeParser()).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(0, 1), summary);
        Assert.Equal(StructuredLlmRetry.MaxAttempts, llm.Prompts.Count); // every attempt was made before giving up
        var figures = await LoadFiguresAsync(bookId);
        Assert.Null(figures[0].Description);
    }

    [Fact]
    public async Task DescribeBook_UnreadableImage_SkipsTheFigure()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        var parser = new FakeParser { Responder = (_, _, _) => null }; // image mask or exotic filter

        var summary = await CreateService(new FakeLLMService(), parser).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(0, 1), summary);
    }

    // ---------- toggle, resume, missing source ----------

    [Fact]
    public async Task DescribeBook_ToggleOff_DoesNothing()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        var llm = new FakeLLMService();
        var parser = new FakeParser();

        var summary = await CreateService(llm, parser, enableVision: false).DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(0, 0), summary);
        Assert.Empty(llm.Prompts);
        Assert.Empty(parser.Calls);
    }

    [Fact]
    public async Task DescribeBook_MissingSourceFile_SkipsWithoutFailing()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        File.Delete(Path.Combine(_tempDir, "book.pdf")); // the pixels live only in the source PDF
        var llm = new FakeLLMService();
        var logLines = new List<string>();

        var summary = await CreateService(llm, new FakeParser()).DescribeBookAsync(bookId, default, new RecordingLog(logLines));

        Assert.Equal(new FigureDescriptionSummary(0, 0), summary);
        Assert.Contains(logLines, l => l.Contains("source file no longer exists"));
        Assert.Empty(llm.Prompts);
    }

    [Fact]
    public async Task DescribeBook_RunTwice_SkipsAlreadyDescribedFigures()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync((1, 0, null, 100, 100));
        var llm = new FakeLLMService().Queue(Description("A chart."));
        var service = CreateService(llm, new FakeParser());

        var first = await service.DescribeBookAsync(bookId);
        var second = await service.DescribeBookAsync(bookId);

        Assert.Equal(new FigureDescriptionSummary(1, 0), first);
        Assert.Equal(new FigureDescriptionSummary(0, 0), second);
        Assert.Single(llm.Prompts); // the described figure is not described twice
    }

    // ---------- fakes ----------

    /// <summary>Hand-rolled ILLMService fake (repo convention: no mocking library). Outcomes are consumed
    /// strictly in order; <see cref="FailAlways"/> and <see cref="RepeatAll"/> override the queue.</summary>
    private sealed class FakeLLMService : ILLMService
    {
        private readonly Queue<object> _outcomes = new();
        private Exception? _alwaysThrow;
        private FigureDescription? _repeat;

        /// <summary>Every prompt the service received, in order.</summary>
        public List<Prompt> Prompts { get; } = new();

        public FakeLLMService Queue(FigureDescription description) { _outcomes.Enqueue(description); return this; }
        public FakeLLMService FailWith(Exception exception) { _outcomes.Enqueue(exception); return this; }
        public FakeLLMService FailAlways(Exception exception) { _alwaysThrow = exception; return this; }
        public FakeLLMService RepeatAll(FigureDescription description) { _repeat = description; return this; }

        public Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            if (_alwaysThrow is not null) throw _alwaysThrow;
            if (_repeat is not null) return Task.FromResult((T)(object)_repeat);
            if (_outcomes.Count == 0) throw new InvalidOperationException("FakeLLMService queue exhausted.");
            var outcome = _outcomes.Dequeue();
            if (outcome is Exception exception) throw exception;
            return Task.FromResult((T)outcome);
        }

        public Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Hand-rolled IDocumentParser fake: records calls and answers with configurable image bytes.</summary>
    private sealed class FakeParser : IDocumentParser
    {
        public Func<string, int, int, FigureImage?> Responder { get; set; } =
            (_, _, _) => new FigureImage("image/png", [1, 2, 3]);

        public List<(int Page, int Index)> Calls { get; } = new();

        public Document Parse(string pdfPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public FigureImage? ExtractFigureImage(string pdfPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default)
        {
            Calls.Add((pageNumber, figureIndex));
            return Responder(pdfPath, pageNumber, figureIndex);
        }
    }

    /// <summary>Collects log lines for assertions.</summary>
    private sealed class RecordingLog : IPipelineRunLogger
    {
        private readonly List<string> _lines;

        public RecordingLog(List<string> lines) => _lines = lines;

        public string FilePath => "test.log";

        public void Log(string message) => _lines.Add(message);
    }
}