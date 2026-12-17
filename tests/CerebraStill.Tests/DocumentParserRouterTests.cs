using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Parsing;

namespace CerebraStill.Tests;

/// <summary>
/// Extension-dispatch tests for <see cref="DocumentParserRouter"/> (issue: Word and OpenDocument Import).
/// The router is the only place a caller's file extension meets a format library — dispatch and rejection
/// are the whole contract, so the markers prove which parser received the call.
/// </summary>
public sealed class DocumentParserRouterTests
{
    private sealed class MarkerParser(string marker) : IDocumentParser
    {
        public int ParseCalls { get; private set; }

        public int ExtractCalls { get; private set; }

        public Document Parse(string documentPath, CancellationToken cancellationToken = default)
        {
            ParseCalls++;
            return new Document([new DocumentPage(1, marker)]);
        }

        public FigureImage? ExtractFigureImage(string documentPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default)
        {
            ExtractCalls++;
            return new FigureImage("image/png", []);
        }
    }

    private static DocumentParserRouter CreateRouter(
        out MarkerParser pdf, out MarkerParser docx, out MarkerParser odt)
    {
        pdf = new MarkerParser("pdf");
        docx = new MarkerParser("docx");
        odt = new MarkerParser("odt");
        return new DocumentParserRouter(pdf, docx, odt);
    }

    [Theory]
    [InlineData("book.pdf", "pdf")]
    [InlineData("book.docx", "docx")]
    [InlineData("book.DOCX", "docx")] // case-insensitive
    [InlineData("book.odt", "odt")]
    [InlineData("book.Odt", "odt")]
    public void Parse_RoutesByExtension(string fileName, string expectedMarker)
    {
        var router = CreateRouter(out _, out _, out _);
        var path = Path.Combine(Path.GetTempPath(), fileName);

        var document = router.Parse(path);

        // Each parser returns its own marker — the marker text proves which one received the call.
        Assert.Equal(expectedMarker, Assert.Single(document.Pages).Text);
    }

    [Fact]
    public void Parse_ExtractFigureImage_RoutesToTheSameParser()
    {
        var router = CreateRouter(out _, out var docx, out _);

        router.ExtractFigureImage("image.docx", 1, 0);

        Assert.Equal(1, docx.ExtractCalls);
    }

    [Theory]
    [InlineData("legacy.doc")] // Word 97-2003 binary — out of MVP scope
    [InlineData("notes.rtf")]
    [InlineData("plain.txt")]
    [InlineData("noextension")]
    public void Parse_UnknownExtension_ThrowsUnsupportedFormat(string fileName)
    {
        var router = CreateRouter(out _, out _, out _);

        var exception = Assert.Throws<DocumentParseException>(
            () => router.Parse(Path.Combine(Path.GetTempPath(), fileName)));

        Assert.Equal(DocumentImportErrorKind.UnsupportedFormat, exception.Kind);
        Assert.Contains(".docx", exception.Message); // the message names what IS supported
    }
}