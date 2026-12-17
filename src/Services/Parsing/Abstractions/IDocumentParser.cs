using CerebraStill.Models;

namespace CerebraStill.Services.Parsing.Abstractions;

/// <summary>
/// The document text-extraction boundary (issue: "the parser must be isolated behind IDocumentParser"). One implementation per format; <see cref="DocumentParserRouter"/> dispatches on the file extension.
/// Implementations must not leak their library's exception types un-mapped in a way callers cannot classify;
/// <see cref="DocumentImportService"/> maps whatever escapes into structured <see cref="Models.DocumentImportErrorKind"/> results.
/// </summary>
public interface IDocumentParser
{
    /// <summary>Parses the document at <paramref name="documentPath"/> and returns its text page-by-page with 1-based page numbers (Word/ODT: a single logical page).</summary>
    Document Parse(string documentPath, CancellationToken cancellationToken = default);

    /// Extracts the displayable bytes of one figure (issue: Figure Information Pipeline, phase 2): the image's
    /// original bytes when a vision-usable format (PNG/JPEG/GIF) is available, null for image masks, formats
    /// outside that set (EMF/WMF/BMP/TIFF), or a damaged image. For Office formats <paramref name="pageNumber"/>
    /// is always 1. <paramref name="figureIndex"/> counts content images in document order, matching
    /// <see cref="DocumentPage.Figures"/>. The source file is re-read per call — figures are described once,
    /// so the cost is irrelevant.
    /// </summary>
    FigureImage? ExtractFigureImage(string documentPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default);
}