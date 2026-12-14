using System.IO.Compression;
using System.Text;

namespace CerebraStill.Tests;

/// <summary>
/// Minimal image bytes for Office fixtures (issue: Word and OpenDocument Import). <see cref="Png"/> builds a
/// structurally valid grayscale PNG — real IHDR dimensions so <c>ImageProbe</c> reports honest sample sizes —
/// and <see cref="UnsupportedImage"/> builds EMF/WMF-like bytes that no vision model accepts, the skip case.
/// </summary>
public static class TestImageBytes
{
    public static byte[] Png(int width = 2, int height = 2)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        WriteBigEndian32(ihdr, 0, (uint)width);
        WriteBigEndian32(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 0; // grayscale
        ms.Write(Chunk("IHDR", ihdr));

        // One zlib stream with a single stored (uncompressed) deflate block: filter byte + samples per row.
        var raw = new byte[height * (1 + width)];
        var sample = 0;
        for (var row = 0; row < height; row++)
        {
            raw[row * (1 + width)] = 0; // no filtering
            for (var col = 0; col < width; col++) raw[row * (1 + width) + 1 + col] = (byte)(0x41 + sample++ % 26);
        }
        using var idat = new MemoryStream();
        idat.WriteByte(0x78); // zlib: deflate, 32K window
        idat.WriteByte(0x01);
        idat.WriteByte(0x01); // final block, stored
        WriteLittleEndian16(idat, (ushort)raw.Length);
        WriteLittleEndian16(idat, (ushort)~raw.Length);
        idat.Write(raw);
        WriteBigEndian32(idat, Adler32(raw));
        ms.Write(Chunk("IDAT", idat.ToArray()));

        ms.Write(Chunk("IEND", []));
        return ms.ToArray();
    }

    /// <summary>EMF-header-like bytes: not PNG/JPEG/GIF, so the probe returns null — the vision-skip fixture.</summary>
    public static byte[] UnsupportedImage() => [0x01, 0x00, 0x00, 0x00, 0x1C, 0x00, 0x00, 0x00, 0x00, 0x00];

    private static byte[] Chunk(string type, byte[] data)
    {
        using var ms = new MemoryStream();
        var lengthBuffer = new byte[4];
        WriteBigEndian32(lengthBuffer, 0, (uint)data.Length);
        ms.Write(lengthBuffer);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        ms.Write(typeBytes);
        ms.Write(data);
        var crcSeed = new byte[4 + data.Length];
        typeBytes.CopyTo(crcSeed, 0);
        data.CopyTo(crcSeed, 4);
        var crcBuffer = new byte[4];
        WriteBigEndian32(crcBuffer, 0, Crc32(crcSeed));
        ms.Write(crcBuffer);
        return ms.ToArray();
    }

    private static void WriteBigEndian32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteBigEndian32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteLittleEndian16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)value);
        stream.WriteByte((byte)(value >> 8));
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }

    private static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (var x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }
}

