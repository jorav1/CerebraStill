using CerebraStill.Models;
using CerebraStill.Services.Parsing.Abstractions;

namespace CerebraStill.Services.Parsing;

/// <summary>
/// Dispatches <see cref="IDocumentParser"/> calls to the format parser matching the file extension
/// (issue: Word and OpenDocument Import). Unknown extensions fail with the structured
/// <see cref="DocumentImportErrorKind.UnsupportedFormat"/> before any parsing happens; callers never name a
/// format library. Case-insensitive, so ".DOCX" and ".docx" behave the same.
/// </summary>
public sealed class DocumentParserRouter : IDocumentParser
{
    private readonly IReadOnlyDictionary<string, IDocumentParser> _parsers;

    public DocumentParserRouter(IDocumentParser pdfParser, IDocumentParser docxParser, IDocumentParser odtParser)
    {
        _parsers = new Dictionary<string, IDocumentParser>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = pdfParser,
            [".docx"] = docxParser,
            [".odt"] = odtParser,
        };
    }

    /// <inheritdoc/>
    public Document Parse(string documentPath, CancellationToken cancellationToken = default) =>
        Resolve(documentPath).Parse(documentPath, cancellationToken);

    /// <inheritdoc/>
    public FigureImage? ExtractFigureImage(string documentPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default) =>
        Resolve(documentPath).ExtractFigureImage(documentPath, pageNumber, figureIndex, cancellationToken);

    private IDocumentParser Resolve(string documentPath)
    {
        var extension = Path.GetExtension(documentPath);
        return _parsers.TryGetValue(extension, out var parser)
            ? parser
            : throw new DocumentParseException(
                DocumentImportErrorKind.UnsupportedFormat,
                $"Unsupported document format '{extension}'. Supported: PDF, Word (.docx), OpenDocument text (.odt).");
    }
}