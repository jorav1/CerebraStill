using System.Net;
using System.Text.Json;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using CerebraStill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CerebraStill.Services.Project;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Pipeline;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Tests;

/// <summary>
/// Knowledge extraction tests (issue: Implement LLM Knowledge Extraction).
/// The LLM is mocked with a hand-rolled fake (no mocking library — repo convention), and the database
/// setup follows <see cref="PersistenceTests"/>: one temp directory per test, deleted afterwards.
/// </summary>
public sealed class KnowledgeExtractionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public KnowledgeExtractionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-knowledge-tests-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>Seeds Project → Book → Chunk rows directly (the ChunkKnowledge FK requires real chunk rows).</summary>
    private async Task<(Guid BookId, List<Guid> ChunkIds)> SeedBookWithChunksAsync(int chunkCount)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = "book.pdf", FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        var chunks = Enumerable.Range(0, chunkCount)
            .Select(i => new ChunkEntity { BookId = book.Id, ChunkIndex = i, Text = $"Chunk text number {i}." })
            .ToList();
        context.Chunks.AddRange(chunks);
        await context.SaveChangesAsync();
        return (book.Id, chunks.Select(c => c.Id).ToList());
    }

    /// <summary>Seeds Project → Book → one chunk on pages 1-2 plus one figure row (issue: Figure Information Pipeline).</summary>
    private async Task<Guid> SeedBookWithChunkAndFigureAsync(int figurePage, string? caption, string? description = null)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = "book.pdf", FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        var chunk = new ChunkEntity { BookId = book.Id, ChunkIndex = 0, StartPage = 1, EndPage = 2, Text = "Chunk text." };
        context.Chunks.Add(chunk);
        context.BookFigures.Add(new BookFigureEntity { BookId = book.Id, PageNumber = figurePage, FigureIndex = 0, CaptionText = caption, Description = description });
        await context.SaveChangesAsync();
        return book.Id;
    }

    private KnowledgeExtractionService CreateService(ILLMService llm, PromptStore? prompts = null) =>
        new(CreateDatabaseService(), llm, prompts ?? new PromptStore(Path.Combine(_tempDir, "prompts.json")));

    /// <summary>A fully populated, valid fragment: mean confidence is (0.9 + 0.8 + 0.7) / 3 = 0.8.</summary>
    private static KnowledgeFragment SampleFragment() => new()
    {
        Concepts = [new Concept { Name = "Habit", Description = "A repeated behavior.", Confidence = 0.9 }],
        Claims = [new Claim { Text = "Small habits compound over time.", Confidence = 0.8 }],
        Relationships = [new Relationship { Source = "Habit", Target = "Identity", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "Habits shape who you become." }],
    };

    private async Task<List<ChunkKnowledgeEntity>> LoadRowsAsync()
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        return await context.ChunkKnowledge.AsNoTracking().OrderBy(k => k.ChunkId).ToListAsync();
    }

    // ---------- figure blocks (issue: Figure Information Pipeline) ----------

    [Fact]
    public async Task FigureOnChunkPages_JoinsThePromptAsFigureBlock()
    {
        await InitializeAsync();
        var bookId = await SeedBookWithChunkAndFigureAsync(figurePage: 2, caption: "The pipeline overview.");
        var llm = new FakeLLMService().Queue(SampleFragment());

        await CreateService(llm).ExtractBookAsync(bookId);

        var userPrompt = llm.Prompts[0].UserPrompt;
        Assert.Contains("<figures>", userPrompt);
        Assert.Contains("Figure 1 (page 2):", userPrompt);
        Assert.Contains("\"The pipeline overview.\"", userPrompt);
    }

    [Fact]
    public async Task FigureWithoutCaption_SaysUnknown_NeverInvents()
    {
        await InitializeAsync();
        var bookId = await SeedBookWithChunkAndFigureAsync(figurePage: 1, caption: null);
        var llm = new FakeLLMService().Queue(SampleFragment());

        await CreateService(llm).ExtractBookAsync(bookId);

        Assert.Contains("no caption — an image is present, its content is unknown.", llm.Prompts[0].UserPrompt);
    }

    [Fact]
    public async Task FigureOnOtherPages_LeavesThePromptUntouched()
    {
        await InitializeAsync();
        var bookId = await SeedBookWithChunkAndFigureAsync(figurePage: 5, caption: "Far away.");
        var llm = new FakeLLMService().Queue(SampleFragment());

        await CreateService(llm).ExtractBookAsync(bookId);

        Assert.DoesNotContain("<figures>", llm.Prompts[0].UserPrompt);
    }

    [Fact]
    public async Task FigureDescription_ReplacesTheUnknownNote_InTheFigureBlock()
    {
        await InitializeAsync();
        var bookId = await SeedBookWithChunkAndFigureAsync(figurePage: 1, caption: null, description: "A bar chart of compounding.");
        var llm = new FakeLLMService().Queue(SampleFragment());

        await CreateService(llm).ExtractBookAsync(bookId);

        Assert.Contains("description: \"A bar chart of compounding.\"", llm.Prompts[0].UserPrompt);
        Assert.DoesNotContain("content is unknown", llm.Prompts[0].UserPrompt);
    }
    // ---------- valid extraction ----------

    [Fact]
    public async Task ValidExtraction_PersistsOneTypedTraceableVersionedRow()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(SampleFragment());

        var summary = await CreateService(llm).ExtractBookAsync(bookId);

        Assert.Equal(1, summary.Extracted);
        Assert.Equal(0, summary.Skipped);

        // The prompt must carry the versioned template and the chunk text.
        Assert.Equal(KnowledgeExtractionPrompt.PromptVersion, llm.Prompts[0].PromptVersion);
        Assert.NotNull(llm.Prompts[0].SystemPrompt);
        Assert.Contains("Chunk text number 0.", llm.Prompts[0].UserPrompt);

        // Reloaded through a fresh context: typed, traceable, versioned.
        var rows = await LoadRowsAsync();
        var row = Assert.Single(rows);
        Assert.Equal(chunkIds[0], row.ChunkId);
        Assert.Equal(KnowledgeExtractionService.ExtractionVersion, row.ExtractionVersion);
        Assert.Equal(0.8, row.Confidence!.Value, 3);
        Assert.Equal("Habit", row.Knowledge!.Concepts![0].Name);
        Assert.Equal("Small habits compound over time.", row.Knowledge.Claims![0].Text);
        Assert.Equal(RelationshipType.Supports, row.Knowledge.Relationships![0].Type);
        Assert.Equal("Habits shape who you become.", row.Knowledge.Relationships[0].Evidence);
    }

    [Fact]
    public async Task EmptyFragment_IsValid_AndPersistsWithNullConfidence()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment()); // all lists null — a chunk may yield nothing.

        var summary = await CreateService(llm).ExtractBookAsync(bookId);

        Assert.Equal(1, summary.Extracted);
        var row = Assert.Single(await LoadRowsAsync());
        Assert.Null(row.Confidence);
        Assert.Equal(KnowledgeExtractionService.ExtractionVersion, row.ExtractionVersion);
    }

    [Fact]
    public async Task ExtractBook_WithoutBook_Throws()
    {
        await InitializeAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => CreateService(new FakeLLMService()).ExtractBookAsync(Guid.NewGuid()));
    }

    // ---------- invalid structured output ----------

    [Fact]
    public async Task InvalidStructuredOutput_Propagates_AndWritesNoRow()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().FailWith(new LlmInvalidResponseException("not JSON for KnowledgeFragment"));

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    [Fact]
    public async Task HttpFailure_PropagatesUnchanged()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var failure = new HttpRequestException("503 Service Unavailable");
        var llm = new FakeLLMService().FailWith(failure);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Same(failure, thrown);
        Assert.Empty(await LoadRowsAsync());
    }

    // ---------- missing fields ----------

    [Fact]
    public async Task ConceptWithoutName_IsRejected()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Concepts = [new Concept { Description = "no name here", Confidence = 0.5 }],
        });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    [Fact]
    public async Task ClaimWithoutText_IsRejected()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Claims = [new Claim { Confidence = 0.5 }],
        });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    // ---------- confidence values ----------

    [Fact]
    public async Task MissingConfidence_IsRejected()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Habit", Confidence = null }],
        });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    [Fact]
    public async Task OutOfRangeConfidence_IsRejected()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);

        var tooHigh = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Claims = [new Claim { Text = "x", Confidence = 1.5 }],
        });
        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(tooHigh).ExtractBookAsync(bookId));

        var negative = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Claims = [new Claim { Text = "x", Confidence = -0.2 }],
        });
        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(negative).ExtractBookAsync(bookId));

        Assert.Empty(await LoadRowsAsync());
    }

    [Fact]
    public async Task BoundaryConfidence_IsAccepted_AndAveraged()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Zero", Confidence = 0.0 }],
            Claims = [new Claim { Text = "One", Confidence = 1.0 }],
        });

        await CreateService(llm).ExtractBookAsync(bookId);

        var row = Assert.Single(await LoadRowsAsync());
        Assert.Equal(0.5, row.Confidence!.Value, 3);
    }

    // ---------- relationship validation ----------

    [Fact]
    public async Task RelationshipWithUnknownType_IsRejected()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var llm = new FakeLLMService().Queue(new KnowledgeFragment
        {
            Relationships = [new Relationship { Source = "a", Target = "b", Type = (RelationshipType)999, Confidence = 0.5, Evidence = "e" }],
        });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("evidence")]
    public async Task RelationshipWithMissingField_IsRejected(string missing)
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);
        var relationship = new Relationship { Source = "a", Target = "b", Type = RelationshipType.Supports, Confidence = 0.5, Evidence = "e" };
        switch (missing)
        {
            case "source": relationship.Source = ""; break;
            case "target": relationship.Target = null; break;
            case "evidence": relationship.Evidence = "   "; break;
        }
        var llm = new FakeLLMService().Queue(new KnowledgeFragment { Relationships = [relationship] });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));
        Assert.Empty(await LoadRowsAsync());
    }

    // ---------- partial processing and resume ----------

    [Fact]
    public async Task FailureOnSecondChunk_LeavesFirstChunkCommitted()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(3);
        var llm = new FakeLLMService()
            .Queue(SampleFragment())
            .FailWith(new LlmInvalidResponseException("boom"));

        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(llm).ExtractBookAsync(bookId));

        // Exactly the chunks before the failure are persisted; chunk order is ChunkIndex order.
        var rows = await LoadRowsAsync();
        var row = Assert.Single(rows);
        Assert.Equal(chunkIds[0], row.ChunkId);
        // Chunk 2 was retried until attempts ran out; chunk 3 was never attempted.
        Assert.Equal(1 + StructuredLlmRetry.MaxAttempts, llm.CallCount);
    }

    [Fact]
    public async Task Resume_AfterFailure_SkipsCompletedChunk_AndProcessesTheRest()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(3);

        var failing = new FakeLLMService()
            .Queue(SampleFragment())
            .FailWith(new LlmInvalidResponseException("boom"));
        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(failing).ExtractBookAsync(bookId));

        // Re-run: chunk 0 is already done (no LLM call for it), chunks 1 and 2 are extracted.
        var resumed = new FakeLLMService()
            .Queue(SampleFragment())
            .Queue(SampleFragment());
        var summary = await CreateService(resumed).ExtractBookAsync(bookId);

        Assert.Equal(2, summary.Extracted);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(2, resumed.CallCount); // the completed chunk never reached the LLM.

        var rows = await LoadRowsAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(chunkIds.OrderBy(id => id), rows.Select(r => r.ChunkId).OrderBy(id => id));
    }

    [Fact]
    public async Task ChunkProgress_ReportsDoneCounter_ThroughoutTheRun()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(3);
        var llm = new FakeLLMService().Queue(SampleFragment()).Queue(SampleFragment()).Queue(SampleFragment());
        var reports = new List<ChunkProgress>();

        await CreateService(llm).ExtractBookAsync(bookId, new RecordingChunkProgress(reports));

        // One report before the loop, then one per extracted chunk — the counter climbs to total.
        Assert.Equal(
            new[] { new ChunkProgress(0, 3), new ChunkProgress(1, 3), new ChunkProgress(2, 3), new ChunkProgress(3, 3) },
            reports);
    }

    [Fact]
    public async Task ChunkProgress_ResumedRun_StartsAtAlreadyDoneCount()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(3);

        // Complete exactly one chunk first (the queued failure stops the run after chunk 0),
        // so the second run resumes with one already done.
        await Assert.ThrowsAsync<LlmInvalidResponseException>(() => CreateService(
            new FakeLLMService().Queue(SampleFragment()).FailWith(new LlmInvalidResponseException("boom")))
            .ExtractBookAsync(bookId));

        var reports = new List<ChunkProgress>();
        await CreateService(new FakeLLMService().Queue(SampleFragment()).Queue(SampleFragment()))
            .ExtractBookAsync(bookId, new RecordingChunkProgress(reports));

        Assert.Equal(new ChunkProgress(1, 3), reports.First()); // the resumed run starts at its done count
        Assert.Equal(new ChunkProgress(3, 3), reports.Last());
        Assert.Equal(3, reports.Count); // initial report + two extracted chunks
    }

    // ---------- prompt editing (issue: Edit LLM prompts) ----------

    [Fact]
    public async Task EditedPrompt_ReExtractsExistingChunks_UpdatingRowsInPlace()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(2);
        var prompts = new PromptStore(Path.Combine(_tempDir, "prompts.json"));

        await CreateService(new FakeLLMService().Queue(SampleFragment()).Queue(SampleFragment()), prompts).ExtractBookAsync(bookId);

        // The user edits the extraction prompt — the existing rows are now stale.
        await prompts.SaveOverridesAsync(new Dictionary<PromptKind, string?> { [PromptKind.KnowledgeExtraction] = "Extract with different rules." });

        var secondLlm = new FakeLLMService().Queue(SampleFragment()).Queue(SampleFragment());
        var summary = await CreateService(secondLlm, prompts).ExtractBookAsync(bookId);

        Assert.Equal(2, summary.Extracted); // both chunks re-extracted — nothing skipped
        Assert.Equal(0, summary.Skipped);
        Assert.Equal(2, secondLlm.CallCount);

        var rows = await LoadRowsAsync();
        Assert.Equal(2, rows.Count); // updated in place — the unique ChunkId index forbids duplicates
        Assert.All(rows, r => Assert.Equal(KnowledgeExtractionPrompt.PromptVersion + "-user-edit", r.PromptVersion));
    }

    [Fact]
    public async Task LegacyRowsWithoutPromptVersion_AreSkipped_WhileDefaultPromptInEffect()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(2);
        var prompts = new PromptStore(Path.Combine(_tempDir, "prompts.json"));
        await CreateService(new FakeLLMService().Queue(SampleFragment()).Queue(SampleFragment()), prompts).ExtractBookAsync(bookId);

        // Simulate rows written before the PromptVersion column existed.
        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
        {
            var rows = await context.ChunkKnowledge.ToListAsync();
            foreach (var row in rows)
                row.PromptVersion = null;
            await context.SaveChangesAsync();
        }

        var llm = new FakeLLMService().Queue(SampleFragment());
        var summary = await CreateService(llm, prompts).ExtractBookAsync(bookId);

        Assert.Equal(0, summary.Extracted);
        Assert.Equal(2, summary.Skipped);
        Assert.Equal(0, llm.CallCount); // no LLM calls — legacy rows count as the built-in default revision
    }

    // ---------- wire format through the real LLM service ----------

    [Fact]
    public async Task StructuredWireFormat_DeserializesFragment_IncludingLowercaseRelationshipType()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(1);

        // The model replies with JSON inside the chat-completion content field — lowercase enum casing included.
        var contentJson = JsonSerializer.Serialize(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Habit", Confidence = 0.9 }],
            Relationships = [new Relationship { Source = "Habit", Target = "Identity", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "Habits shape identity." }],
        });
        var bodyJson = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = contentJson } } },
        });

        var handler = StubHttpMessageHandler.RespondWith(bodyJson);
        var llm = new OpenAICompatibleLLMService(new StubHttpClientFactory(handler), new LlmSettings());
        await CreateService(llm).ExtractBookAsync(bookId);

        // The request must ask for JSON mode.
        Assert.Contains("json_object", handler.LastRequestBody);

        var row = Assert.Single(await LoadRowsAsync());
        Assert.Equal(chunkIds[0], row.ChunkId);
        Assert.Equal("Habit", row.Knowledge!.Concepts![0].Name);
        Assert.Equal(RelationshipType.Supports, row.Knowledge.Relationships![0].Type); // "supports" parsed case-insensitively.
    }

    [Fact]
    public async Task StructuredWireFormat_UnknownRelationshipType_NormalizesToRelatedTo_WithoutFailingTheChunk()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(1);

        // The model invents a relationship type outside the canonical thirteen (observed live: "OperatesAlong").
        var contentJson = """
            {"concepts":[{"name":"Habit","confidence":0.9}],
             "relationships":[{"source":"Habit","target":"Routine","type":"OperatesAlong","confidence":0.6,"evidence":"Habits operate along routines."}]}
            """;
        var bodyJson = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content = contentJson } } },
        });

        var handler = StubHttpMessageHandler.RespondWith(bodyJson);
        var llm = new OpenAICompatibleLLMService(new StubHttpClientFactory(handler), new LlmSettings());
        await CreateService(llm).ExtractBookAsync(bookId);

        var row = Assert.Single(await LoadRowsAsync());
        Assert.Equal(chunkIds[0], row.ChunkId);
        Assert.Equal(RelationshipType.RelatedTo, row.Knowledge!.Relationships![0].Type);
    }

    [Fact]
    public async Task ComplianceFailure_IsRetriedWithCorrection_AndTheChunkStillCommits()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithChunksAsync(1);

        // First response violates the schema (observed live: a relationship without evidence), second is valid.
        var llm = new FakeLLMService()
            .FailWith(new LlmInvalidResponseException("Extraction is missing required field 'relationships[0].evidence'."))
            .Queue(new KnowledgeFragment { Concepts = [new Concept { Name = "Habit", Confidence = 0.9 }] });

        await CreateService(llm).ExtractBookAsync(bookId);

        Assert.Equal(2, llm.CallCount);
        Assert.Contains("rejected", llm.Prompts[1].UserPrompt);
        Assert.Contains("relationships[0].evidence", llm.Prompts[1].UserPrompt);

        var row = Assert.Single(await LoadRowsAsync());
        Assert.Equal(chunkIds[0], row.ChunkId);
    }

    [Fact]
    public async Task RetryRejection_IsWrittenToTheRunLog()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithChunksAsync(1);

        var logger = new PipelineRunLogStore(Path.Combine(_tempDir, "logs")).StartRun(Guid.NewGuid());
        var llm = new FakeLLMService()
            .FailWith(new LlmInvalidResponseException(
                "Structured response is not valid JSON for KnowledgeFragment.",
                new JsonException("'x' is not valid JSON. Path: $.relationships[0].evidence")))
            .Queue(SampleFragment());

        await CreateService(llm).ExtractBookAsync(bookId, log: logger);

        // The rejection reason lands in the run log — a stalled run stays diagnosable.
        var logText = await File.ReadAllTextAsync(logger.FilePath);
        Assert.Contains("rejected", logText);
        Assert.Contains("chunk 1/1", logText); // which chunk failed is identifiable
        Assert.Contains("Path: $.relationships[0].evidence", logText); // the full inner-exception chain, not just the top message
        Assert.Single(await LoadRowsAsync()); // the chunk still commits after the corrective retry
    }

    // ---------- DI registration ----------

    [Fact]
    public void AddCerebraStill_RegistersKnowledgeExtractionService()
    {
        var services = new ServiceCollection().AddCerebraStill();
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IKnowledgeExtractionService>());
    }

    // ---------- fakes ----------

    /// <summary>Collects chunk progress reports for assertions (hand-rolled — repo convention, no mocking library).</summary>
    private sealed class RecordingChunkProgress : IProgress<ChunkProgress>
    {
        private readonly List<ChunkProgress> _reports;

        public RecordingChunkProgress(List<ChunkProgress> reports) => _reports = reports;

        public void Report(ChunkProgress value) => _reports.Add(value);
    }

    /// <summary>
    /// Hand-rolled ILLMService fake (repo convention: no mocking library). Serves queued fragment results,
    /// repeats the last outcome when the queue runs out, and can throw a configured exception on a call.
    /// </summary>
    private sealed class FakeLLMService : ILLMService
    {
        private readonly List<object> _outcomes = new();

        /// <summary>Every prompt the service received, in order.</summary>
        public List<Prompt> Prompts { get; } = new();

        public int CallCount => Prompts.Count;

        public FakeLLMService Queue(KnowledgeFragment fragment) { _outcomes.Add(fragment); return this; }

        public FakeLLMService FailWith(Exception exception) { _outcomes.Add(exception); return this; }

        public Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            var outcome = _outcomes[Math.Min(Prompts.Count - 1, _outcomes.Count - 1)];
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((T)outcome);
        }

        public Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Same zero-dependency factory used by LlmTests (private there, so duplicated here).</summary>
    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;

        public StubHttpClientFactory(HttpMessageHandler handler) => _client = new HttpClient(handler);

        public HttpClient CreateClient(string name) => _client;
    }
}