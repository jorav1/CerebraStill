using System.Text;
using CerebraStill.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using CerebraStill.Services.Common;
using CerebraStill.Services.Parsing.Abstractions;

namespace CerebraStill.Services.Parsing;

/// <summary>
/// Word (.docx) text-extraction boundary (issue: Word and OpenDocument Import) — the only file allowed to
/// reference the OpenXML SDK. Word documents have no intrinsic pages (pagination is a rendering concern), so the
/// whole document becomes one logical page: deterministic, honest about the format, zero pipeline changes.
///
/// Included: paragraphs, headings, table cell text (row-major), list items (markers are auto-numbering, not
/// stored text), hyperlink text, line breaks, tabs, content controls (accepted view), and figures — embedded
/// images via DrawingML (a:blip) or legacy VML (v:imagedata), each associated with its paragraph for caption
/// proximity. Captions use the shared <see cref="CaptionRules"/> keyword rule on the adjacent block plus a
/// docx bonus signal: a paragraph style id containing "Caption"/"Figure" (built-in styles carry their display
/// name as styleId, so the styles part is not loaded).
///
/// Excluded (MVP, documented): headers/footers, footnotes/endnotes, comments (separate parts, never walked);
/// text boxes and mc:Fallback duplicates (positionally ambiguous / duplicated content). Tracked changes follow
/// the accept-changes view: w:delText is skipped, inserted runs are included naturally. Field codes (w:instrText)
/// are never content.
/// </summary>
public sealed class DocxParser : IDocumentParser
{
    private const string WNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string RNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>Element subtrees whose content is excluded: text boxes (ambiguous position) and the Fallback
    /// branch of mc:AlternateContent (a duplicate of the Choice branch).</summary>
    private static readonly HashSet<string> SkippedSubtrees = new(StringComparer.Ordinal) { "txbxContent", "Fallback" };

    /// <inheritdoc/>
    public Document Parse(string documentPath, CancellationToken cancellationToken = default)
    {
        try
        {
            // An encrypted .docx (Agile encryption) is an OLE compound file, not a ZIP; a legacy .doc is one too.
            // Either way the content is unreachable — report it as protected rather than "corrupt".
            if (HasCompoundFileHeader(documentPath))
                throw new DocumentParseException(DocumentImportErrorKind.PasswordProtected,
                    "The Word document appears to be encrypted (or is a legacy .doc) — encrypted Office documents are not supported.");

            if (!HasZipHeader(documentPath))
                throw new DocumentParseException(DocumentImportErrorKind.InvalidDocument,
                    "The file is not a Word (.docx) document.");

            using var wordDocument = WordprocessingDocument.Open(documentPath, false);
            var mainPart = wordDocument.MainDocumentPart
                ?? throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument,
                    "The Word document has no main document part.");
            if (mainPart.Document?.Body is not { } body)
                throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument,
                    "The Word document has no document body.");

            var blocks = new List<OfficeBlock>();
            AppendBlocks(blocks, body, cancellationToken);

            var figures = CollectFigures(mainPart, blocks, cancellationToken);

            // A document with no content at all yields zero pages → the import service reports EmptyDocument.
            if (blocks.Count == 0 && figures.Count == 0)
                return new Document([]);

