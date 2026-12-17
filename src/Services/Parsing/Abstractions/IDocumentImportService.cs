using CerebraStill.Data.Entities;

namespace CerebraStill.Services.Parsing.Abstractions;

/// <summary>
/// Document import pipeline (issue: PDF Import & Document Text Extraction): validate → hash → cache check → parse →
/// normalize → persist book + one row per page. Never throws for import errors — every failure is a structured
/// <see cref="Models.DocumentImportResult"/>.
/// </summary>
public interface IDocumentImportService
{
    /// <summary>
    /// Imports the document at <paramref name="documentPath"/> into <paramref name="projectId"/>. Re-importing a file hash that
    /// is already stored as Completed (with its source file still present) skips parsing and returns the existing book.
    /// </summary>
    /// <param name="title">Book title; defaults to the file name without extension.</param>
    Task<Models.DocumentImportResult> ImportAsync(Guid projectId, string documentPath, string? title = null, CancellationToken cancellationToken = default);
}