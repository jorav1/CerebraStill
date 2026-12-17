using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CerebraStill.Models;
using CerebraStill.Services.Common;
using CerebraStill.Services.Parsing.Abstractions;

namespace CerebraStill.Services.Parsing;

/// <summary>
/// OpenDocument text (.odt) extraction boundary (issue: Word and OpenDocument Import) — home-made and BCL-only:
/// an ODT is a ZIP whose <c>content.xml</c> follows the OASIS OpenDocument spec, and no open-source ODF reader
/// worth a dependency exists. Namespace-aware, deterministic, spec-driven. Like Word, ODF has no intrinsic pages
/// (pagination is a rendering concern), so the whole document becomes one logical page.
///
/// Included: <c>text:p</c>/<c>text:h</c> paragraphs, <c>text:span</c>/<c>text:a</c> runs, line breaks, tabs,
/// <c>text:s</c> spaces, tables (<c>table:table-row</c>/<c>table:table-cell</c>, including header-row and
/// row-group wrappers), lists (<c>text:list</c>/<c>text:list-item</c>, nested included), sections, and figures —
/// <c>draw:image</c> targets resolved against the <c>Pictures/</c> ZIP entries, each associated with its
/// paragraph for caption proximity. Captions use the shared <see cref="CaptionRules"/> keyword rule on the
/// adjacent block plus a bonus signal: a paragraph style name containing "Caption"/"Figure" (named styles keep
/// readable names such as LibreOffice's "Caption"; automatic styles are opaque — the keyword rule still applies).
///
/// Excluded (MVP, documented): <c>text:note</c> footnotes/endnotes, <c>draw:text-box</c> content, database
/// fields. Comments live outside content.xml and are never read. Repeated-row/column counts are merge layout
/// hints — a repeated (usually empty) cell's text is emitted once. Standalone frames outside any paragraph are
/// ignored: without an enclosing paragraph there is nothing to associate a caption with.
/// ODF has no standard password protection; anything unreadable is corrupt, never "protected".
/// </summary>
public sealed class OdtParser : IDocumentParser
{
    private static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    /// <inheritdoc/>
    public Document Parse(string documentPath, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!HasZipHeader(documentPath))
                throw new DocumentParseException(DocumentImportErrorKind.InvalidDocument,
                    "The file is not an OpenDocument (.odt) document.");

