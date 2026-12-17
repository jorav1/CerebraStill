using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CerebraStill.Services.Export.Abstractions;

namespace CerebraStill.Services.Export;

/// <summary>
/// File-export service (issue: Markdown and Plain Text Export). Stateless and DI-free:
/// Markdown export = YAML front matter + the generated content verbatim (the pipeline always
/// produces Markdown); plain-text export = a readable metadata header + a deterministic
/// Markdown-strip of the content. Writing is UTF-8 without BOM via standard .NET file APIs.
/// </summary>
public sealed class ExportService : IExportService
{
    // Horizontal rules: three or more -, * or _ markers separated only by whitespace.
    private static readonly Regex HorizontalRule = new(@"^[ \t]*(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$", RegexOptions.Compiled);

    // ATX headings: "# ", "## ", ... up to "###### ".
    private static readonly Regex HeadingMarker = new(@"^[ \t]*#{1,6}[ \t]+", RegexOptions.Compiled);

    // Blockquote markers.
    private static readonly Regex BlockquoteMarker = new(@"^[ \t]*>[ \t]?", RegexOptions.Compiled);

    // Unordered list markers ("- ", "* ", "+ "); ordered list numbers are kept.
    private static readonly Regex UnorderedMarker = new(@"^([ \t]*)[-*+][ \t]+", RegexOptions.Compiled);

    // Images before links: ![alt](url) → alt.
    private static readonly Regex ImageMarker = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);

    // Links: [text](url) → text.
    private static readonly Regex LinkMarker = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);

    // Inline code spans: `code` → code.
    private static readonly Regex CodeMarker = new("`+", RegexOptions.Compiled);

    /// <inheritdoc/>
    public string Format(string? content, ExportFormat format, ExportMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var body = content ?? string.Empty;
        return format switch
        {
            ExportFormat.Markdown => FormatMarkdown(body, metadata),
            ExportFormat.PlainText => FormatPlainText(body, metadata),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format."),
        };
    }

    /// <inheritdoc/>
    public async Task ExportAsync(string filePath, string? content, ExportFormat format, ExportMetadata metadata, CancellationToken cancellationToken = default)
    {
        var text = Format(content, format, metadata);
        await File.WriteAllTextAsync(filePath, text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    // ---------- Markdown ----------

    private static string FormatMarkdown(string content, ExportMetadata metadata)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("title: ").Append(YamlQuote(DeriveTitle(metadata))).Append('\n');
        if (!string.IsNullOrWhiteSpace(metadata.Author))
            sb.Append("author: ").Append(YamlQuote(metadata.Author.Trim())).Append('\n');
        sb.Append("target_duration_minutes: ").Append(FormatNumber(metadata.TargetMinutes)).Append('\n');
        sb.Append("word_count: ").Append(metadata.WordCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("estimated_reading_minutes: ").Append(FormatMinutes(metadata.EstimatedReadingMinutes)).Append('\n');
        sb.Append("estimated_speaking_minutes: ").Append(FormatMinutes(metadata.EstimatedSpeakingMinutes)).Append('\n');
        sb.Append("generated_at: ").Append(YamlQuote(metadata.GeneratedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Append('\n');
        sb.Append("---\n");
        sb.Append(content);
        return sb.ToString();
    }

    // ---------- Plain text ----------

    private static string FormatPlainText(string content, ExportMetadata metadata)
    {
        var sb = new StringBuilder();
        sb.Append("Title: ").Append(DeriveTitle(metadata)).Append('\n');
        if (!string.IsNullOrWhiteSpace(metadata.Author))
            sb.Append("Author: ").Append(metadata.Author.Trim()).Append('\n');
        sb.Append("Target duration: ").Append(FormatNumber(metadata.TargetMinutes)).Append(" minutes\n");
        sb.Append("Word count: ").Append(metadata.WordCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("Estimated reading duration: ").Append(FormatMinutes(metadata.EstimatedReadingMinutes)).Append(" minutes\n");
        sb.Append("Estimated speaking duration: ").Append(FormatMinutes(metadata.EstimatedSpeakingMinutes)).Append(" minutes\n");
        sb.Append("Generated: ").Append(metadata.GeneratedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append('\n');
        sb.Append(StripMarkdown(content));
        return sb.ToString();
    }

    /// <summary>
    /// Deterministic Markdown-strip: removes heading/blockquote markers, emphasis and code markers,
    /// reduces images and links to their text, drops standalone horizontal rules and normalizes
    /// list bullets to "- ". Never throws on unbalanced or malformed markers.
    /// </summary>
    internal static string StripMarkdown(string content)
    {
        if (content.Length == 0)
            return content;

        var lines = content.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (HorizontalRule.IsMatch(line))
                continue; // drop standalone rules (---, ***, ___)

            var stripped = line;
            stripped = BlockquoteMarker.Replace(stripped, string.Empty);
            stripped = HeadingMarker.Replace(stripped, string.Empty);
            stripped = UnorderedMarker.Replace(stripped, m => m.Groups[1].Value + "- ");
            kept.Add(stripped);
        }

        var text = string.Join("\n", kept);
        text = ImageMarker.Replace(text, m => m.Groups[1].Value);
        text = LinkMarker.Replace(text, m => m.Groups[1].Value);
        text = CodeMarker.Replace(text, string.Empty);
        text = Regex.Replace(text, @"\*\*(.+?)\*\*", "$1"); // strong: **bold** or __bold__ below
        text = Regex.Replace(text, @"__(.+?)__", "$1");
        text = Regex.Replace(text, @"\*(.+?)\*", "$1"); // emphasis: *em* or _em_ below
        text = Regex.Replace(text, @"_(.+?)_", "$1");
        return text;
    }

    // ---------- shared helpers ----------

    /// <summary>"{BookTitle} — {N} Minute Distillation" (issue example); "CerebraStill Output" without a book title.</summary>
    private static string DeriveTitle(ExportMetadata metadata)
    {
        var bookTitle = metadata.BookTitle?.Trim();
        if (string.IsNullOrEmpty(bookTitle))
            return "CerebraStill Output";
        var minutes = (int)Math.Round(metadata.TargetMinutes, MidpointRounding.AwayFromZero);
        return $"{bookTitle} — {minutes} Minute Distillation";
    }

    /// <summary>Quotes a YAML scalar and escapes embedded quotes/backslashes.</summary>
    private static string YamlQuote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string FormatNumber(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatMinutes(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}