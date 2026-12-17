using System.Security.Cryptography;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Project;
using CerebraStill.Services.Parsing;

namespace CerebraStill.Tests;

/// <summary>
/// PDF import tests (issue: PDF Import &amp; Document Text Extraction).
/// Each test gets its own temp directory and deletes it afterwards — same pattern as <see cref="PersistenceTests"/>.
/// </summary>
public sealed class DocumentImportTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DocumentImportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-pdf-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private DatabaseService CreateDatabaseService() => new(_dbPath);

    private async Task<(DatabaseService Database, ProjectService Projects, Guid ProjectId)> InitializeAsync()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();
        var projects = new ProjectService(CreateDatabaseService());
        var project = await projects.CreateProjectAsync("PDF Project");
        return (CreateDatabaseService(), projects, project.Id);
    }

    private string PdfPath(string name) => Path.Combine(_tempDir, name);

    private static string ExpectedHash(byte[] fileBytes) =>
        Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();

    // ---------- happy path ----------

    [Fact]
    public async Task Import_ValidPdf_StoresBookWithHashCountsAndPages()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("book.pdf");
        var fileBytes = new TestPdfBuilder()
            .AddPage("The quick brown fox", "jumps over the lazy dog.")
            .ToBytes();
        await File.WriteAllBytesAsync(pdfPath, fileBytes);

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath, "Test Book");

        Assert.True(result.Success);
        Assert.Null(result.ErrorKind);
        Assert.NotNull(result.Book);
        Assert.Equal("Test Book", result.Book!.Title);
        Assert.Equal(ExpectedHash(fileBytes), result.Book.FileHash);
        Assert.Equal(1, result.Book.PageCount);
        Assert.Equal(9, result.Book.WordCount); // "The quick brown fox jumps over the lazy dog."
        Assert.Equal(BookStatus.Completed, result.Book.Status);
        Assert.Equal(pdfPath, result.Book.SourceFile);
        Assert.False(result.FromCache);
        Assert.True(result.CharacterCount > 0);

        // The acceptance report figures must all come from stored data.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var stored = await context.Books.AsNoTracking().SingleAsync();
        Assert.Equal(result.Book.Id, stored.Id);
        var pages = await context.BookPages.AsNoTracking()
            .Where(p => p.BookId == stored.Id).OrderBy(p => p.PageNumber).ToListAsync();
        var page = Assert.Single(pages);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal(page.Text.Length, page.CharacterCount);
        Assert.Equal(result.CharacterCount, page.CharacterCount);
    }

    [Fact]
    public async Task Import_MultiPagePdf_PreservesPageNumbering_AndBlankPageGetsRow()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("multi.pdf");
        new TestPdfBuilder()
            .AddPage("First page text.")
            .AddBlankPage() // empty/scanned page: must still get a row so numbering stays gapless
            .AddPage("Third page text.")
            .WriteTo(pdfPath);

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath, "Multi");

        Assert.True(result.Success);
        Assert.Equal(3, result.Book!.PageCount);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var pages = await context.BookPages.AsNoTracking()
            .Where(p => p.BookId == result.Book.Id).OrderBy(p => p.PageNumber).ToListAsync();

        Assert.Equal([1, 2, 3], pages.Select(p => p.PageNumber).ToArray()); // 1-based, gapless
        Assert.Equal("First page text.", pages[0].Text);
        Assert.Equal("", pages[1].Text); // empty page preserved as a row
        Assert.Equal(0, pages[1].CharacterCount);
        Assert.Equal("Third page text.", pages[2].Text);
    }

    [Fact]
    public async Task Import_Reimport_SkipsParsing_AndReturnsCachedBook()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("cached.pdf");
        new TestPdfBuilder().AddPage("Only page.").WriteTo(pdfPath);

        var parser = new CountingParser(new PdfPigParser());
        var service = new DocumentImportService(database, parser);

        var first = await service.ImportAsync(projectId, pdfPath, "Cached");
        Assert.True(first.Success);
        Assert.Equal(1, parser.CallCount);

        var second = await service.ImportAsync(projectId, pdfPath, "Cached");
        Assert.True(second.Success);
        Assert.True(second.FromCache);
        Assert.Equal(1, parser.CallCount); // the PDF was not re-parsed
        Assert.Equal(first.Book!.Id, second.Book!.Id);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(1, await context.Books.CountAsync()); // no duplicate book
        Assert.Equal(1, await context.BookPages.CountAsync()); // no duplicate pages
    }

    [Fact]
    public async Task FindBookByHash_FindsImportedBook_AndMissesOtherProjects()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("hash.pdf");
        var fileBytes = new TestPdfBuilder().AddPage("Hash me.").ToBytes();
        await File.WriteAllBytesAsync(pdfPath, fileBytes);

        await new DocumentImportService(database, new PdfPigParser()).ImportAsync(projectId, pdfPath, "Hash");

        var books = new BookService(database);
        var found = await books.FindBookByHashAsync(projectId, ExpectedHash(fileBytes));
        Assert.NotNull(found);
        Assert.Equal("Hash", found!.Title);

        Assert.Null(await books.FindBookByHashAsync(projectId, ExpectedHash([1, 2, 3])));
        Assert.Null(await books.FindBookByHashAsync(Guid.NewGuid(), ExpectedHash(fileBytes)));
    }

    // ---------- error handling ----------

    [Fact]
    public async Task Import_MissingFile_ReturnsFileNotFound()
    {
        var (database, _, projectId) = await InitializeAsync();

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, PdfPath("does-not-exist.pdf"));

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.FileNotFound, result.ErrorKind);
        Assert.Null(result.Book);
    }

    [Fact]
    public async Task Import_GarbageFile_ReturnsInvalidDocument_AndStoresNothing()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("garbage.pdf");
        await File.WriteAllTextAsync(pdfPath, "This is definitely not a PDF.");

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.InvalidDocument, result.ErrorKind);
        Assert.Null(result.Book);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(0, await context.Books.CountAsync()); // a failed import leaves no half-written state
        Assert.Equal(0, await context.BookPages.CountAsync());
    }

    [Fact]
    public async Task Import_TruncatedPdf_ReturnsCorruptedDocument()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("truncated.pdf");
        var bytes = new TestPdfBuilder().AddPage("Half a book.").ToBytes();
        await File.WriteAllBytesAsync(pdfPath, bytes[..(bytes.Length / 2)]); // valid %PDF header, broken body

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.CorruptedDocument, result.ErrorKind);
    }

    [Fact]
    public async Task Import_PasswordProtected_ReturnsPasswordProtected()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("locked.pdf");
        new TestPdfBuilder().AddPage("Secret.").WriteTo(pdfPath);

        // A stub parser stands in for a real encrypted file (building one needs an encryption library the repo does not have).
        var stub = new StubParser(new DocumentParseException(DocumentImportErrorKind.PasswordProtected, "encrypted"));
        var result = await new DocumentImportService(database, stub).ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.PasswordProtected, result.ErrorKind);
    }

    [Fact]
    public async Task Import_ZeroPagePdf_ReturnsEmptyDocument()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("empty.pdf");
        await File.WriteAllBytesAsync(pdfPath, TestPdfBuilder.ZeroPagePdfBytes());

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.EmptyDocument, result.ErrorKind);
    }

    [Fact]
    public async Task Import_ImageOnlyPdf_ReturnsImageOnly()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("scanned.pdf");
        new TestPdfBuilder().AddBlankPage().AddBlankPage().WriteTo(pdfPath); // pages with no text operations

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.ImageOnly, result.ErrorKind);
    }

    [Fact]
    public async Task Import_UnknownParserFailure_ReturnsCorruptedDocument_AndDoesNotThrow()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("weird.pdf");
        new TestPdfBuilder().AddPage("Text.").WriteTo(pdfPath);

        var result = await new DocumentImportService(database, new StubParser(new InvalidOperationException("boom")))
            .ImportAsync(projectId, pdfPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.CorruptedDocument, result.ErrorKind);
    }

    // ---------- normalization through the real pipeline ----------

    [Fact]
    public async Task Import_NormalizesHyphenatedBreaks_AndStripsRepeatedHeadersFooters()
    {
        var (database, _, projectId) = await InitializeAsync();
        var pdfPath = PdfPath("normalized.pdf");
        new TestPdfBuilder()
            .AddPage("Chapter Header", "The infor-", "mation is split here.", "Chapter Footer")
            .AddPage("Chapter Header", "More body text.", "Chapter Footer")
            .AddPage("Chapter Header", "Final body text.", "Chapter Footer")
            .WriteTo(pdfPath);

        var result = await new DocumentImportService(database, new PdfPigParser())
            .ImportAsync(projectId, pdfPath, "Normalized");

        Assert.True(result.Success);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var pages = await context.BookPages.AsNoTracking()
            .Where(p => p.BookId == result.Book!.Id).OrderBy(p => p.PageNumber).ToListAsync();

        Assert.Equal(3, pages.Count);
        // Hyphenated line break rejoined:
        Assert.Contains("The information is split here.", pages[0].Text);
        // Repeated header/footer stripped on every page (exact repetition on a clear majority):
        Assert.DoesNotContain("Chapter Header", string.Join("\n", pages.Select(p => p.Text)));
        Assert.DoesNotContain("Chapter Footer", string.Join("\n", pages.Select(p => p.Text)));
        // Real content survives:
        Assert.Contains("More body text.", pages[1].Text);
    }

    // ---------- TextNormalizer unit rules ----------

    [Fact]
    public void Normalizer_CollapsesWhitespace_AndTrimsLines()
    {
        // Second line starts uppercase so the conservative line-merge rule does not fire here.
        Assert.Equal("a b c\nD e", TextNormalizer.NormalizePageText("  a   b\t\tc  \n\n   D   e   "));
    }

    [Fact]
    public void Normalizer_RejoinsHyphenatedLineBreaks_OnlyForLowercaseContinuations()
    {
        Assert.Equal("information", TextNormalizer.NormalizePageText("infor-\nmation"));
        Assert.Equal("End of sentence.\nNew Line", TextNormalizer.NormalizePageText("End of sentence.\nNew Line"));
        Assert.Equal("Hyphen-\nNext", TextNormalizer.NormalizePageText("Hyphen-\nNext")); // uppercase continuation: no rejoin, no merge
    }

    [Fact]
    public void Normalizer_MergesBrokenLineEndings_Conservatively()
    {
        // No sentence punctuation + lowercase continuation → merge with a space.
        Assert.Equal("the quick brown fox", TextNormalizer.NormalizePageText("the quick\nbrown fox"));
        // Sentence end → lines stay separate.
        Assert.Equal("Done.\nAnother", TextNormalizer.NormalizePageText("Done.\nAnother"));
    }

    [Fact]
    public void Normalizer_StripsRepeatedHeadersFooters_OnlyOnClearMajority()
    {
        var pages = TextNormalizer.NormalizePages(
        [
            "Running Header\nBody one.\nRunning Footer",
            "Running Header\nBody two.\nRunning Footer",
            "Running Header\nBody three.\nRunning Footer",
        ]);

        Assert.Equal(["Body one.", "Body two.", "Body three."], pages);
    }

    [Fact]
    public void Normalizer_KeepsEdgeLines_WhenRepetitionIsNotMajority()
    {
        var pages = TextNormalizer.NormalizePages(
        [
            "Unique Header\nBody one.",
            "Other Header\nBody two.",
            "Another Header\nBody three.",
        ]);

        Assert.Contains("Unique Header", pages[0]);
        Assert.Contains("Other Header", pages[1]);
        Assert.Contains("Another Header", pages[2]);
    }

    [Fact]
    public void Normalizer_FlagsEmptyPages()
    {
        Assert.True(TextNormalizer.IsEmpty(TextNormalizer.NormalizePageText("   \n\t\n")));
        Assert.False(TextNormalizer.IsEmpty(TextNormalizer.NormalizePageText("text")));
    }

    // ---------- Office formats (docx / odt) ----------

    [Fact]
    public async Task Import_Docx_StoresSinglePageAndFigureRows()
    {
        var (database, _, projectId) = await InitializeAsync();
        var png = TestImageBytes.Png(2, 2);
        var docxPath = Path.Combine(_tempDir, "book.docx");
        new TestDocxBuilder()
            .Paragraph("The introduction.")
            .Image(png)
            .Paragraph("Figure 1: the diagram")
            .WriteTo(docxPath);

        var result = await new DocumentImportService(database, new DocxParser())
            .ImportAsync(projectId, docxPath, "Word Book");

        Assert.True(result.Success);
        Assert.Null(result.ErrorKind);
        Assert.Equal("Word Book", result.Book!.Title);
        Assert.Equal(1, result.Book.PageCount); // Word has no intrinsic pages — one logical page
        Assert.True(result.Book.WordCount > 0);
        Assert.Equal(BookStatus.Completed, result.Book.Status);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var figure = Assert.Single(await context.BookFigures.AsNoTracking()
            .Where(f => f.BookId == result.Book.Id).ToListAsync());
        Assert.Equal(1, figure.PageNumber);
        Assert.Equal(0, figure.FigureIndex);
        Assert.Equal("Figure 1: the diagram", figure.CaptionText);
        Assert.Null(figure.BoundsLeft); // no page geometry in Word — bounds stay null
        Assert.Null(figure.BoundsBottom);
        Assert.Null(figure.BoundsWidth);
        Assert.Null(figure.BoundsHeight);
        Assert.Equal(2, figure.WidthInSamples);
        Assert.Equal(2, figure.HeightInSamples);
        Assert.Equal(ExpectedHash(png), figure.ImageHash);
    }

    [Fact]
    public async Task Import_Docx_ImageOnly_ReportsImageOnly_AndStoresNothing()
    {
        var (database, _, projectId) = await InitializeAsync();
        var docxPath = Path.Combine(_tempDir, "images.docx");
        new TestDocxBuilder().Image(TestImageBytes.Png()).WriteTo(docxPath);

        var result = await new DocumentImportService(database, new DocxParser())
            .ImportAsync(projectId, docxPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.ImageOnly, result.ErrorKind);
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Empty(await context.Books.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Import_Docx_Empty_ReportsEmptyDocument()
    {
        var (database, _, projectId) = await InitializeAsync();
        var docxPath = Path.Combine(_tempDir, "empty.docx");
        new TestDocxBuilder().WriteTo(docxPath);

        var result = await new DocumentImportService(database, new DocxParser())
            .ImportAsync(projectId, docxPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.EmptyDocument, result.ErrorKind);
    }

    [Fact]
    public async Task Import_Docx_Encrypted_ReportsPasswordProtected()
    {
        var (database, _, projectId) = await InitializeAsync();
        var docxPath = Path.Combine(_tempDir, "encrypted.docx");
        await File.WriteAllBytesAsync(docxPath, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0xE0, 0xE1]);

        var result = await new DocumentImportService(database, new DocxParser())
            .ImportAsync(projectId, docxPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.PasswordProtected, result.ErrorKind);
    }

    [Fact]
    public async Task Import_Odt_StoresSinglePageAndFigureRows()
    {
        var (database, _, projectId) = await InitializeAsync();
        var png = TestImageBytes.Png(2, 2);
        var odtPath = Path.Combine(_tempDir, "book.odt");
        new TestOdtBuilder()
            .Paragraph("The introduction.")
            .Image("pic.png", png)
            .Paragraph("Figure 1: the diagram")
            .WriteTo(odtPath);

        var result = await new DocumentImportService(database, new OdtParser())
            .ImportAsync(projectId, odtPath, "OpenDocument Book");

        Assert.True(result.Success);
        Assert.Null(result.ErrorKind);
        Assert.Equal("OpenDocument Book", result.Book!.Title);
        Assert.Equal(1, result.Book.PageCount); // ODF has no intrinsic pages — one logical page

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var figure = Assert.Single(await context.BookFigures.AsNoTracking()
            .Where(f => f.BookId == result.Book.Id).ToListAsync());
        Assert.Equal(1, figure.PageNumber);
        Assert.Equal(0, figure.FigureIndex);
        Assert.Equal("Figure 1: the diagram", figure.CaptionText);
        Assert.Null(figure.BoundsLeft);
        Assert.Null(figure.BoundsBottom);
        Assert.Null(figure.BoundsWidth);
        Assert.Null(figure.BoundsHeight);
        Assert.Equal(2, figure.WidthInSamples);
        Assert.Equal(2, figure.HeightInSamples);
        Assert.Equal(ExpectedHash(png), figure.ImageHash);
    }

    [Fact]
    public async Task Import_ThroughRouter_DispatchesByExtension()
    {
        // The DI composition shape: the service only ever sees the router, never a format library.
        var (database, _, projectId) = await InitializeAsync();
        var docxPath = Path.Combine(_tempDir, "routed.docx");
        new TestDocxBuilder().Paragraph("Routed content.").WriteTo(docxPath);
        var router = new DocumentParserRouter(new PdfPigParser(), new DocxParser(), new OdtParser());

        var result = await new DocumentImportService(database, router).ImportAsync(projectId, docxPath);

        Assert.True(result.Success);
        Assert.Equal(1, result.Book!.PageCount);
    }

    [Fact]
    public async Task Import_LegacyDoc_ThroughRouter_ReportsUnsupportedFormat()
    {
        var (database, _, projectId) = await InitializeAsync();
        var docPath = Path.Combine(_tempDir, "legacy.doc"); // Word 97-2003 binary — out of MVP scope
        await File.WriteAllBytesAsync(docPath, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);
        var router = new DocumentParserRouter(new PdfPigParser(), new DocxParser(), new OdtParser());

        var result = await new DocumentImportService(database, router).ImportAsync(projectId, docPath);

        Assert.False(result.Success);
        Assert.Equal(DocumentImportErrorKind.UnsupportedFormat, result.ErrorKind);
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Empty(await context.Books.AsNoTracking().ToListAsync());
    }

    // ---------- stubs ----------

    private sealed class StubParser(Exception toThrow) : IDocumentParser
    {
        public Document Parse(string pdfPath, CancellationToken cancellationToken = default) => throw toThrow;

        public FigureImage? ExtractFigureImage(string pdfPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default) => null;
    }

    private sealed class CountingParser(IDocumentParser inner) : IDocumentParser
    {
        public int CallCount { get; private set; }

        public Document Parse(string pdfPath, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return inner.Parse(pdfPath, cancellationToken);
        }

        public FigureImage? ExtractFigureImage(string pdfPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default) =>
            inner.ExtractFigureImage(pdfPath, pageNumber, figureIndex, cancellationToken);
    }
}