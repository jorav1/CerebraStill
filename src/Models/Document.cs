namespace CerebraStill.Models;

/// <summary>
/// The internal document representation produced by the format parsers (issue: PDF Import & Document Text Extraction).
/// The contract between <c>IDocumentParser</c> and the import service — deliberately free of parser-specific properties.
/// </summary>
public sealed class Document
{
    /// <param name="pages">Pages in source order; page numbers are 1-based and gapless.</param>
    public Document(IReadOnlyList<DocumentPage> pages) => Pages = pages;

    public IReadOnlyList<DocumentPage> Pages { get; }
}

/// <summary>One extracted page. <see cref="PageNumber"/> is 1-based and traceable back to the source document.</summary>
public sealed record DocumentPage(int PageNumber, string Text)
{
    /// <summary>
    /// Content images detected on this page (issue: Figure Information Pipeline), in page order; image masks
    /// (soft masks / stencils) are rendering artifacts and never included. Empty for a text-only page.
    /// </summary>
    public IReadOnlyList<FigureRef> Figures { get; init; } = [];

    public int CharacterCount => Text.Length;
}

/// <summary>
/// One figure (content image) detected on a page (issue: Figure Information Pipeline) — geometry, size and the
/// caption associated with it at parse time. The image bytes are deliberately not carried: the import service
/// persists the metadata, and pixels are re-extracted from the source file on demand.
/// </summary>
/// <param name="PageNumber">1-based page number within the source document (1 for Word/ODT — they have no intrinsic pages).</param>
/// <param name="FigureIndex">Zero-based index of the figure within its page.</param>
/// <param name="Left">Figure left edge in page space (points, y bottom-up); null for formats without page geometry (Word/ODT).</param>
/// <param name="Bottom">Figure bottom edge in page space (points, y bottom-up); null for formats without page geometry (Word/ODT).</param>
/// <param name="Width">Figure width in page space (points); null for formats without page geometry (Word/ODT).</param>
/// <param name="Height">Figure height in page space (points); null for formats without page geometry (Word/ODT).</param>
/// <param name="WidthInSamples">Image width in pixels (samples).</param>
/// <param name="HeightInSamples">Image height in pixels (samples).</param>
/// <param name="ImageHash">SHA-256 hex of the figure's extractable bytes — dedup/cache key; null when unreadable.</param>
/// <param name="Caption">The caption line associated with the figure, or null when none was found — never invented.</param>
public sealed record FigureRef(
    int PageNumber,
    int FigureIndex,
    double? Left,
    double? Bottom,
    double? Width,
    double? Height,
    int WidthInSamples,
    int HeightInSamples,
    string? ImageHash,
    string? Caption);