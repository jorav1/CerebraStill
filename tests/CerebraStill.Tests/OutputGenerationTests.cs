using System.Security.Cryptography;
using System.Text;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using CerebraStill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CerebraStill.Services.Output;
using CerebraStill.Services.Project;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Distillation.Abstractions;
using CerebraStill.Services.Distillation;

namespace CerebraStill.Tests;

/// <summary>
/// Output generation tests (issue: Narrative Planning &amp; Output Generation).
/// The LLM is mocked with a hand-rolled fake (repo convention: no mocking library) serving queued
/// completion results; database setup follows PersistenceTests: one temp directory per test, deleted afterwards.
/// </summary>
public sealed class OutputGenerationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public OutputGenerationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-output-tests-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>Seeds Project → Book rows directly (the PipelineRuns FK requires a real book row).</summary>
    private async Task<Guid> SeedBookAsync()
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = "book.pdf", FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        await context.SaveChangesAsync();
        return book.Id;
    }

    private OutputGenerationService CreateService(ILLMService llm) =>
        new(llm, CreateDatabaseService(), new DistillationSettings(), new PromptStore(Path.Combine(_tempDir, "prompts.json")),
            new DurationCalculationService(new LlmSettings()));

    /// <summary>A minimal valid narrative result: two steps, two narrative nodes, one Precedes edge.</summary>
    private static NarrativeGraphResult SampleNarrative()
    {
        var steps = new List<NarrativeStep>
        {
            new() { Order = 1, ConceptIds = ["concept-1"], Purpose = "Open with the central idea.", KeyPoints = ["Habits compound."] },
            new() { Order = 2, ConceptIds = ["concept-2"], Purpose = "Show how habits shape identity.", KeyPoints = ["Every action is a vote."] },
        };
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                new GraphNode { Id = "narrative-1", Type = GraphNodeType.NarrativeStep, Properties = new() { ["purpose"] = "Open with the central idea." }, SourceReferences = ["concept-1"] },
                new GraphNode { Id = "narrative-2", Type = GraphNodeType.NarrativeStep, Properties = new() { ["purpose"] = "Show how habits shape identity." }, SourceReferences = ["concept-2"] },
            ],
            Edges = [new GraphEdge { Id = "edge-1", Source = "narrative-1", Target = "narrative-2", Type = RelationshipType.Precedes, Weight = 1.0, SourceReferences = ["concept-1"] }],
            Metadata = new() { ["stepCount"] = "2" },
        };
        return new NarrativeGraphResult(steps, graph, TimeSpan.FromMinutes(2));
    }

    /// <summary>n words of filler text.</summary>
    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    private static LlmCompletionResult Completion(string content) => new()
    {
        Content = content,
        Model = "fake-model",
        Duration = TimeSpan.FromMilliseconds(1),
    };

    private async Task<List<GeneratedOutputEntity>> LoadOutputsAsync()
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        return await context.GeneratedOutputs.AsNoTracking().OrderBy(o => o.CreatedUtc).ThenBy(o => o.Id).ToListAsync();
    }

    // ---------- generation + persistence ----------

    [Fact]
    public async Task MarkdownGeneration_PersistsOutputWithWordCountAndHash()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var content = Words(240); // exactly the 2-minute budget at the default 120 wpm.
        var llm = new FakeLLMService().Queue(Completion(content));

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        Assert.Equal(240, output.WordCount);
        Assert.Equal(2, output.TargetMinutes);
        Assert.Equal(OutputType.Markdown, output.OutputType);
        Assert.Equal(content, output.Content);
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        Assert.Equal(expectedHash, output.ArtifactHash);

        // The prompt must carry the versioned template and the word budget.
        Assert.Equal(OutputGenerationPrompt.PromptVersion, llm.Prompts[0].PromptVersion);
        Assert.Contains("240", llm.Prompts[0].UserPrompt);

        // Reloaded through a fresh context: append-only row with a resolving FK to its run.
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(content, row.Content);
        Assert.Equal(240L, row.WordCount);
        Assert.Equal(2, row.TargetMinutes);
        Assert.Equal(OutputType.Markdown, row.OutputType);
        Assert.Equal(expectedHash, row.ArtifactHash);
        Assert.Equal(output.OutputId, row.Id);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var run = await context.PipelineRuns.AsNoTracking().SingleAsync();
        Assert.Equal(bookId, run.BookId);
        Assert.Equal(PipelineStatus.Completed, run.Status);
        Assert.Equal(PipelineStage.OutputGeneration, run.LastCompletedStage);
        Assert.Equal(run.Id, row.PipelineRunId);

        // The narrative graph is persisted alongside the output for inspectability.
        var graphDoc = await context.GraphDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(GraphType.Narrative, graphDoc.GraphType);
        Assert.Equal(2L, graphDoc.NodeCount);
        Assert.Equal(1L, graphDoc.EdgeCount);
    }

    [Fact]
    public async Task GenerateTwice_AppendOnly_TwoRowsSurviveFreshContext()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var firstContent = Words(240);
        var secondContent = Words(240) + " extra sentence appended later.";
        var llm = new FakeLLMService().Queue(Completion(firstContent)).Queue(Completion(secondContent));
        var service = CreateService(llm);

        var first = await service.GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);
        var second = await service.GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.PlainText);

        Assert.NotEqual(first.OutputId, second.OutputId);

        // Both historical outputs remain accessible — nothing overwritten, nothing deleted.
        var rows = await LoadOutputsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Id == first.OutputId && r.Content == firstContent && r.OutputType == OutputType.Markdown);
        Assert.Contains(rows, r => r.Id == second.OutputId && r.Content == secondContent && r.OutputType == OutputType.PlainText);
    }

    [Fact]
    public async Task GeneratedRow_CarriesTitle_DurationEstimates_Model_And_PromptVersion()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var content = Words(240); // exactly the 2-minute budget at the default 120 wpm.
        var llm = new FakeLLMService().Queue(Completion(content));

        await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        // Per-output metadata (issue: Multiple Saved Output Versions) travels with the row.
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal("2-minute Markdown", row.Title);
        // LlmSettings defaults: 200 reading wpm, 130 speaking wpm.
        Assert.Equal(240 / 200.0, row.EstimatedReadingMinutes);
        Assert.Equal(240 / 130.0, row.EstimatedSpeakingMinutes);
        Assert.Equal("fake-model", row.Model); // from the queued completion
        Assert.Equal(OutputGenerationPrompt.PromptVersion, row.PromptVersion);
    }

    // ---------- word-count estimation + target duration handling ----------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task TargetDurations_OneTwoFiveMinutes_YieldExpectedWordBudget(int minutes)
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var targetWords = minutes * 120; // DistillationSettings default WordsPerMinute.
        var llm = new FakeLLMService().Queue(Completion(Words(targetWords)));

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(minutes), OutputType.PlainText);

        Assert.Equal(targetWords, output.WordCount);
        Assert.Equal(minutes, output.TargetMinutes);
        Assert.Contains(targetWords.ToString(System.Globalization.CultureInfo.InvariantCulture), llm.Prompts[0].UserPrompt);
    }

    [Fact]
    public async Task WordBudget_GrowsMonotonicallyWithTargetDuration()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService()
            .Queue(Completion(Words(120)))
            .Queue(Completion(Words(240)))
            .Queue(Completion(Words(600)));
        var service = CreateService(llm);

        var oneMinute = await service.GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(1), OutputType.PlainText);
        var twoMinutes = await service.GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.PlainText);
        var fiveMinutes = await service.GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(5), OutputType.PlainText);

        Assert.True(oneMinute.WordCount < twoMinutes.WordCount);
        Assert.True(twoMinutes.WordCount < fiveMinutes.WordCount);
    }

    [Fact]
    public async Task OutsideTolerance_IsRejected()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        // 10 words against a 120-word target: far below the 50% lower bound.
        // 10 words against a 120-word target: far below the 50% lower bound.
        var tooShort = new FakeLLMService().Queue(Completion(Words(10)));
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(tooShort).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(1), OutputType.PlainText));
        Assert.Equal(StructuredLlmRetry.MaxAttempts, tooShort.CallCount); // corrective retries, then the last rejection

        // 200 words against a 120-word target: above the 150% upper bound.
        var tooLong = new FakeLLMService().Queue(Completion(Words(200)));
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(tooLong).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(1), OutputType.PlainText));
        Assert.Equal(StructuredLlmRetry.MaxAttempts, tooLong.CallCount);
    }

    [Fact]
    public async Task OverlongFirstAttempt_IsCorrectedAndRetried()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        // First response is far over budget; the corrective retry lands inside the tolerance.
        var llm = new FakeLLMService()
            .Queue(Completion(Words(400)))
            .Queue(Completion(Words(120)));

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(1), OutputType.PlainText);

        Assert.Equal(2, llm.CallCount);
        Assert.Contains("rejected", llm.Prompts[1].UserPrompt);    // the correction extends, never replaces
        Assert.Contains("400 words", llm.Prompts[1].UserPrompt);   // the measured count names the problem
        Assert.Contains("within the requested word count", llm.Prompts[1].UserPrompt);
        Assert.Equal(120, output.WordCount);
    }

    // ---------- narrative coherence (issue: Improve Narrative Coherence) ----------

    [Fact]
    public async Task SystemPrompt_ServesTheCoherenceRules_AndVersion2()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        Assert.Equal("output-generation-2.0", OutputGenerationPrompt.PromptVersion);
        Assert.Equal(OutputGenerationPrompt.SystemPrompt, llm.Prompts[0].SystemPrompt);
        // The issue's prose rules are part of the served system prompt.
        Assert.Contains("natural transitions", llm.Prompts[0].SystemPrompt);
        Assert.Contains("same term for the same concept", llm.Prompts[0].SystemPrompt);
        Assert.Contains("Explain technical terms in plain language", llm.Prompts[0].SystemPrompt);
        Assert.Contains("non-native English speakers", llm.Prompts[0].SystemPrompt);
    }

    /// <summary>
    /// Regression fixture (issue: Improve Narrative Coherence): the benchmark documents of Ticket 2.1 are
    /// not present yet (benchmark/data is empty in this repository), so this hand-built graph/plan stands
    /// in as the representative regression example — a distilled graph with a DependsOn edge is planned
    /// and generated end-to-end with the hand-rolled fakes: the foundational concept must be planned
    /// first, and the output must stay within the word tolerance with the Source References appendix.
    /// </summary>
    [Fact]
    public async Task CoherenceRegression_HandBuiltGraphAndPlan_GenerateWithinTolerance()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();

        var graph = new DistillationGraph
        {
            SelectedNodes =
            [
                new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, Properties = new() { ["name"] = "Habit" }, SourceReferences = ["chunk-1"] },
                new GraphNode { Id = "concept-2", Type = GraphNodeType.Concept, Properties = new() { ["name"] = "Identity" }, SourceReferences = ["chunk-1"] },
            ],
            SelectedEdges =
            [
                new GraphEdge { Id = "edge-1", Source = "concept-2", Target = "concept-1", Type = RelationshipType.DependsOn, Weight = 1.0, SourceReferences = ["chunk-1"] },
            ],
            TargetDuration = TimeSpan.FromMinutes(2),
        };
        var plan = new NarrativePlan
        {
            Steps =
            [
                new NarrativeStep { Order = 1, ConceptIds = ["concept-1"], Purpose = "Introduce the foundational concept.", KeyPoints = ["Habits are repeated behaviors."] },
                new NarrativeStep { Order = 2, ConceptIds = ["concept-2"], Purpose = "Show the dependent concept.", KeyPoints = ["Identity is the compound of habits."] },
            ],
        };

        // One fake serves both stages: the plan for the structured planning call, the completion for generation.
        var llm = new FakeLLMService().QueueNarrative(plan).Queue(Completion(Words(240)));
        var narrative = await new NarrativePlanningService(
            llm, new GraphBuilder(), new PromptStore(Path.Combine(_tempDir, "prompts.json")), new DistillationSettings())
            .PlanAsync(graph, TimeSpan.FromMinutes(2));

        // Planning kept the prerequisite order and retained the chunk provenance.
        Assert.Equal(new[] { "concept-1" }, narrative.Steps[0].ConceptIds);
        Assert.Equal(new[] { "concept-2" }, narrative.Steps[1].ConceptIds);
        Assert.NotNull(narrative.Steps[0].Sources);

        var output = await CreateService(llm).GenerateAsync(narrative, bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        // Generation stayed within the 0.5–1.5 word tolerance of the 240-word budget and kept the
        // script + appendix structure (the chunk row is not seeded, so pages are unavailable — never fabricated).
        Assert.InRange(output.WordCount, 120, 360);
        Assert.StartsWith(Words(240), output.Content);
        Assert.Contains("## Source References", output.Content);
        Assert.Contains("Pages unavailable", output.Content);
        Assert.Equal(OutputGenerationPrompt.PromptVersion, llm.Prompts[1].PromptVersion);
    }

    // ---------- output formats ----------

    [Theory]
    [InlineData(OutputType.Html)]
    [InlineData(OutputType.StudyGuide)]
    public async Task UnsupportedFormats_AreRejected(OutputType outputType)
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await Assert.ThrowsAsync<NotSupportedException>(
            () => CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), outputType));
        Assert.Equal(0, llm.CallCount); // rejected before any LLM call.
        Assert.Empty(await LoadOutputsAsync());
    }

    // ---------- invalid LLM output ----------

    [Fact]
    public async Task EmptyContent_IsRejected()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion("   "));

        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.PlainText));
        Assert.Empty(await LoadOutputsAsync());
    }

    [Fact]
    public async Task LlmException_PropagatesUnchanged()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().FailWith(new LlmInvalidResponseException("server error"));

        var ex = await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.PlainText));
        Assert.Equal("server error", ex.Message);
        Assert.Empty(await LoadOutputsAsync());
    }

    // ---------- argument validation ----------

    [Fact]
    public async Task NonPositiveDuration_IsRejected()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.Zero, OutputType.PlainText));
    }

    [Fact]
    public async Task MissingBook_IsRejected()
    {
        await InitializeAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => CreateService(llm).GenerateAsync(SampleNarrative(), Guid.NewGuid(), TimeSpan.FromMinutes(2), OutputType.PlainText));
        Assert.Empty(await LoadOutputsAsync());
    }

    // ---------- focus instructions (issue: Custom Focus Instructions) ----------

    [Fact]
    public async Task FocusInstructions_ReachTheUserPrompt_AndArePersistedWithTheOutput()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var focus = "Focus on practical lessons and actionable advice.";
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, focus);

        Assert.Contains("<focus-instructions>", llm.Prompts[0].UserPrompt);
        Assert.Contains(focus, llm.Prompts[0].UserPrompt);
        Assert.Contains("</focus-instructions>", llm.Prompts[0].UserPrompt);
        // The system prompt is the untouched template: focus never becomes system-level instruction.
        Assert.Equal(OutputGenerationPrompt.SystemPrompt, llm.Prompts[0].SystemPrompt);

        // The focus travels with the output so its influence stays inspectable.
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(focus, row.FocusInstructions);
    }

    [Fact]
    public async Task NoFocus_NoSectionInPrompt_AndNullColumn()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        Assert.DoesNotContain("<focus-instructions>", llm.Prompts[0].UserPrompt);
        Assert.Equal(OutputGenerationPrompt.SystemPrompt, llm.Prompts[0].SystemPrompt);
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Null(row.FocusInstructions);
    }

    [Fact]
    public async Task WhitespaceOnlyFocus_StoredAsNull()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, "   ");

        Assert.DoesNotContain("<focus-instructions>", llm.Prompts[0].UserPrompt);
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Null(row.FocusInstructions);
    }

    // ---------- DI registration ----------

    [Fact]
    public void AddCerebraStill_RegistersOutputGenerationService()
    {
        var services = new ServiceCollection().AddCerebraStill();
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IOutputGenerationService>());
        Assert.NotNull(provider.GetRequiredService<INarrativePlanningService>());
        Assert.NotNull(provider.GetRequiredService<IOutputHistoryService>()); // saved-output history (Multiple Saved Output Versions)
    }

    // ---------- source references (issue: Source References in Generated Output) ----------

    /// <summary>Seeds a chunk row with page provenance — the persisted source of page ranges.</summary>
    private async Task<Guid> SeedChunkAsync(Guid bookId, int chunkIndex, int? startPage, int? endPage)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var chunk = new ChunkEntity { BookId = bookId, ChunkIndex = chunkIndex, StartPage = startPage, EndPage = endPage, Text = $"Chunk {chunkIndex} text." };
        context.Chunks.Add(chunk);
        await context.SaveChangesAsync();
        return chunk.Id;
    }

    /// <summary>A narrative step carrying planning-retained chunk sources (pages still unresolved).</summary>
    private static NarrativeStep StepWithSources(int order, string purpose, params SourceReference[] sources) => new()
    {
        Order = order,
        ConceptIds = [$"concept-{order}"],
        Purpose = purpose,
        KeyPoints = [],
        Sources = sources.Length == 0 ? null : sources,
    };

    private static NarrativeGraphResult Narrative(params NarrativeStep[] steps) => new(
        steps,
        new KnowledgeGraph { Nodes = [], Edges = [], Metadata = new() },
        TimeSpan.FromMinutes(2));

    [Fact]
    public async Task SourceReferences_ResolvedFromChunkProvenance_AppendixIsPersistedWithTheOutput()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var multiPage = await SeedChunkAsync(bookId, 0, 82, 86);
        var singlePage = await SeedChunkAsync(bookId, 1, 12, 12);
        var noPages = await SeedChunkAsync(bookId, 2, null, null);
        var unknownChunk = Guid.NewGuid(); // cites a chunk with no row — unavailable, never fabricated
        var content = Words(240); // exactly the 2-minute budget at the default 120 wpm
        var llm = new FakeLLMService().Queue(Completion(content));

        var narrative = Narrative(
            StepWithSources(1, "Open with the central idea.",
                new SourceReference { ChunkId = multiPage.ToString() }, new SourceReference { ChunkId = singlePage.ToString() }),
            StepWithSources(2, "Show the limit.",
                new SourceReference { ChunkId = noPages.ToString() }, new SourceReference { ChunkId = unknownChunk.ToString() }),
            StepWithSources(3, "Close."));

        var output = await CreateService(llm).GenerateAsync(narrative, bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        // The appendix maps every step to its source pages; multiple references per section join in order.
        Assert.StartsWith(content, output.Content);
        Assert.Contains("## Source References", output.Content);
        Assert.Contains("- Step 1 — Open with the central idea.: Pages 82–86, Page 12", output.Content);
        Assert.Contains("- Step 2 — Show the limit.: Pages unavailable", output.Content);
        Assert.Contains("- Step 3 — Close.: Pages unavailable", output.Content);

        // Recorded metrics describe the generated script only — the source appendix is pipeline
        // metadata, never prose to be measured; the hash covers the exact stored content.
        Assert.Equal(240, output.WordCount);
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output.Content))).ToLowerInvariant();
        Assert.Equal(expectedHash, output.ArtifactHash);

        // The LLM is never given page numbers — references originate from persisted provenance only.
        Assert.DoesNotContain("Pages", llm.Prompts[0].UserPrompt);

        // Persistence: the appendix travels with the content into the GeneratedOutputs row.
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(output.Content, row.Content);
        Assert.Equal((long)output.WordCount, row.WordCount);
        Assert.Equal(expectedHash, row.ArtifactHash);
    }

    [Fact]
    public async Task DurationMetrics_MeasureTheScriptOnly_AppendixWordsAreExcluded()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var chunk = await SeedChunkAsync(bookId, 0, 82, 86);
        var content = Words(240); // exactly the 2-minute budget at the default 120 wpm.
        var llm = new FakeLLMService().Queue(Completion(content));

        var narrative = Narrative(StepWithSources(1, "Open with the central idea.", new SourceReference { ChunkId = chunk.ToString() }));
        var output = await CreateService(llm).GenerateAsync(narrative, bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        // The stored content carries the source appendix, but every recorded metric measures the script.
        Assert.StartsWith(content, output.Content);
        Assert.Contains("## Source References", output.Content);
        Assert.Equal(240, output.WordCount);

        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(240L, row.WordCount);
        Assert.Equal(240 / 200.0, row.EstimatedReadingMinutes); // LlmSettings defaults: 200 reading / 130 speaking wpm.
        Assert.Equal(240 / 130.0, row.EstimatedSpeakingMinutes);
    }

    [Fact]
    public async Task SourceReferences_PlainTextOutput_AppendixHasNoMarkdownFurniture()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var chunk = await SeedChunkAsync(bookId, 0, 82, 86);
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        var narrative = Narrative(StepWithSources(1, "Open with the central idea.", new SourceReference { ChunkId = chunk.ToString() }));
        var output = await CreateService(llm).GenerateAsync(narrative, bookId, TimeSpan.FromMinutes(2), OutputType.PlainText);

        Assert.Contains("Source References", output.Content);
        Assert.DoesNotContain("## Source References", output.Content);
        Assert.DoesNotContain("---", output.Content);
        Assert.Contains("- Step 1 — Open with the central idea.: Pages 82–86", output.Content);
    }

    // ---------- omission summary (issue: What Was Left Out) ----------

    /// <summary>Seeds a chunk row, optionally with its knowledge-extraction row (extraction failures leave no row).</summary>
    private async Task SeedChunkWithKnowledgeAsync(Guid bookId, int chunkIndex, bool withKnowledge)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var chunk = new ChunkEntity { BookId = bookId, ChunkIndex = chunkIndex, Text = $"Chunk {chunkIndex} text." };
        context.Chunks.Add(chunk);
        if (withKnowledge)
            context.ChunkKnowledge.Add(new ChunkKnowledgeEntity { ChunkId = chunk.Id });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task OmissionSummary_NarrativeUncoveredConcepts_AreCountedAndPersisted()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var content = Words(240); // exactly the 2-minute budget at the default 120 wpm
        var llm = new FakeLLMService().Queue(Completion(content));

        // concept-3 survives distillation but the narrative plan never covers it.
        var distilled = new DistillationGraph
        {
            SelectedNodes =
            [
                new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] },
                new GraphNode { Id = "concept-2", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] },
                new GraphNode { Id = "concept-3", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] },
            ],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, null, distilled);

        Assert.StartsWith(content, output.Content);
        Assert.Contains("## What Was Left Out", output.Content);
        Assert.Contains("- Narrative coverage: 1 retained concept was not covered by any narrative step.", output.Content);

        // Persistence: the section rides inside the content into the GeneratedOutputs row. The
        // recorded metrics describe the generated script only — the section is pipeline metadata.
        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(output.Content, row.Content);
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output.Content))).ToLowerInvariant();
        Assert.Equal(expectedHash, row.ArtifactHash);
        Assert.Equal(240, output.WordCount);
    }

    [Fact]
    public async Task OmissionSummary_DurationExclusions_AreGroupedByNodeType_InOrdinalTypeOrder()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] }],
            ExcludedNodes =
            [
                new ExcludedNodeInfo { Id = "ex-2", Type = GraphNodeType.Example, ImportanceScore = 0.1, EstimatedWords = 20 },
                new ExcludedNodeInfo { Id = "ex-1", Type = GraphNodeType.Example, ImportanceScore = 0.2, EstimatedWords = 30 },
                new ExcludedNodeInfo { Id = "cl-1", Type = GraphNodeType.Claim, ImportanceScore = 0.3, EstimatedWords = 10 },
            ],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, null, distilled);

        // Grouped by node type with counts and total estimated words; Claim (ordinal 6) sorts before Example (ordinal 7).
        Assert.Contains("- Claims and arguments: 1 (~10 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).", output.Content);
        Assert.Contains("- Examples: 2 (~50 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).", output.Content);
        Assert.True(output.Content.IndexOf("Claims and arguments", StringComparison.Ordinal)
            < output.Content.IndexOf("Examples:", StringComparison.Ordinal));
        // The section never claims the excluded material is unimportant.
        Assert.DoesNotContain("unimportant", output.Content);
    }

    [Fact]
    public async Task OmissionSummary_ChunksWithoutKnowledgeRows_AreCountedAsUnprocessed()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        await SeedChunkWithKnowledgeAsync(bookId, 0, withKnowledge: true);
        await SeedChunkWithKnowledgeAsync(bookId, 1, withKnowledge: true);
        await SeedChunkWithKnowledgeAsync(bookId, 2, withKnowledge: false);
        await SeedChunkWithKnowledgeAsync(bookId, 3, withKnowledge: false);
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        // An otherwise clean distillation: the selected concept is covered, nothing was excluded —
        // only the two chunks whose extraction never produced a row are left out.
        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-0"] }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, null, distilled);

        Assert.Contains("## What Was Left Out", output.Content);
        Assert.Contains("- Unprocessed source material: 2 source chunks produced no extracted knowledge and could not be represented.", output.Content);
    }

    [Fact]
    public async Task OmissionSummary_NoDistillationArtifact_OutputIsByteIdentical()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var content = Words(240);
        var llm = new FakeLLMService().Queue(Completion(content));

        // No distillation artifact → no omission information → no section, byte-identical content.
        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown);

        Assert.Equal(content, output.Content);
        Assert.DoesNotContain("What Was Left Out", output.Content);
    }

    [Fact]
    public async Task OmissionSummary_NoOmissionsAnywhere_OutputIsByteIdentical()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var content = Words(240);
        var llm = new FakeLLMService().Queue(Completion(content));

        // Everything selected is covered by the plan; nothing was excluded; the book has no unextracted chunks.
        var distilled = new DistillationGraph
        {
            SelectedNodes =
            [
                new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] },
                new GraphNode { Id = "concept-2", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] },
            ],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, null, distilled);

        Assert.Equal(content, output.Content);
        Assert.DoesNotContain("What Was Left Out", output.Content);
    }

    [Fact]
    public async Task OmissionSummary_PlainTextOutput_HasNoMarkdownFurniture()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] }],
            ExcludedNodes = [new ExcludedNodeInfo { Id = "ex-1", Type = GraphNodeType.Example, ImportanceScore = 0.1, EstimatedWords = 10 }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(SampleNarrative(), bookId, TimeSpan.FromMinutes(2), OutputType.PlainText, default, null, distilled);

        Assert.Contains("What Was Left Out", output.Content);
        Assert.DoesNotContain("## What Was Left Out", output.Content);
        Assert.DoesNotContain("---", output.Content);
        Assert.Contains("- Examples: 1 (~10 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).", output.Content);
    }

    [Fact]
    public async Task OmissionSummary_CoexistsWithSourceReferencesAppendix_BothPersistedInOrder()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var chunk = await SeedChunkAsync(bookId, 0, 82, 86); // no knowledge row → also counts as unprocessed
        var llm = new FakeLLMService().Queue(Completion(Words(240)));

        var narrative = Narrative(StepWithSources(1, "Open with the central idea.", new SourceReference { ChunkId = chunk.ToString() }));
        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, SourceReferences = ["chunk-1"] }],
            ExcludedNodes = [new ExcludedNodeInfo { Id = "ex-1", Type = GraphNodeType.Question, ImportanceScore = 0.1, EstimatedWords = 5 }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var output = await CreateService(llm).GenerateAsync(narrative, bookId, TimeSpan.FromMinutes(2), OutputType.Markdown, default, null, distilled);

        // The source appendix comes first; the omission section follows it — both ride inside the content.
        var sourceIndex = output.Content.IndexOf("## Source References", StringComparison.Ordinal);
        var omissionIndex = output.Content.IndexOf("## What Was Left Out", StringComparison.Ordinal);
        Assert.True(sourceIndex >= 0);
        Assert.True(omissionIndex > sourceIndex);
        Assert.Contains("- Open questions: 1 (~5 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).", output.Content);
        Assert.Contains("- Unprocessed source material: 1 source chunk produced no extracted knowledge and could not be represented.", output.Content);

        var row = Assert.Single(await LoadOutputsAsync());
        Assert.Equal(output.Content, row.Content);
    }

    // ---------- omission-section builder (direct unit tests of the internal deterministic builder) ----------

    [Fact]
    public void BuildOmissionSection_MissingUnprocessedCount_IsLabeledUnavailable_NotFabricated()
    {
        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept }],
            ExcludedNodes = [new ExcludedNodeInfo { Id = "ex-1", Type = GraphNodeType.Example, ImportanceScore = 0.1, EstimatedWords = 10 }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };
        var steps = new[] { new NarrativeStep { Order = 1, ConceptIds = ["concept-1"], Purpose = "Open.", KeyPoints = [] } };

        var section = OutputGenerationService.BuildOmissionSection("The script text.", distilled, steps, null, OutputType.Markdown);

        Assert.NotNull(section);
        Assert.Contains("- Unprocessed source material: unavailable.", section);
        Assert.DoesNotContain("Unprocessed source material: 0", section); // no fabricated number
    }

    [Theory]
    [InlineData(1, "- Unprocessed source material: 1 source chunk produced no extracted knowledge and could not be represented.")]
    [InlineData(3, "- Unprocessed source material: 3 source chunks produced no extracted knowledge and could not be represented.")]
    public void BuildOmissionSection_UnprocessedChunkCount_Pluralized(int count, string expectedLine)
    {
        var distilled = new DistillationGraph { TargetDuration = TimeSpan.FromMinutes(2) };

        var section = OutputGenerationService.BuildOmissionSection("The script text.", distilled, [], count, OutputType.Markdown);

        Assert.NotNull(section);
        Assert.Contains(expectedLine, section);
    }

    [Theory]
    [InlineData(1, "- Narrative coverage: 1 retained concept was not covered by any narrative step.")]
    [InlineData(2, "- Narrative coverage: 2 retained concepts were not covered by any narrative step.")]
    public void BuildOmissionSection_NarrativeUncovered_Pluralized(int count, string expectedLine)
    {
        var distilled = new DistillationGraph
        {
            SelectedNodes = Enumerable.Range(1, count).Select(i => new GraphNode { Id = $"concept-{i}", Type = GraphNodeType.Concept }).ToList(),
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var section = OutputGenerationService.BuildOmissionSection("The script text.", distilled, [], 0, OutputType.Markdown);

        Assert.NotNull(section);
        Assert.Contains(expectedLine, section);
    }

    [Fact]
    public void BuildOmissionSection_NoOmissions_ReturnsNull()
    {
        var distilled = new DistillationGraph
        {
            SelectedNodes = [new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };
        var steps = new[] { new NarrativeStep { Order = 1, ConceptIds = ["concept-1"], Purpose = "Open.", KeyPoints = [] } };

        Assert.Null(OutputGenerationService.BuildOmissionSection("The script text.", distilled, steps, 0, OutputType.Markdown));
    }

    [Fact]
    public void BuildOmissionSection_ProtectedTypeInExclusions_IsLabeledWithoutCrash()
    {
        // Concept and Definition are protected and can never actually be removed — the builder
        // still labels them honestly instead of crashing on the anomaly.
        var distilled = new DistillationGraph
        {
            ExcludedNodes = [new ExcludedNodeInfo { Id = "def-1", Type = GraphNodeType.Definition, ImportanceScore = 0.5, EstimatedWords = 5 }],
            TargetDuration = TimeSpan.FromMinutes(2),
        };

        var section = OutputGenerationService.BuildOmissionSection("The script text.", distilled, [], 0, OutputType.Markdown);

        Assert.Contains("- Definitions: 1 (~5 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).", section);
    }

    // ---------- fakes ----------

    /// <summary>
    /// Hand-rolled ILLMService fake (repo convention: no mocking library). Serves queued completion results,
    /// repeats the last outcome when the queue runs out, and can throw a configured exception on a call.
    /// </summary>
    private sealed class FakeLLMService : ILLMService
    {
        private readonly List<object> _outcomes = new();

        /// <summary>Every prompt the service received, in order.</summary>
        public List<Prompt> Prompts { get; } = new();

        public int CallCount => Prompts.Count;

        public FakeLLMService Queue(LlmCompletionResult result) { _outcomes.Add(result); return this; }

        public FakeLLMService QueueNarrative(NarrativePlan plan) { _outcomes.Add(plan); return this; }

        public FakeLLMService FailWith(Exception exception) { _outcomes.Add(exception); return this; }

        public Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            var outcome = _outcomes[Math.Min(Prompts.Count - 1, _outcomes.Count - 1)];
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((LlmCompletionResult)outcome);
        }

        public Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            var outcome = _outcomes[Math.Min(Prompts.Count - 1, _outcomes.Count - 1)];
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((T)outcome);
        }

        public IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}