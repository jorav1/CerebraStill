namespace CerebraStill.Services.Export.Abstractions;

/// <summary>
/// The export target format for a generated output (issue: Markdown and Plain Text Export).
/// </summary>
public enum ExportFormat
{
    /// <summary>Markdown with a YAML front matter metadata block; the generated content is preserved verbatim.</summary>
    Markdown,

    /// <summary>Plain text — a metadata header plus the content with Markdown syntax stripped.</summary>
    PlainText,
}

/// <summary>
/// Metadata emitted at the beginning of an exported file (issue: Markdown and Plain Text Export).
/// Every value is supplied by the caller; the service only formats it.
/// </summary>
/// <param name="BookTitle">The title of the book the output was generated from; null/empty when unavailable.</param>
/// <param name="Author">The book's author; null/empty when unavailable — the author metadata line is then omitted.</param>
/// <param name="TargetMinutes">The target duration handed to the pipeline, in minutes.</param>
/// <param name="WordCount">The actual word count of the generated content.</param>
/// <param name="EstimatedReadingMinutes">The estimated reading duration, in minutes.</param>
/// <param name="EstimatedSpeakingMinutes">The estimated speaking duration, in minutes.</param>
/// <param name="GeneratedAtUtc">The generation (export) timestamp in UTC.</param>
public sealed record ExportMetadata(
    string? BookTitle,
    string? Author,
    double TargetMinutes,
    int WordCount,
    double EstimatedReadingMinutes,
    double EstimatedSpeakingMinutes,
    DateTime GeneratedAtUtc);

/// <summary>
/// File-export service (issue: Markdown and Plain Text Export). Formats a generated output as
/// Markdown or plain text with a metadata header and writes it to disk as UTF-8. Formatting is
/// pure and testable; writing uses standard .NET file APIs only — no internet, no external services.
/// </summary>
public interface IExportService
{
    /// <summary>
    /// Formats <paramref name="content"/> with a metadata header for the chosen format. Pure
    /// string formatting — no I/O. Never throws, including for null/empty/malformed content.
    /// </summary>
    /// <param name="content">The generated output; already Markdown from the pipeline. Null/empty is valid.</param>
    /// <param name="format">Markdown or plain text.</param>
    /// <param name="metadata">The metadata emitted at the beginning of the export.</param>
    string Format(string? content, ExportFormat format, ExportMetadata metadata);

    /// <summary>
    /// Formats via <see cref="Format"/> and writes the result to <paramref name="filePath"/> as
    /// UTF-8 without BOM.
    /// </summary>
    /// <param name="filePath">The destination file path selected by the user.</param>
    /// <param name="content">The generated output; may be null/empty.</param>
    /// <param name="format">Markdown or plain text.</param>
    /// <param name="metadata">The metadata emitted at the beginning of the export.</param>
    /// <param name="cancellationToken">Cancellation token forwarded to the file write.</param>
    /// <exception cref="IOException">The file could not be written (invalid path, disk error, ...).</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the path was denied.</exception>
    Task ExportAsync(string filePath, string? content, ExportFormat format, ExportMetadata metadata, CancellationToken cancellationToken = default);
}