            using var archive = ZipFile.OpenRead(documentPath);
            var content = archive.GetEntry("content.xml")
                ?? throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument,
                    "The OpenDocument file has no content.xml — it is not a readable text document.");

            var blocks = new List<OfficeBlock>();
            var bodyText = LoadBodyText(content);
            if (bodyText is not null) AppendBlocks(blocks, bodyText, cancellationToken);

            var figures = CollectFigures(archive, blocks, cancellationToken);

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
                "The OpenDocument file could not be read: " + ex.Message, ex);
        }
    }

    /// <inheritdoc/>
    public FigureImage? ExtractFigureImage(string documentPath, int pageNumber, int figureIndex, CancellationToken cancellationToken = default)
    {
        // pageNumber is ignored: ODF documents have a single logical page. The figure order matches
        // CollectFigures exactly — same walk, same resolution filter.
        try
        {
            using var archive = ZipFile.OpenRead(documentPath);
            var content = archive.GetEntry("content.xml");
            if (content is null) return null;

            var blocks = new List<OfficeBlock>();
            var bodyText = LoadBodyText(content);
            if (bodyText is not null) AppendBlocks(blocks, bodyText, cancellationToken);

            foreach (var (_, entry) in EnumerateFigures(archive, blocks, cancellationToken).Skip(figureIndex).Take(1))
            {
                var bytes = ReadEntryBytes(entry);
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

    /// <summary>One flow block: a paragraph or a table. Paragraphs carry their style name and the hrefs of the
    /// images they contain, for caption proximity and figure association.</summary>
    private sealed record OfficeBlock(string Text, string? StyleName, List<string> FigureHrefs);

    private static XElement? LoadBodyText(ZipArchiveEntry content)
    {
        XDocument document;
        try
        {
            using var stream = content.Open();
            document = XDocument.Load(stream); // DTD processing prohibited by default — XXE-safe.
        }
        catch (XmlException ex)
        {
            throw new DocumentParseException(DocumentImportErrorKind.CorruptedDocument,
                "The OpenDocument content.xml could not be parsed: " + ex.Message, ex);
        }
        return document.Root?.Element(Office + "body")?.Element(Office + "text");
    }

    private static void AppendBlocks(List<OfficeBlock> blocks, XElement container, CancellationToken cancellationToken)
    {
        foreach (var child in container.Elements())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Name == Text + "p" || child.Name == Text + "h")
                blocks.Add(NewParagraphBlock(child));
            else if (child.Name == Text + "list")
                foreach (var item in child.Elements(Text + "list-item"))
                    AppendBlocks(blocks, item, cancellationToken); // nested lists and item paragraphs become blocks
            else if (child.Name == Table + "table")
                blocks.Add(new OfficeBlock(ExtractTableText(child), null, CollectFigureHrefs(child)));
            else if (child.Name == Text + "section")
                AppendBlocks(blocks, child, cancellationToken); // ODF sections wrap content without adding text
            // Everything else (standalone frames, bookmarks, metadata) carries no flow content.
        }
    }

    private static OfficeBlock NewParagraphBlock(XElement paragraph) =>
        new(ExtractParagraphText(paragraph), paragraph.Attribute(Text + "style-name")?.Value, CollectFigureHrefs(paragraph));

    /// <summary>
    /// Document-order text of one paragraph. Text nodes contribute as-is; <c>text:line-break</c> a newline,
    /// <c>text:tab</c> a tab, <c>text:s</c> its space count; everything else recurses (spans, links, runs).
    /// Footnote/endnote containers, text boxes and database fields are skipped subtrees.
    /// </summary>
    private static string ExtractParagraphText(XElement paragraph)
    {
        var text = new StringBuilder();
        void Walk(XElement element)
        {
            foreach (var node in element.Nodes())
            {
                if (node is XText literal)
                {
                    text.Append(literal.Value);
                    continue;
                }
                if (node is not XElement child) continue; // comments, processing instructions

                if (child.Name == Text + "line-break") text.Append('\n');
                else if (child.Name == Text + "tab") text.Append('\t');
                else if (child.Name == Text + "s")
                {
                    var count = child.Attribute(Text + "c")?.Value;
                    text.Append(new string(' ', int.TryParse(count, out var n) && n > 0 ? n : 1));
                }
                else if (child.Name == Text + "note") { /* footnotes/endnotes — excluded (MVP) */ }
                else if (child.Name == Draw + "text-box") { /* excluded (MVP) */ }
                else if (child.Name == Text + "database-display") { /* database field — excluded */ }
                else Walk(child);
            }
        }
        Walk(paragraph);
        return text.ToString();
    }

    /// <summary>Row-major table text: cells joined with spaces, rows with newlines. Nested tables flatten into
    /// their cell's text. Repeated-row/column counts are merge layout hints — text is emitted once per cell.</summary>
    private static string ExtractTableText(XElement table)
    {
        var rows = new List<string>();
        foreach (var row in TableRowElements(table))
        {
            var cells = new List<string>();
            foreach (var cell in row.Elements(Table + "table-cell"))
            {
                var cellText = string.Join(" ",
                    cell.Descendants(Text + "p")
                        .Select(ExtractParagraphText)
                        .Where(t => t.Length > 0));
                cells.Add(cellText);
            }
            rows.Add(string.Join(" ", cells));
        }
        return string.Join("\n", rows);
    }

    /// <summary>Rows of a table, including those wrapped in header-rows/row-group elements.</summary>
    private static IEnumerable<XElement> TableRowElements(XElement table)
    {
        foreach (var child in table.Elements())
        {
            if (child.Name == Table + "table-row") yield return child;
            else if (child.Name == Table + "table-header-rows" || child.Name == Table + "table-row-group")
                foreach (var row in child.Elements(Table + "table-row")) yield return row;
        }
    }

    /// <summary>Image hrefs in document order (draw:image/@xlink:href, typically "Pictures/…"). Externally
    /// referenced images (absolute/remote hrefs) contribute nothing resolvable and are filtered at lookup.</summary>
    private static List<string> CollectFigureHrefs(XElement element) =>
        element.Descendants(Draw + "image")
            .Select(image => image.Attribute(XLink + "href")?.Value)
            .Where(href => !string.IsNullOrEmpty(href))
            .Select(href => href!)
            .ToList();

    /// <summary>Picture entries in document order, with the block index each belongs to. Unresolvable hrefs are
    /// filtered out here so figure enumeration and <see cref="ExtractFigureImage"/> can never disagree.</summary>
    private static IEnumerable<(int BlockIndex, ZipArchiveEntry Entry)> EnumerateFigures(
        ZipArchive archive, IReadOnlyList<OfficeBlock> blocks, CancellationToken cancellationToken)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var href in blocks[i].FigureHrefs)
            {
                if (FindPictureEntry(archive, href) is { } entry)
                    yield return (i, entry);
            }
        }
    }

    private static List<FigureRef> CollectFigures(ZipArchive archive, IReadOnlyList<OfficeBlock> blocks, CancellationToken cancellationToken)
    {
        var figures = new List<FigureRef>();
        var figureIndex = 0;
        foreach (var (blockIndex, entry) in EnumerateFigures(archive, blocks, cancellationToken))
        {
            var bytes = ReadEntryBytes(entry);
            var probed = ImageProbe.Probe(bytes);
            figures.Add(new FigureRef(
                PageNumber: 1, // single logical page
                FigureIndex: figureIndex++,
                Left: null, Bottom: null, Width: null, Height: null, // ODF geometry is anchor/extent data the format does not tie to pages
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
            var isCaptionStyle = block.StyleName?.Contains("caption", StringComparison.OrdinalIgnoreCase) == true
                || block.StyleName?.Contains("figure", StringComparison.OrdinalIgnoreCase) == true;
            if (!CaptionRules.IsCaptionLine(block.Text) && !isCaptionStyle) return false;
            caption = CaptionRules.Clamp(block.Text.Trim());
            return true;
        }
    }

    /// <summary>Resolves an image href against the package: exact name first, then the leading "./" or "/"
    /// trimmed, then a suffix match for writers that prefix paths differently. Deterministic order.</summary>
    private static ZipArchiveEntry? FindPictureEntry(ZipArchive archive, string href)
    {
        var trimmed = href.TrimStart('/', '.');
        return archive.GetEntry(trimmed)
            ?? archive.GetEntry(href.TrimStart('/'))
            ?? archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(trimmed, StringComparison.Ordinal));
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static bool HasZipHeader(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[2];
            var read = 0;
            while (read < 2)
            {
                var got = stream.Read(header, read, 2 - read);
                if (got == 0) break;
                read += got;
            }
            return read == 2 && header[0] == 0x50 && header[1] == 0x4B; // "PK"
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}