using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Project;
using CerebraStill.Services.Output;

namespace CerebraStill.Tests;

/// <summary>
/// Saved-output history tests (issue: Multiple Saved Output Versions). Rows are seeded directly
/// (the history service only reads and deletes) following the PersistenceTests conventions: one
/// temp directory per test, deleted afterwards; "restart" is a brand-new DatabaseService over the
/// same file. The LLM is not involved — generation itself is covered by OutputGenerationTests.
/// </summary>
public sealed class OutputHistoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public OutputHistoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-history-tests-" + Guid.NewGuid().ToString("N"));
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

    private OutputHistoryService CreateHistoryService() => new(CreateDatabaseService());

    /// <summary>Seeds Project → Book rows directly (the PipelineRuns FK requires a real book row).</summary>
    private async Task<Guid> SeedBookAsync(string title = "Test Book")
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = title, SourceFile = "book.pdf", FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        await context.SaveChangesAsync();
        return book.Id;
    }

    /// <summary>
    /// Seeds one pipeline run with one generated output and returns the output id.
    /// <paramref name="legacy"/> leaves every new metadata column null — the pre-migration row shape.
    /// </summary>
    private async Task<Guid> SeedOutputAsync(Guid bookId, DateTime createdUtc, string? title, bool legacy = false, string content = "saved content", string? focusInstructions = null)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var run = new PipelineRunEntity
        {
            BookId = bookId,
            Status = PipelineStatus.Completed,
            LastCompletedStage = PipelineStage.OutputGeneration,
        };
        context.PipelineRuns.Add(run);

        var output = new GeneratedOutputEntity
        {
            PipelineRunId = run.Id,
            OutputType = OutputType.Markdown,
            TargetMinutes = legacy ? null : 2,
            WordCount = legacy ? null : 240,
            ArtifactHash = "hash-of-content",
            Content = content,
            CreatedUtc = createdUtc,
            Title = legacy ? null : title,
            EstimatedReadingMinutes = legacy ? null : 1.2,
            EstimatedSpeakingMinutes = legacy ? null : 1.8,
            Model = legacy ? null : "fake-model",
            PromptVersion = legacy ? null : OutputGenerationPrompt.PromptVersion,
            FocusInstructions = legacy ? null : focusInstructions,
        };
        context.GeneratedOutputs.Add(output);
        await context.SaveChangesAsync();
        return output.Id;
    }

    // ---------- retrieval and ordering ----------

    [Fact]
    public async Task GetForBookAsync_MultipleOutputsForOneBook_ReturnsAll_NewestFirst()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var otherBookId = await SeedBookAsync("Other Book");

        var oldest = await SeedOutputAsync(bookId, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "2-minute Markdown", content: "oldest");
        var middle = await SeedOutputAsync(bookId, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), "5-minute Markdown", content: "middle");
        var newest = await SeedOutputAsync(bookId, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), "10-minute Markdown", content: "newest");
        var otherBook = await SeedOutputAsync(otherBookId, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), "other book output");

        var summaries = await CreateHistoryService().GetForBookAsync(bookId);

        // Every output of the book is returned, newest CreatedUtc first; other books are excluded.
        Assert.Equal(3, summaries.Count);
        Assert.Equal([newest, middle, oldest], summaries.Select(s => s.Id));
        Assert.DoesNotContain(summaries, s => s.Id == otherBook);

        // The summary carries the per-output metadata but never the content.
        var first = summaries[0];
        Assert.Equal(newest, first.Id);
        Assert.Equal("10-minute Markdown", first.Title);
        Assert.Equal(2, first.TargetMinutes); // the seed helper stores a fixed 2-minute target — the title is display-only.
        Assert.Equal("fake-model", first.Model);
        Assert.Equal(OutputGenerationPrompt.PromptVersion, first.PromptVersion);
    }

    // ---------- open ----------

    [Fact]
    public async Task GetAsync_ReturnsTheContentAndMetadata_ForOpeningAnOutput()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var outputId = await SeedOutputAsync(bookId, DateTime.UtcNow, "2-minute Markdown", content: "the full script text");

        var detail = await CreateHistoryService().GetAsync(outputId);

        Assert.NotNull(detail);
        Assert.Equal(outputId, detail!.Id);
        Assert.Equal("the full script text", detail.Content);
        Assert.Equal("2-minute Markdown", detail.Title);
        Assert.Equal("fake-model", detail.Model);
        Assert.Equal(OutputGenerationPrompt.PromptVersion, detail.PromptVersion);

        // Unknown ids yield null, never an exception.
        Assert.Null(await CreateHistoryService().GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetAsync_ReturnsTheStoredFocusInstructions_LegacyRowsReturnNull()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var focus = "Avoid historical anecdotes unless essential.";
        var withFocus = await SeedOutputAsync(bookId, DateTime.UtcNow, "2-minute Markdown", focusInstructions: focus);
        var legacy = await SeedOutputAsync(bookId, DateTime.UtcNow.AddMinutes(1), "2-minute Markdown", legacy: true);

        // The focus instructions of a focused run are readable with the output (issue: Custom Focus
        // Instructions) — users can see how the output was produced.
        var detail = await CreateHistoryService().GetAsync(withFocus);
        Assert.NotNull(detail);
        Assert.Equal(focus, detail!.FocusInstructions);

        // Legacy rows (pre-migration shape) and unfocused runs read as null.
        var legacyDetail = await CreateHistoryService().GetAsync(legacy);
        Assert.NotNull(legacyDetail);
        Assert.Null(legacyDetail!.FocusInstructions);

        // The summary projection deliberately stays lean — no focus column there.
        var summaries = await CreateHistoryService().GetForBookAsync(bookId);
        Assert.Equal(2, summaries.Count);
    }

    // ---------- deletion ----------

    [Fact]
    public async Task DeleteAsync_RemovesExactlyOneRow_BookRunsAndOtherOutputsSurvive()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var firstId = await SeedOutputAsync(bookId, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "2-minute Markdown");
        var secondId = await SeedOutputAsync(bookId, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), "5-minute Markdown");

        // A graph document pinned to the first output's run — pipeline artifacts that must survive.
        Guid firstRunId;
        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
        {
            var row = await context.GeneratedOutputs.AsNoTracking().SingleAsync(o => o.Id == firstId);
            firstRunId = row.PipelineRunId;
            context.GraphDocuments.Add(new GraphDocumentEntity
            {
                PipelineRunId = firstRunId,
                GraphType = GraphType.Narrative,
                GraphHash = "graph-hash",
            });
            await context.SaveChangesAsync();
        }

        await CreateHistoryService().DeleteAsync(firstId);

        using var verify = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        // Exactly the one output row is gone; everything else is untouched.
        Assert.Null(await verify.GeneratedOutputs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == firstId));
        Assert.NotNull(await verify.GeneratedOutputs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == secondId));
        Assert.NotNull(await verify.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId));
        Assert.Equal(2, await verify.PipelineRuns.AsNoTracking().CountAsync(r => r.BookId == bookId));
        Assert.Single(await verify.GraphDocuments.AsNoTracking().Where(g => g.PipelineRunId == firstRunId).ToListAsync());

        // Deleting again is a silent no-op (idempotent), and the remaining output still opens.
        await CreateHistoryService().DeleteAsync(firstId);
        var remaining = await CreateHistoryService().GetAsync(secondId);
        Assert.NotNull(remaining);
    }

    // ---------- persistence across restart ----------

    [Fact]
    public async Task Outputs_PersistAcrossRestart()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var outputId = await SeedOutputAsync(bookId, DateTime.UtcNow, "2-minute Markdown", content: "durable content");

        // "Restart": a brand-new DatabaseService/OutputHistoryService over the same file.
        var restarted = CreateHistoryService();
        var summaries = await restarted.GetForBookAsync(bookId);
        var detail = await restarted.GetAsync(outputId);

        Assert.Single(summaries);
        Assert.Equal(outputId, summaries[0].Id);
        Assert.Equal("durable content", detail!.Content);
    }

    // ---------- backward compatibility ----------

    [Fact]
    public async Task LegacyRow_WithAllNewColumnsNull_IsListedAndOpenable()
    {
        await InitializeAsync();
        var bookId = await SeedBookAsync();
        var legacyId = await SeedOutputAsync(bookId, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc), title: null, legacy: true, content: "legacy content");

        var summaries = await CreateHistoryService().GetForBookAsync(bookId);
        var summary = Assert.Single(summaries);
        Assert.Equal(legacyId, summary.Id);
        Assert.Null(summary.Title);
        Assert.Null(summary.TargetMinutes);
        Assert.Null(summary.WordCount);
        Assert.Null(summary.EstimatedReadingMinutes);
        Assert.Null(summary.EstimatedSpeakingMinutes);

        var detail = await CreateHistoryService().GetAsync(legacyId);
        Assert.NotNull(detail);
        Assert.Null(detail!.Title);
        Assert.Null(detail.Model);
        Assert.Null(detail.PromptVersion);
        Assert.Equal("legacy content", detail.Content);
    }
}