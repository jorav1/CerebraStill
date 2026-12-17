using System.Security.Cryptography;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Parsing;

namespace CerebraStill.Tests;

/// <summary>
/// Word (.docx) parser tests (issue: Word and OpenDocument Import). Fixtures are generated with
/// <see cref="TestDocxBuilder"/> — minimal, structurally valid OOXML packages, BCL only.
/// </summary>
public sealed class DocxParserTests : IDisposable
{
    private readonly string _tempDir;

    public DocxParserTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-docx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private string DocxPath(string name) => Path.Combine(_tempDir, name);

    private string WriteDocx(TestDocxBuilder builder, string name = "doc.docx")
    {
        var path = DocxPath(name);
        builder.WriteTo(path);
        return path;
    }

    private static string ExpectedImageHash(byte[] imageBytes) =>
        Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant();

    // ---------- text extraction ----------

    [Fact]
    public void Parse_ParagraphsHeadingsAndTables_InDocumentOrder()
    {
        var path = WriteDocx(new TestDocxBuilder()
            .Paragraph("First paragraph")
            .Paragraph("Heading text", "Heading1")
            .Table(["Alpha", "Beta"], ["Gamma", "Delta"])
            .Paragraph("Last"));

        var document = new DocxParser().Parse(path);

        var page = Assert.Single(document.Pages);
        Assert.Equal(1, page.PageNumber); // single logical page — Word has no intrinsic pagination
        Assert.Equal("First paragraph\nHeading text\nAlpha Beta\nGamma Delta\nLast", page.Text);
        Assert.Empty(page.Figures);
    }

