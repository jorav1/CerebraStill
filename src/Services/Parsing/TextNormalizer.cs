

namespace CerebraStill.Services.Parsing;

/// <summary>
/// Deterministic normalization of raw PDF text (issue: Normalization). String surgery only — no semantics,
/// no summarization, no LLM. Rules: whitespace collapse, hyphenated line-break rejoining, conservative
/// broken-line merging, exact-match repeated header/footer stripping, empty-page flagging.
/// </summary>
public static class TextNormalizer
{
    private static readonly char[] SentenceEnders = ['.', '!', '?', ':', ';'];

    /// <summary>Normalizes one page's raw text: collapses whitespace, rejoins hyphenated breaks, merges broken line endings conservatively.</summary>
    public static string NormalizePageText(string rawText)
    {
        var lines = CleanLines(rawText);
        var merged = new List<string>(lines.Count);

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (merged.Count > 0)
            {
                var previous = merged[^1];

                // Hyphenated line break: "infor-" + "mation" → "information" (only when the continuation is lowercase).
                if (previous.EndsWith('-') && IsLowercaseStart(line))
                {
                    merged[^1] = previous[..^1] + line;
                    continue;
                }

                // Broken line ending: join a line that does not end in sentence punctuation with a lowercase continuation.
                if (!EndsSentence(previous) && IsLowercaseStart(line))
                {
                    merged[^1] = previous + " " + line;
                    continue;
                }
            }

            merged.Add(line);
        }

        return string.Join('\n', merged);
    }

    /// <summary>
    /// Normalizes every page and strips repeated headers/footers: a first/last line is removed only when the
    /// exact same text (after per-page normalization) appears on a clear majority of pages (minority pages keep it
    /// when stripping would empty them). Never fuzzy — exact repetition only.
    /// </summary>
    public static IReadOnlyList<string> NormalizePages(IReadOnlyList<string> rawPages)
    {
        var pages = rawPages.Select(NormalizePageText).ToList();
        if (pages.Count < 3) return pages; // too few pages to distinguish a repeated header from real content

        StripRepeatedEdgeLines(pages, isHeader: true);
        StripRepeatedEdgeLines(pages, isHeader: false);
        return pages;
    }

    /// <summary>True when the normalized page text holds no visible content (empty or scanned-as-blank page).</summary>
    public static bool IsEmpty(string? normalizedText) => string.IsNullOrWhiteSpace(normalizedText);

    private static void StripRepeatedEdgeLines(List<string> pages, bool isHeader)
    {
        var edgeTexts = pages
            .Select(p => EdgeLine(p, isHeader))
            .Where(t => t is not null)
            .Cast<string>()
            .ToList();

        // Exact-match repetition on a clear majority of the pages that carry the edge line.
        var repeated = edgeTexts
            .GroupBy(t => t, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() * 2 > pages.Count);

        if (repeated is null) return;

        for (var i = 0; i < pages.Count; i++)
        {
            var lines = SplitLines(pages[i]);
            if (lines.Count < 2) continue; // stripping would empty the page — keep it.
            if (!string.Equals(EdgeLine(pages[i], isHeader), repeated.Key, StringComparison.Ordinal)) continue;

            lines.RemoveAt(isHeader ? 0 : lines.Count - 1);
            pages[i] = string.Join('\n', lines);
        }
    }

    private static string? EdgeLine(string normalizedPage, bool isHeader)
    {
        var lines = SplitLines(normalizedPage);
        if (lines.Count == 0) return null;
        return isHeader ? lines[0] : lines[^1];
    }

    private static List<string> SplitLines(string normalizedPage) =>
        normalizedPage.Length == 0 ? [] : [.. normalizedPage.Split('\n')];

    /// <summary>Trims, collapses runs of spaces/tabs, and drops empty lines.</summary>
    private static List<string> CleanLines(string rawText)
    {
        var lines = new List<string>();
        foreach (var raw in rawText.Split('\n'))
        {
            var line = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"[ \t]+", " ");
            if (line.Length > 0) lines.Add(line);
        }

        return lines;
    }

    private static bool IsLowercaseStart(string line) => line.Length > 0 && char.IsLower(line[0]);

    private static bool EndsSentence(string line) =>
        line.Length > 0 && SentenceEnders.Contains(line[^1]);
}