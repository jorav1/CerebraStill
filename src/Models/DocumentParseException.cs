using CerebraStill.Models;

namespace CerebraStill.Models;

/// <summary>
/// A typed document parse failure carrying the structured <see cref="DocumentImportErrorKind"/> already decided by the parser.
/// Keeps each format library's exception types inside its parser (<c>PdfPigParser</c>, <c>DocxParser</c>, <c>OdtParser</c>) (issue: the parser must stay replaceable) —
/// <see cref="Services.IDocumentImportService"/> maps this to a structured result without ever naming the library.
/// </summary>
public sealed class DocumentParseException : Exception
{
    public DocumentParseException(DocumentImportErrorKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public DocumentImportErrorKind Kind { get; }
}