    [Fact]
    public void Parse_MultipleBlocks_StillOneLogicalPage()
    {
        var path = WriteDocx(new TestDocxBuilder()
            .Paragraph("One")
            .Paragraph("Two")
            .Paragraph("Three"));

        var document = new DocxParser().Parse(path);

        Assert.Single(document.Pages);
        Assert.Equal("One\nTwo\nThree", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_LineBreaksAndTabs_BecomeNewlinesAndTabs()
    {
        var path = WriteDocx(new TestDocxBuilder().Raw(
            "<w:p><w:r>" +
            "<w:t xml:space=\"preserve\">line one</w:t><w:br/>" +
            "<w:t xml:space=\"preserve\">line two</w:t><w:tab/>" +
            "<w:t xml:space=\"preserve\">col</w:t>" +
            "</w:r></w:p>"));

        var document = new DocxParser().Parse(path);

        Assert.Equal("line one\nline two\tcol", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_TrackedChanges_FollowsTheAcceptChangesView()
    {
        // w:ins content is included, w:delText is dropped — the reader sees the accepted document.
        var path = WriteDocx(new TestDocxBuilder().Raw(
            "<w:p>" +
            "<w:ins w:id=\"1\" w:author=\"Tester\"><w:r><w:t xml:space=\"preserve\">inserted</w:t></w:r></w:ins>" +
            "<w:del w:id=\"2\" w:author=\"Tester\"><w:r><w:delText xml:space=\"preserve\">deleted</w:delText></w:r></w:del>" +
            "<w:r><w:t xml:space=\"preserve\"> kept</w:t></w:r>" +
            "</w:p>"));

        var document = new DocxParser().Parse(path);

        Assert.Equal("inserted kept", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_TextBoxesAndAlternateContentFallback_AreExcluded()
    {
        var path = WriteDocx(new TestDocxBuilder().Raw(
            "<w:p><w:r><w:t xml:space=\"preserve\">real</w:t></w:r>" +
            "<mc:AlternateContent xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\">" +
            "<mc:Choice>" +
            "<w:pict><v:textbox xmlns:v=\"urn:schemas-microsoft-com:vml\">" +
            "<w:txbxContent><w:p><w:r><w:t xml:space=\"preserve\">box text</w:t></w:r></w:p></w:txbxContent>" +
            "</v:textbox></w:pict>" +
            "</mc:Choice>" +
            "<mc:Fallback>" +
            "<w:pict><v:textbox xmlns:v=\"urn:schemas-microsoft-com:vml\">" +
            "<w:txbxContent><w:p><w:r><w:t xml:space=\"preserve\">fallback text</w:t></w:r></w:p></w:txbxContent>" +
            "</v:textbox></w:pict>" +
            "</mc:Fallback>" +
            "</mc:AlternateContent></w:p>"));

        var document = new DocxParser().Parse(path);

        Assert.Equal("real", document.Pages[0].Text); // neither the Choice's box text nor the Fallback duplicate
    }

    [Fact]
    public void Parse_FieldCodesAreNotContent()
    {
        var path = WriteDocx(new TestDocxBuilder().Raw(
            "<w:p><w:r><w:instrText xml:space=\"preserve\"> PAGE </w:instrText></w:r>" +
            "<w:r><w:t xml:space=\"preserve\">text</w:t></w:r></w:p>"));

        var document = new DocxParser().Parse(path);

        Assert.Equal("text", document.Pages[0].Text);
    }

    [Fact]
    public void Parse_EmptyDocument_ReturnsZeroPages()
    {
        var path = WriteDocx(new TestDocxBuilder());

        var document = new DocxParser().Parse(path);

        Assert.Empty(document.Pages); // the import service turns this into EmptyDocument
    }

    // ---------- figures ----------

    [Fact]
    public void Parse_Figures_CarryMetadataHashesAndCaptions()
    {
        var png1 = TestImageBytes.Png(2, 2);
        var png2 = TestImageBytes.Png(3, 1);
        var path = WriteDocx(new TestDocxBuilder()
            .Image(png1)
            .Paragraph("Figure 1: test diagram") // keyword rule, caption below
            .Image(png2)
            .Paragraph("A lovely landscape", "IllustrationCaption")); // caption-style bonus, no keyword

        var document = new DocxParser().Parse(path);
        var figures = document.Pages[0].Figures;

        Assert.Equal(2, figures.Count);

        Assert.Equal(1, figures[0].PageNumber);
        Assert.Equal(0, figures[0].FigureIndex);
        Assert.Null(figures[0].Left); // Word geometry is not page-space — bounds stay null, never invented
        Assert.Null(figures[0].Bottom);
        Assert.Null(figures[0].Width);
        Assert.Null(figures[0].Height);
        Assert.Equal(2, figures[0].WidthInSamples);
        Assert.Equal(2, figures[0].HeightInSamples);
        Assert.Equal(ExpectedImageHash(png1), figures[0].ImageHash);
        Assert.Equal("Figure 1: test diagram", figures[0].Caption);

        Assert.Equal(1, figures[1].FigureIndex);
        Assert.Equal(3, figures[1].WidthInSamples);
        Assert.Equal(1, figures[1].HeightInSamples);
        Assert.Equal(ExpectedImageHash(png2), figures[1].ImageHash);
        Assert.Equal("A lovely landscape", figures[1].Caption); // picked up via the caption style, not the keyword
    }

    [Fact]
    public void Parse_CaptionAboveFigure_IsUsedWhenNoCaptionBelow()
    {
        var path = WriteDocx(new TestDocxBuilder()
            .Paragraph("Diagram 3: before the image")
            .Image(TestImageBytes.Png()));

        var document = new DocxParser().Parse(path);

        Assert.Equal("Diagram 3: before the image", Assert.Single(document.Pages[0].Figures).Caption);
    }

    [Fact]
    public void Parse_PlainAdjacentText_IsNotACaption()
    {
        var path = WriteDocx(new TestDocxBuilder()
            .Paragraph("just text")
            .Image(TestImageBytes.Png())
            .Paragraph("more text"));

        var document = new DocxParser().Parse(path);

        Assert.Null(Assert.Single(document.Pages[0].Figures).Caption); // no caption beats a wrong caption
    }

    [Fact]
    public void Parse_OverlongCaption_IsClamped()
    {
        var path = WriteDocx(new TestDocxBuilder()
            .Image(TestImageBytes.Png())
            .Paragraph("Figure: " + new string('x', 400)));

        var document = new DocxParser().Parse(path);

        var caption = Assert.Single(document.Pages[0].Figures).Caption;
        Assert.NotNull(caption);
        Assert.Equal(CaptionRules.MaxCaptionLength, caption!.Length);
    }

    [Fact]
    public void Parse_LegacyVmlImage_IsExtracted()
    {
        var builder = new TestDocxBuilder();
        var relationshipId = builder.RegisterImage(TestImageBytes.Png());
        builder.Raw(
            $"<w:p><w:r><w:pict><v:shape xmlns:v=\"urn:schemas-microsoft-com:vml\">" +
            $"<v:imagedata xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" r:id=\"{relationshipId}\"/>" +
            "</v:shape></w:pict></w:r></w:p>");
        var path = WriteDocx(builder);

        var document = new DocxParser().Parse(path);
        var figure = Assert.Single(document.Pages[0].Figures);

        Assert.Equal(2, figure.WidthInSamples);
        var image = new DocxParser().ExtractFigureImage(path, 1, 0);
        Assert.NotNull(image);
        Assert.Equal("image/png", image!.MimeType);
    }

    [Fact]
    public void Parse_UnresolvableRelationship_IsFilteredFromFigures()
    {
        // A blip whose relationship does not exist is not embedded content — figures and extraction must agree.
        var path = WriteDocx(new TestDocxBuilder().Raw(
            "<w:p><w:r><w:drawing><a:blip xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" r:embed=\"rId99\"/>" +
            "</w:drawing></w:r></w:p>"));

        var parser = new DocxParser();

        Assert.Empty(parser.Parse(path).Pages[0].Figures);
        Assert.Null(parser.ExtractFigureImage(path, 1, 0));
    }

    [Fact]
    public void Parse_UnsupportedImageFormat_KeepsMetadataButNoVisionBytes()
    {
        var emf = TestImageBytes.UnsupportedImage();
        var path = WriteDocx(new TestDocxBuilder().Image(emf, "emf"));

        var parser = new DocxParser();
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
        var path = WriteDocx(new TestDocxBuilder().Image(png));

        var image = new DocxParser().ExtractFigureImage(path, 1, 0);

        Assert.NotNull(image);
        Assert.Equal("image/png", image!.MimeType);
        Assert.Equal(png, image.Data); // original bytes, not re-encoded
    }

    [Fact]
    public void ExtractFigureImage_OutOfRangeIndex_ReturnsNull()
    {
        var path = WriteDocx(new TestDocxBuilder().Image(TestImageBytes.Png()));

        Assert.Null(new DocxParser().ExtractFigureImage(path, 1, 1));
    }

    // ---------- error classification ----------

    [Fact]
    public void Parse_CompoundFileHeader_ReportsPasswordProtected()
    {
        // OLE compound file: an encrypted .docx or a legacy .doc — content unreachable, never "corrupt".
        var path = DocxPath("encrypted.docx");
        File.WriteAllBytes(path, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0xE0, 0xE1]);

        var exception = Assert.Throws<DocumentParseException>(() => new DocxParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.PasswordProtected, exception.Kind);
    }

    [Fact]
    public void Parse_NotAZip_ReportsInvalidDocument()
    {
        var path = DocxPath("plain.docx");
        File.WriteAllText(path, "this is not a docx at all");

        var exception = Assert.Throws<DocumentParseException>(() => new DocxParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.InvalidDocument, exception.Kind);
    }

    [Fact]
    public void Parse_JunkAfterZipHeader_ReportsCorruptedDocument()
    {
        var path = DocxPath("junk.docx");
        File.WriteAllBytes(path, [0x50, 0x4B, 0x03, 0x04, 0xDE, 0xAD, 0xBE, 0xEF]);

        var exception = Assert.Throws<DocumentParseException>(() => new DocxParser().Parse(path));

        Assert.Equal(DocumentImportErrorKind.CorruptedDocument, exception.Kind);
    }

    [Fact]
    public void Parse_MissingFile_IsClassifiedNotCrashing()
    {
        // The service pre-checks existence; the parser must still surface a classified error, not a raw crash.
        var exception = Assert.Throws<DocumentParseException>(() => new DocxParser().Parse(DocxPath("does-not-exist.docx")));

        Assert.Equal(DocumentImportErrorKind.InvalidDocument, exception.Kind);
    }
}