/// <summary>
/// Generates minimal, structurally valid .docx packages for tests (issue: Word and OpenDocument Import) —
/// the <see cref="TestPdfBuilder"/> philosophy applied to OOXML: [Content_Types].xml, package relationships,
/// word/document.xml and optional word/media image parts, zipped with the BCL only. Body fragments are added
/// in document order; <see cref="Raw"/> exists for the exotic cases (drawings, tracked changes, text boxes).
/// </summary>
public sealed class TestDocxBuilder
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private const string Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";

    private readonly List<string> _body = [];
    private readonly List<Media> _media = [];
    private readonly List<(string Id, string Target)> _relationships = [];

    /// <summary>Adds a plain paragraph, optionally carrying a paragraph style id (the caption bonus signal).</summary>
    public TestDocxBuilder Paragraph(string text, string? styleId = null)
    {
        var style = styleId is null ? "" : $"<w:pPr><w:pStyle w:val=\"{styleId}\"/></w:pPr>";
        _body.Add($"<w:p>{style}<w:r><w:t xml:space=\"preserve\">{Escape(text)}</w:t></w:r></w:p>");
        return this;
    }

    /// <summary>Adds a row-major table: each row's cells become <c>w:tc</c> with one paragraph each.</summary>
    public TestDocxBuilder Table(params string[][] rows)
    {
        var table = new StringBuilder("<w:tbl>");
        foreach (var row in rows)
        {
            table.Append("<w:tr>");
            foreach (var cell in row)
                table.Append($"<w:tc><w:p><w:r><w:t xml:space=\"preserve\">{Escape(cell)}</w:t></w:r></w:p></w:tc>");
            table.Append("</w:tr>");
        }
        table.Append("</w:tbl>");
        _body.Add(table.ToString());
        return this;
    }
    /// <summary>Registers an image part and its relationship without adding a paragraph — returns the
    /// relationship id so exotic placements (legacy VML) can reference it via <see cref="Raw"/>.</summary>
    public string RegisterImage(byte[] bytes, string extension = "png")
    {
        var entryName = $"media/image{_media.Count + 1}.{extension}";
        var relationshipId = $"rId{_relationships.Count + 2}"; // rId1 is the package → officeDocument relationship
        _media.Add(new Media(entryName, extension, bytes));
        _relationships.Add((relationshipId, entryName));
        return relationshipId;
    }

    /// <summary>Adds a paragraph with an inline DrawingML picture referencing embedded bytes; the media part,
    /// its relationship and the content-type default are registered automatically.</summary>
    public TestDocxBuilder Image(byte[] bytes, string extension = "png")
    {
        _body.Add(ImageDrawingParagraph(RegisterImage(bytes, extension)));
        return this;
    }

    /// <summary>Adds a raw body fragment — for drawings, tracked changes, text boxes, lists, anything the
    /// convenience methods do not cover. The caller owns namespace prefixes (w/r/a/wp/pic are on the root).</summary>
    public TestDocxBuilder Raw(string xml)
    {
        _body.Add(xml);
        return this;
    }

    public void WriteTo(string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        Write(stream);
    }

    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        Write(stream);
        return stream.ToArray();
    }

    private void Write(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        WriteText(archive, "[Content_Types].xml", BuildContentTypes());
        WriteText(archive, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            $"<Relationship Id=\"rId1\" Type=\"{R}/officeDocument\" Target=\"word/document.xml\"/>" +
            "</Relationships>");

        if (_relationships.Count > 0)
        {
            var rels = new StringBuilder("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            foreach (var (id, target) in _relationships)
                rels.Append($"<Relationship Id=\"{id}\" Type=\"{R}/image\" Target=\"{target}\"/>");
            rels.Append("</Relationships>");
            WriteText(archive, "word/_rels/document.xml.rels", rels.ToString());
        }

        WriteText(archive, "word/document.xml",
            $"<w:document xmlns:w=\"{W}\" xmlns:r=\"{R}\" xmlns:a=\"{A}\" xmlns:wp=\"{Wp}\" xmlns:pic=\"{Pic}\">" +
            $"<w:body>{string.Concat(_body)}</w:body></w:document>");

        foreach (var media in _media)
            WriteBytes(archive, "word/" + media.EntryName, media.Bytes);
    }

    private string BuildContentTypes()
    {
        var types = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        foreach (var extension in _media.Select(m => m.Extension).Distinct(StringComparer.OrdinalIgnoreCase))
            types.Append($"<Default Extension=\"{extension}\" ContentType=\"{ContentTypeFor(extension)}\"/>");
        types.Append("<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
        return types.ToString();
    }

    private static string ImageDrawingParagraph(string relationshipId) =>
        "<w:p><w:r><w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\">" +
        "<wp:extent cx=\"182880\" cy=\"182880\"/><wp:docPr id=\"1\" name=\"Picture 1\"/>" +
        $"<a:graphic><a:graphicData uri=\"{Pic}\"><pic:pic>" +
        "<pic:nvPicPr><pic:cNvPr id=\"1\" name=\"image\"/><pic:cNvPicPr/></pic:nvPicPr>" +
        $"<pic:blipFill><a:blip r:embed=\"{relationshipId}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
        "<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"182880\" cy=\"182880\"/></a:xfrm>" +
        "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr>" +
        "</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>";

    private static string ContentTypeFor(string extension) => extension.ToLowerInvariant() switch
    {
        "png" => "image/png",
        "jpg" or "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "emf" => "image/x-emf",
        "wmf" => "image/x-wmf",
        "bmp" => "image/bmp",
        "tif" or "tiff" => "image/tiff",
        _ => "application/octet-stream",
    };

    private static void WriteText(ZipArchive archive, string name, string content) =>
        WriteBytes(archive, name, Encoding.UTF8.GetBytes(content));

    private static void WriteBytes(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private sealed record Media(string EntryName, string Extension, byte[] Bytes);
}

/// <summary>
/// Generates minimal, structurally valid .odt packages for tests (issue: Word and OpenDocument Import) —
/// mimetype, META-INF/manifest.xml, content.xml and optional Pictures entries, zipped with the BCL only.
/// Body fragments are added in document order; <see cref="Raw"/> exists for the exotic cases (notes, text
/// boxes, unresolved image references).
/// </summary>
public sealed class TestOdtBuilder
{
    private const string Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private const string Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private const string TableNs = "urn:oasis:names:tc:opendocument:xmlns:table:1.0"; // not "Table" — the method name is taken
    private const string Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private const string XLink = "http://www.w3.org/1999/xlink";

    private readonly List<string> _body = [];
    private readonly List<(string Name, byte[] Bytes)> _pictures = [];

    public TestOdtBuilder Paragraph(string text, string? styleName = null)
    {
        _body.Add($"<text:p{Style(styleName)}>{Escape(text)}</text:p>");
        return this;
    }

    public TestOdtBuilder Heading(string text, string? styleName = null)
    {
        _body.Add($"<text:h text:outline-level=\"1\"{Style(styleName)}>{Escape(text)}</text:h>");
        return this;
    }

    /// <summary>Adds a simple list: one <c>text:list-item</c> per item, each holding one paragraph.</summary>
    public TestOdtBuilder List(params string[] items)
    {
        var list = new StringBuilder("<text:list>");
        foreach (var item in items)
            list.Append($"<text:list-item><text:p>{Escape(item)}</text:p></text:list-item>");
        list.Append("</text:list>");
        _body.Add(list.ToString());
        return this;
    }

    /// <summary>Adds a row-major table: each row's cells become <c>table:table-cell</c> with one paragraph each.</summary>
    public TestOdtBuilder Table(params string[][] rows)
    {
        var table = new StringBuilder("<table:table>");
        foreach (var row in rows)
        {
            table.Append("<table:table-row>");
            foreach (var cell in row)
                table.Append($"<table:table-cell><text:p>{Escape(cell)}</text:p></table:table-cell>");
            table.Append("</table:table-row>");
        }
        table.Append("</table:table>");
        _body.Add(table.ToString());
        return this;
    }

    /// <summary>Registers a Pictures entry and adds a paragraph whose draw:frame references it.</summary>
    public TestOdtBuilder Image(string pictureName, byte[] bytes)
    {
        _pictures.Add((pictureName, bytes));
        _body.Add(
            $"<text:p><draw:frame draw:name=\"Image{_pictures.Count}\">" +
            $"<draw:image xlink:href=\"Pictures/{pictureName}\" xlink:type=\"simple\" xlink:show=\"embed\" xlink:actuate=\"onLoad\"/>" +
            "</draw:frame></text:p>");
        return this;
    }

    /// <summary>Adds a raw body fragment — for notes, text boxes, unresolved references, anything the
    /// convenience methods do not cover. The caller owns namespace prefixes.</summary>
    public TestOdtBuilder Raw(string xml)
    {
        _body.Add(xml);
        return this;
    }

    public void WriteTo(string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        Write(stream);
    }

    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        Write(stream);
        return stream.ToArray();
    }

    private void Write(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        // The ODF mimetype must be the first entry, stored uncompressed (spec requirement; the parser ignores it).
        var mimetype = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
        using (var mimetypeStream = mimetype.Open())
            mimetypeStream.Write(Encoding.ASCII.GetBytes("application/vnd.oasis.opendocument.text"));

        WriteText(archive, "META-INF/manifest.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\">" +
            "<manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"application/vnd.oasis.opendocument.text\"/>" +
            "<manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/>" +
            "</manifest:manifest>");

        WriteText(archive, "content.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            $"<office:document xmlns:office=\"{Office}\" xmlns:text=\"{Text}\" xmlns:table=\"{TableNs}\" xmlns:draw=\"{Draw}\" xmlns:xlink=\"{XLink}\" office:version=\"1.2\">" +
            $"<office:body><office:text>{string.Concat(_body)}</office:text></office:body></office:document>");

        foreach (var (name, bytes) in _pictures)
            WriteBytes(archive, "Pictures/" + name, bytes);
    }

    private static string Style(string? styleName) =>
        styleName is null ? "" : $" text:style-name=\"{styleName}\"";

    private static void WriteText(ZipArchive archive, string name, string content) =>
        WriteBytes(archive, name, Encoding.UTF8.GetBytes(content));

    private static void WriteBytes(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}