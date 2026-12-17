using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Parsing;

namespace CerebraStill.Tests;

/// <summary>
/// OpenDocument (.odt) parser tests (issue: Word and OpenDocument Import). Fixtures are generated with
/// <see cref="TestOdtBuilder"/> — minimal, structurally valid ODF packages, BCL only.
/// </summary>
public sealed class OdtParserTests : IDisposable
{
    private readonly string _tempDir;

    public OdtParserTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-odt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private string OdtPath(string name) => Path.Combine(_tempDir, name);

    private string WriteOdt(TestOdtBuilder builder, string name = "doc.odt")
    {
        var path = OdtPath(name);
        builder.WriteTo(path);
        return path;
    }

    /// <summary>Hand-built ZIPs for the error-classification cases the builder cannot produce.</summary>
    private string WriteZip(string name, params (string EntryName, string Content)[] entries)
    {
        var path = OdtPath(name);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (entryName, content) in entries)
        {
            var entry = archive.CreateEntry(entryName);
            using var entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(content));
        }
        return path;
    }

    private static string ExpectedImageHash(byte[] imageBytes) =>
        Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant();

    // ---------- text extraction ----------

    [Fact]
    public void Parse_ParagraphsHeadingsListsAndTables_InDocumentOrder()
    {
        var path = WriteOdt(new TestOdtBuilder()
            .Paragraph("First paragraph")
            .Heading("Heading text")
            .List("item one", "item two")
            .Table(["Alpha", "Beta"], ["Gamma", "Delta"])
            .Paragraph("Last"));

        var document = new OdtParser().Parse(path);

        var page = Assert.Single(document.Pages);
        Assert.Equal(1, page.PageNumber); // single logical page — ODF has no intrinsic pagination
        Assert.Equal("First paragraph\nHeading text\nitem one\nitem two\nAlpha Beta\nGamma Delta\nLast", page.Text);
        Assert.Empty(page.Figures);
    }

    [Fact]
    public void Parse_LineBreakTabAndSpace_BecomeText()
    {
        var path = WriteOdt(new TestOdtBuilder().Raw(
            "<text:p>one<text:line-break/>two<text:tab/>three<text:s text:c=\"3\"/>four</text:p>"));

        var document = new OdtParser().Parse(path);

        Assert.Equal("one\ntwo\tthree   four", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_NestedListItems_AreFlattened()
    {
        var path = WriteOdt(new TestOdtBuilder().Raw(
            "<text:list>" +
            "<text:list-item><text:p>outer</text:p>" +
            "<text:list><text:list-item><text:p>inner</text:p></text:list-item></text:list>" +
            "</text:list-item>" +
            "</text:list>"));

        var document = new OdtParser().Parse(path);

        Assert.Equal("outer\ninner", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_TableHeaderRowsAndRowGroups_AreIncluded()
    {
        var path = WriteOdt(new TestOdtBuilder().Raw(
            "<table:table>" +
            "<table:table-header-rows><table:table-row><table:table-cell><text:p>Head</text:p></table:table-cell></table:table-row></table:table-header-rows>" +
            "<table:table-row><table:table-cell><text:p>Body</text:p></table:table-cell></table:table-row>" +
            "</table:table>"));

        var document = new OdtParser().Parse(path);

        Assert.Equal("Head\nBody", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_NotesAndTextBoxes_AreExcluded()
    {
        var path = WriteOdt(new TestOdtBuilder().Raw(
            "<text:p>real" +
            "<text:note text:id=\"ftn1\"><text:note-body><text:p>note text</text:p></text:note-body></text:note>" +
            "<draw:text-box><text:p>box text</text:p></draw:text-box>" +
            "</text:p>"));

        var document = new OdtParser().Parse(path);

        Assert.Equal("real", document.Pages[0].Text); // footnote and text-box content stay out (MVP exclusions)
    }

    [Fact]
    public void Parse_EmptyDocument_ReturnsZeroPages()
    {
        var path = WriteOdt(new TestOdtBuilder());

        var document = new OdtParser().Parse(path);

        Assert.Empty(document.Pages); // the import service turns this into EmptyDocument
    }

    // ---------- figures ----------

    [Fact]
    public void Parse_Figures_CarryMetadataHashesAndCaptions()
    {
        var png1 = TestImageBytes.Png(2, 2);
        var png2 = TestImageBytes.Png(1, 4);
        var path = WriteOdt(new TestOdtBuilder()
            .Image("pic1.png", png1)
            .Paragraph("Figure 2: the chart") // keyword rule, caption below
            .Image("pic2.png", png2)
            .Paragraph("Nice view", "Caption")); // caption-style bonus, no keyword

        var document = new OdtParser().Parse(path);
        var figures = document.Pages[0].Figures;

        Assert.Equal(2, figures.Count);

        Assert.Equal(1, figures[0].PageNumber);
        Assert.Equal(0, figures[0].FigureIndex);
        Assert.Null(figures[0].Left); // ODF geometry is not page-space — bounds stay null, never invented
        Assert.Null(figures[0].Bottom);
        Assert.Null(figures[0].Width);
        Assert.Null(figures[0].Height);
        Assert.Equal(2, figures[0].WidthInSamples);
        Assert.Equal(2, figures[0].HeightInSamples);
        Assert.Equal(ExpectedImageHash(png1), figures[0].ImageHash);
        Assert.Equal("Figure 2: the chart", figures[0].Caption);

        Assert.Equal(1, figures[1].FigureIndex);
        Assert.Equal(1, figures[1].WidthInSamples);
        Assert.Equal(4, figures[1].HeightInSamples);
        Assert.Equal(ExpectedImageHash(png2), figures[1].ImageHash);
        Assert.Equal("Nice view", figures[1].Caption); // picked up via the caption style, not the keyword
    }

    [Fact]
    public void Parse_UnresolvableImageHref_IsFilteredFromFigures()
    {
        // A draw:image pointing at a missing ZIP entry is not embedded content — figures and extraction must agree.
        var path = WriteOdt(new TestOdtBuilder().Raw(
            "<text:p><draw:frame><draw:image xlink:href=\"Pictures/missing.png\" " +
            "xlink:type=\"simple\" xlink:show=\"embed\" xlink:actuate=\"onLoad\"/></draw:frame></text:p>"));

        var parser = new OdtParser();

        Assert.Empty(parser.Parse(path).Pages[0].Figures);
        Assert.Null(parser.ExtractFigureImage(path, 1, 0));
    }

    [Fact]
    public void Parse_UnsupportedImageFormat_KeepsMetadataButNoVisionBytes()
    {
        var emf = TestImageBytes.UnsupportedImage();
        var path = WriteOdt(new TestOdtBuilder().Image("meta.emf", emf));

        var parser = new OdtParser();
        var figure = Assert.Single(parser.Parse(path).Pages[0].Figures);

        Assert.Equal(0, figure.WidthInSamples); // undeterminable — never guessed
        Assert.Equal(0, figure.HeightInSamples);
        Assert.Equal(ExpectedImageHash(emf), figure.ImageHash); // the row stays inspectable
        Assert.Null(parser.ExtractFigureImage(path, 1, 0)); // EMF/WMF: skip, never guess
    }

    [Fact]
    public void ExtractFigureImage_ReturnsOriginalBytes()
    {
        var png = TestImageBytes.Png(2, 3);
        var path = WriteOdt(new TestOdtBuilder().Image("pic.png", png));

        var image = new OdtParser().ExtractFigureImage(path, 1, 0);

        Assert.NotNull(image);
        Assert.Equal("image/png", image!.MimeType);
        Assert.Equal(png, image.Data); // original bytes, not re-encoded
    }

    [Fact]
    public void ExtractFigureImage_OutOfRangeIndex_ReturnsNull()
    {
        var path = WriteOdt(new TestOdtBuilder().Image("pic.png", TestImageBytes.Png()));

        Assert.Null(new OdtParser().ExtractFigureImage(path, 1, 1));
    }

    // ---------- error classification ----------

    [Fact]
    public void Parse_NotAZip_ReportsInvalidDocument()
    {
        var path = OdtPath("plain.odt");
        File.WriteAllText(path, "this is not an odt at all");

        var exception = Assert.Throws<DocumentParseException>(() => new OdtParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.InvalidDocument, exception.Kind);
    }

    [Fact]
    public void Parse_ZipWithoutContentXml_ReportsCorruptedDocument()
    {
        var path = WriteZip("no-content.odt", ("mimetype", "application/vnd.oasis.opendocument.text"));

        var exception = Assert.Throws<DocumentParseException>(() => new OdtParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.CorruptedDocument, exception.Kind);
    }

    [Fact]
    public void Parse_BrokenContentXml_ReportsCorruptedDocument()
    {
        var path = WriteZip("broken.odt", ("content.xml", "<office:document>")); // unclosed root — not parseable

        var exception = Assert.Throws<DocumentParseException>(() => new OdtParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.CorruptedDocument, exception.Kind);
    }
}