            var text = string.Join("\n", blocks.Select(b => b.Text));
            return new Document([new DocumentPage(1, text) { Figures = figures }]);
        }
        catch (DocumentParseException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument,
                "The Word document could not be read: " + ex.Message, ex);
        }
    }

    /// <inheritdoc/>
    public FigureImage? ExtractFigureImage(string documentPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default)
    {
        // pageNumber is ignored: Word documents have a single logical page. The figure order matches
        // CollectFigures exactly — same walk, same skip rules, same resolution filter.
        try
        {
            using var wordDocument = WordprocessingDocument.Open(documentPath, false);
            var mainPart = wordDocument.MainDocumentPart;
            if (mainPart?.Document?.Body is not { } body) return null;

            var blocks = new List<OfficeBlock>();
            AppendBlocks(blocks, body, cancellationToken);

            foreach (var (_, part) in EnumerateFigures(mainPart, blocks, cancellationToken).Skip(figureIndex).Take(1))
            {
                var bytes = ReadPartBytes(part);
                var probed = ImageProbe.Probe(bytes);
                return probed is null ? null : new FigureImage(probed.MimeType, bytes); // EMF/WMF/BMP/TIFF: skip, never guess.
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // damaged document: the caller skips the figure (same policy as PdfPigParser).
        }
    }

    /// <summary>One flow block: a paragraph or a table. Paragraphs carry their style id and the relationship ids
    /// of the embedded images they contain, for caption proximity and figure association.</summary>
    private sealed record OfficeBlock(string Text, string? StyleId, List<string> FigureRels);

    private static void AppendBlocks(List<OfficeBlock> blocks, OpenXmlElement container, CancellationToken cancellationToken)
    {
        foreach (var element in container.ChildElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (element.LocalName)
            {
                case "p":
                    blocks.Add(new OfficeBlock(ExtractParagraphText(element), GetParagraphStyleId(element), CollectFigureRelationshipIds(element)));
                    break;
                case "tbl":
                    blocks.Add(new OfficeBlock(ExtractTableText(element), null, []));
                    break;
                case "sdt": // content control: the content lives in w:sdtContent
                    foreach (var content in element.ChildElements.Where(e => e.LocalName == "sdtContent"))
                        AppendBlocks(blocks, content, cancellationToken);
                    break;
                default:
                    break; // sectPr, bookmarks — no content
            }
        }
    }

    /// <summary>
    /// Document-order text of one paragraph. w:t contributes text, w:br/w:cr a newline, w:tab a tab; everything
    /// else recurses (runs, hyperlinks, inserted runs, smart tags). Skipped subtrees contribute nothing; w:delText
    /// and w:instrText hold their text as character data with no child elements, so the recursion drops them —
    /// the accept-changes view falls out of the walk instead of needing special cases.
    /// </summary>
    private static string ExtractParagraphText(OpenXmlElement paragraph)
    {
        var text = new StringBuilder();
        void Walk(OpenXmlElement element)
        {
            foreach (var child in element.ChildElements)
            {
                switch (child.LocalName)
                {
                    case "t":
                        text.Append(child.InnerText);
                        break;
                    case "tab":
                        text.Append('\t');
                        break;
                    case "br":
                    case "cr":
                        text.Append('\n');
                        break;
                    case "instrText":
                        break; // field code — not content
                    default:
                        if (!SkippedSubtrees.Contains(child.LocalName)) Walk(child);
                        break;
                }
            }
        }
        Walk(paragraph);
        return text.ToString();
    }

    /// <summary>Row-major table text: cells joined with spaces, rows with newlines. Nested tables flatten into
    /// their cell's text (MVP simplification — they are rare and row-major flattening keeps the content).</summary>
    private static string ExtractTableText(OpenXmlElement table)
    {
        var rows = new List<string>();
        foreach (var row in table.ChildElements.Where(e => e.LocalName == "tr"))
        {
            var cells = new List<string>();
            foreach (var cell in row.ChildElements.Where(e => e.LocalName == "tc"))
            {
                var cellText = string.Join(" ",
                    cell.Descendants().Where(e => e.LocalName == "p")
                        .Select(ExtractParagraphText)
                        .Where(t => t.Length > 0));
                cells.Add(cellText);
            }
            rows.Add(string.Join(" ", cells));
        }
        return string.Join("\n", rows);
    }

    /// <summary>
    /// SDK 3.x reads attributes through the attribute list: <c>GetAttribute</c> throws KeyNotFoundException when
    /// the attribute is missing and <c>OpenXmlAttribute</c> is a struct, so "absent" maps cleanly to null here.
    /// </summary>
    private static string? GetAttributeValue(OpenXmlElement element, string localName, string namespaceUri) =>
        element.GetAttributes().FirstOrDefault(a => a.LocalName == localName && a.NamespaceUri == namespaceUri).Value;

    private static string? GetParagraphStyleId(OpenXmlElement paragraph)
    {
        foreach (var paragraphProperties in paragraph.ChildElements.Where(e => e.LocalName == "pPr"))
            foreach (var style in paragraphProperties.ChildElements.Where(e => e.LocalName == "pStyle"))
            {
                var styleId = GetAttributeValue(style, "val", WNamespace);
                return string.IsNullOrEmpty(styleId) ? null : styleId;
            }
        return null;
    }

    /// <summary>Relationship ids of embedded images in a paragraph, in document order: DrawingML blips
    /// (a:blip/@r:embed) and legacy VML images (v:imagedata/@r:id). Externally linked images (r:link without an
    /// embedded part) contribute nothing here and are filtered at resolution.</summary>
    private static List<string> CollectFigureRelationshipIds(OpenXmlElement paragraph)
    {
        var relationshipIds = new List<string>();
        void Walk(OpenXmlElement element)
        {
            foreach (var child in element.ChildElements)
            {
                switch (child.LocalName)
                {
                    case "blip":
                        var embed = GetAttributeValue(child, "embed", RNamespace);
                        if (!string.IsNullOrEmpty(embed)) relationshipIds.Add(embed);
                        break;
                    case "imagedata":
                        var id = GetAttributeValue(child, "id", RNamespace);
                        if (!string.IsNullOrEmpty(id)) relationshipIds.Add(id);
                        break;
                    default:
                        if (!SkippedSubtrees.Contains(child.LocalName)) Walk(child);
                        break;
                }
            }
        }
        Walk(paragraph);
        return relationshipIds;
    }

    /// <summary>Embedded image parts in document order, with the block index each belongs to. Unresolvable
    /// relationship ids (missing parts, external links) are filtered out here so figure enumeration and
    /// <see cref="ExtractFigureImage"/> can never disagree.</summary>
    private static IEnumerable<(int BlockIndex, ImagePart Part)> EnumerateFigures(
        MainDocumentPart mainPart, IReadOnlyList<OfficeBlock> blocks, CancellationToken cancellationToken)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var relationshipId in blocks[i].FigureRels)
            {
                if (TryResolveImagePart(mainPart, relationshipId, out var part))
                    yield return (i, part);
            }
        }
    }

    private static List<FigureRef> CollectFigures(MainDocumentPart mainPart, IReadOnlyList<OfficeBlock> blocks, CancellationToken cancellationToken)
    {
        var figures = new List<FigureRef>();
        var figureIndex = 0;
        foreach (var (blockIndex, part) in EnumerateFigures(mainPart, blocks, cancellationToken))
        {
            var bytes = ReadPartBytes(part);
            var probed = ImageProbe.Probe(bytes);
            figures.Add(new FigureRef(
                PageNumber: 1, // single logical page
                FigureIndex: figureIndex++,
                Left: null, Bottom: null, Width: null, Height: null, // Word geometry is EMU in page space the format does not define
                WidthInSamples: probed?.WidthInSamples ?? 0, // undeterminable dimensions stay 0 — vision eligibility excludes them, never guessed
                HeightInSamples: probed?.HeightInSamples ?? 0,
                ImageHash: Hashing.Sha256Hex(bytes),
                Caption: FindCaption(blocks, blockIndex)));
        }
        return figures;
    }

    /// <summary>Caption rule for Office formats: the block immediately after the figure (caption below — the
    /// common convention) or immediately before it, when it starts with a caption keyword or carries a caption
    /// style. A wrong caption is worse than none; "no caption" stays a valid outcome.</summary>
    private static string? FindCaption(IReadOnlyList<OfficeBlock> blocks, int figureBlockIndex)
    {
        if (figureBlockIndex + 1 < blocks.Count && TryCaption(blocks[figureBlockIndex + 1], out var below)) return below;
        if (figureBlockIndex - 1 >= 0 && TryCaption(blocks[figureBlockIndex - 1], out var above)) return above;
        return null;

        static bool TryCaption(OfficeBlock block, out string caption)
        {
            caption = "";
            if (string.IsNullOrWhiteSpace(block.Text)) return false;
            var isCaptionStyle = block.StyleId?.Contains("caption", StringComparison.OrdinalIgnoreCase) == true
                || block.StyleId?.Contains("figure", StringComparison.OrdinalIgnoreCase) == true;
            if (!CaptionRules.IsCaptionLine(block.Text) && !isCaptionStyle) return false;
            caption = CaptionRules.Clamp(block.Text.Trim());
            return true;
        }
    }

    private static bool TryResolveImagePart(MainDocumentPart mainPart, string relationshipId, out ImagePart part)
    {
        part = null!;
        try
        {
            if (mainPart.GetPartById(relationshipId) is ImagePart imagePart)
            {
                part = imagePart;
                return true;
            }
        }
        catch (Exception)
        {
            // Missing or external relationship — not embedded content, skip.
        }
        return false;
    }

    private static byte[] ReadPartBytes(ImagePart part)
    {
        using var stream = part.GetStream();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static bool HasZipHeader(string path)
    {
        var header = ReadHeader(path, 2);
        return header.Length == 2 && header[0] == 0x50 && header[1] == 0x4B; // "PK"
    }

    private static bool HasCompoundFileHeader(string path)
    {
        var header = ReadHeader(path, 8);
        return header.Length == 8 && header.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
    }

    private static byte[] ReadHeader(string path, int length)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[length];
            var read = 0;
            while (read < length)
            {
                var got = stream.Read(header, read, length - read);
                if (got == 0) break;
                read += got;
            }
            return header.AsSpan(0, read).ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }
}