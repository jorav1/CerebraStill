using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using Xunit;
using CerebraStill.Services.Parsing;
using CerebraStill.Services.Project;

namespace CerebraStill.Tests;

/// <summary>
/// Figure-extraction tests (issue: Figure Information Pipeline): parser-level caption association over
/// generated PDF fixtures, plus import persistence. Same temp-directory pattern as <see cref="DocumentImportTests"/>.
/// </summary>
public sealed class FigureExtractionTests : IDisposable
{
    private const string CaptionLine = "Figure 1: The distillation pipeline.";

    private readonly string _tempDir;
    private readonly string _dbPath;

    public FigureExtractionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-figure-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private string PdfPath(string name) => Path.Combine(_tempDir, name);

    private async Task CreateDatabaseAsync() => await new DatabaseService(_dbPath).InitializeDatabaseAsync();

    /// <summary>Writes a generated fixture and returns its first page's figures via the real parser internals.</summary>
    private static List<FigureRef> FiguresOf(TestPdfBuilder builder)
    {
        var path = Path.Combine(Path.GetTempPath(), "cerebrastill-figure-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            builder.WriteTo(path);
            using var document = PdfDocument.Open(path);
            var page = document.GetPage(1);
            var words = page.GetWords().ToList();
            var lines = PdfPigParser.ClusterLines(words);
            return PdfPigParser.ExtractPageFigures(page, words, lines, 1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- parser: caption association ----------

    [Fact]
    public void FigureNearCaptionLine_IsDetectedWithCaptionAndGeometry()
    {
        // Lines sit at baselines 720/704/688; the image spans y 716..724 at x 100..108 — the caption line
        // (baseline 704) is 12 points below the image and overlaps its x-range.
        var figures = FiguresOf(new TestPdfBuilder()
            .AddPageWithImage(["Body text above.", CaptionLine, "Body text below."], left: 100, bottom: 716, size: 8));

        var figure = Assert.Single(figures);
        Assert.Equal(1, figure.PageNumber);
        Assert.Equal(0, figure.FigureIndex);
        Assert.Equal(CaptionLine, figure.Caption);
        Assert.Equal(100, figure.Left!.Value, precision: 3);
        Assert.Equal(716, figure.Bottom!.Value, precision: 3);
        Assert.Equal(8, figure.Width!.Value, precision: 3);
        Assert.Equal(8, figure.Height!.Value, precision: 3);
        Assert.Equal(2, figure.WidthInSamples);
        Assert.Equal(2, figure.HeightInSamples);
        Assert.Matches("^[0-9a-f]{64}$", figure.ImageHash);
    }

    [Fact]
    public void CaptionLineFarFromImage_IsNotAttached()
    {
        // The image sits at y 400..408; the only caption-like line is far above it.
        var figures = FiguresOf(new TestPdfBuilder()
            .AddPageWithImage(["Introduction.", CaptionLine, "More body text."], left: 100, bottom: 400, size: 8));

        var figure = Assert.Single(figures);
        Assert.Null(figure.Caption);
    }

    [Fact]
    public void CaptionInAnotherColumn_IsNotAttached()
    {
        // Two-column guard: the caption-like line starts in column 1 (x=72…) while the image sits in
        // column 2 (x=400…) — vertical proximity alone must not pair them.
        var figures = FiguresOf(new TestPdfBuilder()
            .AddPageWithImage(["Introduction.", CaptionLine, "More body text."], left: 400, bottom: 716, size: 8));

        var figure = Assert.Single(figures);
        Assert.Null(figure.Caption);
    }

    [Fact]
    public void ImageMask_IsSkipped()
    {
        var figures = FiguresOf(new TestPdfBuilder()
            .AddPageWithImage(["Introduction.", CaptionLine], left: 100, bottom: 716, size: 8, isMask: true));

        Assert.Empty(figures);
    }

    [Fact]
    public void ParsingTwice_ProducesIdenticalFigures()
    {
        var builder = new TestPdfBuilder().AddPageWithImage(["Introduction.", CaptionLine], left: 100, bottom: 716, size: 8);
        Assert.Equal(FiguresOf(builder), FiguresOf(builder));
    }

    // ---------- import persistence ----------

    [Fact]
    public async Task Import_StoresFigureRowsWithCaptionsAndBounds()
    {
        await CreateDatabaseAsync();
        var projects = new ProjectService(new DatabaseService(_dbPath));
        var project = await projects.CreateProjectAsync("Figure Project");
        var pdfPath = PdfPath("figures.pdf");
        new TestPdfBuilder()
            .AddPageWithImage(["Body text above.", CaptionLine, "Body text below."], left: 100, bottom: 716, size: 8)
            .WriteTo(pdfPath);

        var result = await new DocumentImportService(new DatabaseService(_dbPath), new PdfPigParser())
            .ImportAsync(project.Id, pdfPath, "Figure Book");

        Assert.True(result.Success);
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var figure = await context.BookFigures.AsNoTracking().SingleAsync();
        Assert.Equal(result.Book!.Id, figure.BookId);
        Assert.Equal(1, figure.PageNumber);
        Assert.Equal(0, figure.FigureIndex);
        Assert.Equal(CaptionLine, figure.CaptionText);
        Assert.Equal(100, figure.BoundsLeft!.Value, 3);
        Assert.Equal(716, figure.BoundsBottom!.Value, 3);
        Assert.Equal(2, figure.WidthInSamples);
        Assert.Matches("^[0-9a-f]{64}$", figure.ImageHash);
    }

    [Fact]
    public async Task ReImport_ReplacesFigureRows_WithoutDuplicates()
    {
        await CreateDatabaseAsync();
        var projects = new ProjectService(new DatabaseService(_dbPath));
        var project = await projects.CreateProjectAsync("Figure Project");
        var pdfPath = PdfPath("figures.pdf");
        new TestPdfBuilder()
            .AddPageWithImage(["Body text above.", CaptionLine], left: 100, bottom: 716, size: 8)
            .WriteTo(pdfPath);

        var service = new DocumentImportService(new DatabaseService(_dbPath), new PdfPigParser());
        var first = await service.ImportAsync(project.Id, pdfPath, "Figure Book");
        Assert.True(first.Success);

        // Force the stale-row path: a Failed book misses the cache check, so re-import replaces content.
        using (var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath)))
        {
            var book = await context.Books.SingleAsync();
            book.Status = BookStatus.Failed;
            await context.SaveChangesAsync();
        }

        var second = await service.ImportAsync(project.Id, pdfPath, "Figure Book");
        Assert.True(second.Success);

        using var check = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var figures = await check.BookFigures.AsNoTracking().Where(f => f.BookId == first.Book!.Id).ToListAsync();
        Assert.Single(figures); // replaced, never duplicated
        Assert.Equal(CaptionLine, figures[0].CaptionText);
    }
}