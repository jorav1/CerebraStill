using System.Globalization;
using System.Text;

namespace CerebraStill.Tests;

/// <summary>
/// Generates minimal, structurally valid PDF files for tests (no external dependency): catalog, page tree,
/// one content stream per page drawing its lines with the standard 14 Helvetica font, and — for figure tests
/// (issue: Figure Information Pipeline) — an optional image XObject placed at an absolute position.
/// </summary>
public sealed class TestPdfBuilder
{
    private readonly List<PageSpec> _pages = new();

    /// <summary>Adds a page whose text lines are drawn top-to-bottom.</summary>
    public TestPdfBuilder AddPage(params string[] lines)
    {
        _pages.Add(new PageSpec(lines, null));
        return this;
    }

    /// <summary>Adds a page with no text operations at all (scanned/image-like from the extractor's point of view).</summary>
    public TestPdfBuilder AddBlankPage() => AddPage();

    /// <summary>
    /// Adds a page whose text lines are drawn top-to-bottom plus one image XObject placed at an absolute
    /// position (PDF points, y bottom-up) — the figure fixture. <paramref name="isMask"/> produces an image
    /// mask (soft mask / stencil) instead of a content image.
    /// </summary>
    public TestPdfBuilder AddPageWithImage(string[] lines, double left, double bottom, double size, bool isMask = false)
    {
        _pages.Add(new PageSpec(lines, new ImageSpec(left, bottom, size, isMask)));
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

    /// <summary>A structurally valid PDF with zero pages — the "empty PDF" fixture.</summary>
    public static byte[] ZeroPagePdfBytes()
    {
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream, new ASCIIEncoding(), 1024, leaveOpen: true);
        writer.Write("%PDF-1.4\n");
        writer.Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        writer.Write("2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n");
        writer.Flush();
        var xrefOffset = stream.Length;
        writer.Write("xref\n0 3\n0000000000 65535 f \n0000000009 00000 n \n0000000056 00000 n \n");
        writer.Write($"trailer\n<< /Size 3 /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF");
        writer.Flush();
        return stream.ToArray();
    }

    private void Write(Stream stream)
    {
        using var writer = new StreamWriter(stream, new ASCIIEncoding(), 1024, leaveOpen: true);
        var offsets = new List<long>();

        void Obj(int number, string body)
        {
            offsets.Add(stream.Length);
            writer.Write($"{number} 0 obj\n{body}\nendobj\n");
            writer.Flush();
        }

        writer.Write("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");

        var kids = string.Join(" ", Enumerable.Range(0, _pages.Count).Select(i => $"{3 + 2 * i} 0 R"));
        Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {_pages.Count} >>");

        var fontNumber = 3 + 2 * _pages.Count;
        var needsImage = _pages.Any(p => p.Image is { IsMask: false });
        var needsMask = _pages.Any(p => p.Image is { IsMask: true });
        var imageNumber = needsImage ? fontNumber + 1 : (int?)null;
        var maskNumber = needsMask ? fontNumber + (needsImage ? 2 : 1) : (int?)null;

        for (var i = 0; i < _pages.Count; i++)
        {
            var pageNumber = 3 + 2 * i;
            var page = _pages[i];

            var resources = $"/Font << /F1 {fontNumber} 0 R >>";
            if (page.Image is { } image)
                resources += $" /XObject << /Im1 {(image.IsMask ? maskNumber : imageNumber)} 0 R >>";
            Obj(pageNumber, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << {resources} >> /Contents {pageNumber + 1} 0 R >>");

            var content = new StringBuilder("BT\n/F1 12 Tf\n72 720 Td\n");
            foreach (var line in page.Lines)
                content.Append($"({Escape(line)}) Tj\n0 -16 Td\n");
            content.Append("ET");
            if (page.Image is { } img)
                content.Append($"\nq\n{Num(img.Size)} 0 0 {Num(img.Size)} {Num(img.Left)} {Num(img.Bottom)} cm\n/Im1 Do\nQ");

            offsets.Add(stream.Length);
            writer.Write($"{pageNumber + 1} 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(content.ToString())} >>\nstream\n{content}\nendstream\nendobj\n");
            writer.Flush();
        }

        Obj(fontNumber, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        // The fixture image: 2x2, four ASCII-safe sample bytes (0x41-0x44) so the text writer round-trips
        // them exactly — no binary handling needed.
        if (imageNumber is int imgNum)
            WriteImageObject(writer, offsets, stream, imgNum, "<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 4 >>");
        if (maskNumber is int maskNum)
            WriteImageObject(writer, offsets, stream, maskNum, "<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ImageMask true /Decode [1 0] /BitsPerComponent 8 /Length 4 >>");

        var xrefOffset = stream.Length;
        writer.Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            writer.Write($"{offset:D10} 00000 n \n");
        writer.Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF");
        writer.Flush();
    }

    private static void WriteImageObject(StreamWriter writer, List<long> offsets, Stream stream, int number, string dictionary)
    {
        offsets.Add(stream.Length);
        writer.Write($"{number} 0 obj\n{dictionary}\nstream\nABCD\nendstream\nendobj\n");
        writer.Flush();
    }

    private static string Num(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    private sealed record PageSpec(string[] Lines, ImageSpec? Image);

    private sealed record ImageSpec(double Left, double Bottom, double Size, bool IsMask);
}