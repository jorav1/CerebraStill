namespace CerebraStill.Services.Parsing;

/// <summary>
/// Native pixel dimensions and MIME type from image magic bytes (issue: Word and OpenDocument Import). Drawing
/// extents in OOXML/ODF are EMU/centimetres, not pixels, and the vision eligibility rule (≥ 64×64 samples) needs
/// real dimensions. PNG (IHDR), JPEG (SOF) and GIF (logical screen) only: EMF/WMF/BMP/TIFF return null — they are
/// not vision-model input, so figures using them are skipped rather than guessed (same policy as exotic PDF
/// filters). BCL only; no imaging libraries.
/// </summary>
internal static class ImageProbe
{
    internal sealed record Result(string MimeType, int WidthInSamples, int HeightInSamples);

    internal static Result? Probe(byte[] data)
    {
        if (data.Length < 10) return null;
        if (IsPng(data)) return ProbePng(data);
        if (IsGif(data)) return ProbeGif(data);
        if (IsJpeg(data)) return ProbeJpeg(data);
        return null;
    }

    private static bool IsPng(byte[] d) =>
        d.Length >= 24 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47 &&
        d[4] == 0x0D && d[5] == 0x0A && d[6] == 0x1A && d[7] == 0x0A &&
        d[12] == (byte)'I' && d[13] == (byte)'H' && d[14] == (byte)'D' && d[15] == (byte)'R';

    private static Result? ProbePng(byte[] d)
    {
        var width = ReadBigEndian32(d, 16);
        var height = ReadBigEndian32(d, 20);
        return width > 0 && height > 0 ? new Result("image/png", width, height) : null;
    }

    private static bool IsGif(byte[] d) =>
        d.Length >= 10 &&
        ((d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'8' &&
          (d[4] == (byte)'7' || d[4] == (byte)'9') && d[5] == (byte)'a'));

    private static Result? ProbeGif(byte[] d)
    {
        var width = d[6] | (d[7] << 8);
        var height = d[8] | (d[9] << 8);
        return width > 0 && height > 0 ? new Result("image/gif", width, height) : null;
    }

    private static bool IsJpeg(byte[] d) => d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8;

    /// <summary>
    /// Walks the JPEG marker segments looking for a Start-Of-Frame marker (C0–CF, excluding the JPEG-process
    /// DHT/JPG/DAC markers) and reads its big-endian dimensions. Header segments only — the scan stops at SOS.
    /// </summary>
    private static Result? ProbeJpeg(byte[] d)
    {
        var i = 2;
        while (i + 9 < d.Length)
        {
            if (d[i] != 0xFF) { i++; continue; } // filler bytes between segments
            var marker = d[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD9 || marker == 0xDA) break; // EOI or SOS without a SOF seen — malformed or progressive oddity

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                // Segment payload: precision (1 byte), height (2 BE), width (2 BE).
                var height = (d[i + 5] << 8) | d[i + 6];
                var width = (d[i + 7] << 8) | d[i + 8];
                return width > 0 && height > 0 ? new Result("image/jpeg", width, height) : null;
            }

            var length = (d[i + 2] << 8) | d[i + 3];
            if (length < 2) break; // malformed segment — never guess
            i += 2 + length;
        }
        return null;
    }

    private static int ReadBigEndian32(byte[] d, int offset) =>
        (d[offset] << 24) | (d[offset + 1] << 16) | (d[offset + 2] << 8) | d[offset + 3];
}