using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CerebraStill.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Fonts;

namespace CerebraStill.Services;

/// <summary>
/// PdfPig-backed <see cref="IDocumentParser"/> — the only place in the codebase allowed to reference UglyToad.PdfPig
/// (issue: the parser must stay replaceable). Library exceptions are mapped to <see cref="DocumentParseException"/> here
/// so nothing below this class ever names the PDF library.
/// </summary>
public sealed class PdfPigParser : IDocumentParser
{
    /// <summary>A word joins the current line when its baseline is within this fraction of the median word height; otherwise it starts a new line.</summary>
    private const double LineToleranceHeightFactor = 0.6;

    /// <summary>Issue: Figure Information Pipeline — a caption may sit at most this many median line heights away from the image (above or below).</summary>
    private const double CaptionGapFactor = 2.0;



    /// <inheritdoc/>
    public Document Parse(string pdfPath, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = PdfDocument.Open(pdfPath);

            var pages = new List<DocumentPage>(document.NumberOfPages);
            for (var pageNumber = 1; pageNumber <= document.NumberOfPages; pageNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = document.GetPage(pageNumber);
                var words = page.GetWords().ToList();
                var lines = ClusterLines(words);
                pages.Add(new DocumentPage(pageNumber, string.Join("\n", lines.Select(line => line.Text)))
                {
                    Figures = ExtractPageFigures(page, words, lines, pageNumber),
                });
            }

            return new Document(pages);
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new DocumentParseException(DocumentImportErrorKind.PasswordProtected, "The PDF is password-protected. Decryption is not supported.", ex);
        }
        catch (UglyToad.PdfPig.Core.PdfDocumentFormatException ex) // fully qualified: the name also exists in UglyToad.PdfPig.Exceptions
        {
            // A file that starts with %PDF but fails to parse is damaged; anything else was never a PDF.
            var kind = HasPdfHeader(pdfPath) ? DocumentImportErrorKind.CorruptedDocument : DocumentImportErrorKind.InvalidDocument;
            throw new DocumentParseException(kind, "The PDF could not be parsed: " + ex.Message, ex);
        }
        catch (CorruptCompressedDataException ex)
        {
            throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument, "The PDF is corrupted: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// PdfPig's <c>Page.Text</c> flattens every character into content order with no line breaks, which would make
    /// line-based normalization (hyphenated breaks, broken line endings, repeated headers/footers) impossible.
    /// Rebuild visual lines by clustering words on their baseline Y: reading order is top-to-bottom, left-to-right.
    /// Each line also carries its x-range — figure caption association (issue: Figure Information Pipeline) needs it.
    /// </summary>
    internal static List<ExtractedLine> ClusterLines(IReadOnlyList<Word> words)
    {
        if (words.Count == 0) return [];

        var heights = words.Select(w => w.BoundingBox.Height).OrderBy(h => h).ToList();
        var tolerance = heights[heights.Count / 2] * LineToleranceHeightFactor;

        var clusters = new List<(double Baseline, List<Word> Words)>();
        var lineBaseline = double.NaN;
        foreach (var word in words.OrderByDescending(w => BaselineY(w)))
        {
            var baseline = BaselineY(word);
            if (clusters.Count == 0 || Math.Abs(baseline - lineBaseline) > tolerance)
            {
                clusters.Add((baseline, []));
                lineBaseline = baseline;
            }

            clusters[^1].Words.Add(word);
        }

        return clusters.Select(cluster =>
        {
            var ordered = cluster.Words.OrderBy(w => w.BoundingBox.Left).ToList();
            return new ExtractedLine(
                cluster.Baseline,
                ordered[0].BoundingBox.Left,
                ordered[^1].BoundingBox.Right,
                string.Join(" ", ordered.Select(w => w.Text)));
        }).ToList();
    }

    /// <summary>
    /// The page's content images with their captions (issue: Figure Information Pipeline). Image masks
    /// (soft masks / stencils) are rendering artifacts, never content, and are skipped. The image bytes are
    /// not carried — only a hash key; pixels are re-extracted from the source file on demand.
    /// </summary>
    internal static List<FigureRef> ExtractPageFigures(Page page, IReadOnlyList<Word> words, List<ExtractedLine> lines, int pageNumber)
    {
        var figures = new List<FigureRef>();
        if (page.NumberOfImages == 0) return figures;

        var heights = words.Select(w => w.BoundingBox.Height).OrderBy(h => h).ToList();
        var medianHeight = heights.Count == 0 ? 0 : heights[heights.Count / 2];

        var index = 0;
        foreach (var image in page.GetImages())
        {
            if (image.IsImageMask) continue;

            var bounds = image.BoundingBox; // Bounds is obsolete in PdfPig 0.1.15.
            figures.Add(new FigureRef(
                pageNumber,
                index++,
                bounds.Left,
                bounds.Bottom,
                bounds.Width,
                bounds.Height,
                image.WidthInSamples,
                image.HeightInSamples,
                HashImageBytes(image),
                FindCaption(lines, bounds.Left, bounds.Bottom, bounds.Width, bounds.Height, medianHeight)));
        }

        return figures;
    }

    /// <summary>
    /// The caption rule (issue: Figure Information Pipeline): a line starting with a caption keyword
    /// ("Figure 3:", "Fig. 2.", "Diagram —", …) whose baseline lies within <see cref="CaptionGapFactor"/>
    /// median line heights of the image's vertical span, and whose x-range overlaps the image's x-range —
    /// the overlap check is what keeps a two-column layout from pairing column 1's text with column 2's image.
    /// The nearest match wins; ties keep document order. No match → null: an uncaptioned figure is normal,
    /// and a wrong caption would be worse than none.
    /// </summary>
    internal static string? FindCaption(List<ExtractedLine> lines, double left, double bottom, double width, double height, double medianHeight)
    {
        if (lines.Count == 0 || medianHeight <= 0) return null;

        var gap = medianHeight * CaptionGapFactor;
        ExtractedLine? best = null;
        var bestDistance = double.MaxValue;

        foreach (var line in lines)
        {
            if (!CaptionRules.IsCaptionLine(line.Text)) continue;

            var distance = line.Baseline < bottom
                ? bottom - line.Baseline
                : line.Baseline > bottom + height
                    ? line.Baseline - (bottom + height)
                    : 0; // the baseline falls inside the image's span — the closest possible match
            if (distance > gap) continue;

            var overlap = Math.Min(line.Right, left + width) - Math.Max(line.Left, left);
            if (overlap <= 0) continue;

            if (distance < bestDistance)
            {
                best = line;
                bestDistance = distance;
            }
        }

        if (best is null) return null;

        var caption = best.Text.Trim();
        return CaptionRules.Clamp(caption);
    }

    /// <summary>
    /// Deterministic dedup key for the figure's pixels: SHA-256 of the extractable bytes (PNG when PdfPig
    /// can produce one, otherwise the raw encoded stream). Null only for an image whose bytes cannot be read —
    /// untrusted image data must never fail the import.
    /// </summary>
    private static string? HashImageBytes(IPdfImage image)
    {
        try
        {
            if (image.TryGetPng(out var png) && png.Length > 0)
                return Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();

            var raw = image.RawBytes;
            return raw.IsEmpty ? null : Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        }
        catch (Exception)
        {
            return null; // damaged image: keep the figure row, skip the hash.
        }
    }

    /// <summary>One visual line rebuilt from clustered words: baseline Y (PDF space, y bottom-up), x-range, joined text.</summary>
    internal sealed record ExtractedLine(double Baseline, double Left, double Right, string Text);
    private static double BaselineY(Word word) =>
        word.Letters.Count > 0 ? word.Letters[0].StartBaseLine.Y : word.BoundingBox.Bottom;

    /// <inheritdoc/>
    public FigureImage? ExtractFigureImage(string pdfPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = PdfDocument.Open(pdfPath);
            var page = document.GetPage(pageNumber);

            var index = 0;
            foreach (var image in page.GetImages())
            {
                if (image.IsImageMask)
                    continue; // masks are stencil shapes, not figures — same rule as FigureRef enumeration.

                if (index++ != figureIndex)
                    continue;

                if (image.TryGetPng(out var png) && png.Length > 0)
                    return new FigureImage("image/png", png);

                // DCTDecode images carry their JPEG stream as raw bytes: detect by the JPEG magic, not the filter name.
                var raw = image.RawBytes;
                if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xD8)
                    return new FigureImage("image/jpeg", raw.ToArray());

                return null; // JPX/CCITT/exotic: no displayable form cheaply available — skip, never guess.
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A damaged page or image yields no bytes; the caller skips the figure.
            return null;
        }
    }

    private static bool HasPdfHeader(string pdfPath)
    {
        try
        {
            var header = new byte[4];
            using var stream = File.OpenRead(pdfPath);
            return stream.Read(header) == 4 && header.SequenceEqual("%PDF"u8);
        }
        catch (IOException)
        {
            return false;
        }
    }
}