using System.Text;
using Xunit;
using CerebraStill.Services.Export;
using CerebraStill.Services.Export.Abstractions;

namespace CerebraStill.Tests;

/// <summary>
/// Export service tests (issue: Markdown and Plain Text Export). Formatting is pure — no UI, no DB,
/// no LLM; only the file round-trip and failure tests touch the filesystem (temp files).
/// </summary>
public sealed class ExportServiceTests : IDisposable
{
    private readonly ExportService _service = new();
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-export-tests-" + Guid.NewGuid().ToString("N"));

    private static readonly DateTime FixedDate = new(2026, 12, 13, 10, 30, 0, DateTimeKind.Utc);

    private static ExportMetadata Meta(
        string? bookTitle = "Deep Work",
        string? author = "Cal Newport",
        double targetMinutes = 10,
        int wordCount = 1240,
        double reading = 6.2,
        double speaking = 9.5,
        DateTime? generatedAt = null) =>
        new(bookTitle, author, targetMinutes, wordCount, reading, speaking, generatedAt ?? FixedDate);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private string TempFile(string name) => Path.Combine(_tempDir, name);

    // ---------- Markdown formatting ----------

    [Fact]
    public void Format_Markdown_StartsWithYamlFrontMatter()
    {
        var result = _service.Format("# Heading\n\nSome **content**.", ExportFormat.Markdown, Meta());

        Assert.StartsWith("---\n", result);
        var end = result.IndexOf("\n---\n", StringComparison.Ordinal);
        Assert.True(end > 0, "Front matter must be closed by a second --- line.");
        var frontMatter = result[4..end]; // between the fences
        Assert.Contains("title:", frontMatter);
        Assert.Contains("author:", frontMatter);
        Assert.Contains("target_duration_minutes:", frontMatter);
        Assert.Contains("word_count:", frontMatter);
        Assert.Contains("generated_at:", frontMatter);
        Assert.Contains("estimated_reading_minutes:", frontMatter);
        Assert.Contains("estimated_speaking_minutes:", frontMatter);
    }

    [Fact]
    public void Format_Markdown_PreservesContentVerbatimAfterFrontMatter()
    {
        const string content = "# Heading\n\nParagraph with **emphasis** and _more_.\n\n1. first\n2. second\n\n- bullet\n- item\n\nSource: [Deep Work](https://example.com)";
        var result = _service.Format(content, ExportFormat.Markdown, Meta());

        Assert.EndsWith(content, result);
    }

    [Fact]
    public void Format_Markdown_FrontMatterValues_MatchMetadata()
    {
        var result = _service.Format("content", ExportFormat.Markdown, Meta());

        Assert.Contains("title: \"Deep Work — 10 Minute Distillation\"", result);
        Assert.Contains("author: \"Cal Newport\"", result);
        Assert.Contains("target_duration_minutes: 10", result);
        Assert.Contains("word_count: 1240", result);
        Assert.Contains("estimated_reading_minutes: 6.2", result);
        Assert.Contains("estimated_speaking_minutes: 9.5", result);
        Assert.Contains("generated_at: \"2026-12-13\"", result);
    }

    // ---------- Metadata generation ----------

    [Fact]
    public void Format_AuthorOmitted_WhenNull()
    {
        var markdown = _service.Format("content", ExportFormat.Markdown, Meta(author: null));
        Assert.DoesNotContain("author:", markdown);

        var plain = _service.Format("content", ExportFormat.PlainText, Meta(author: "  "));
        Assert.DoesNotContain("Author:", plain);
    }

    [Theory]
    [InlineData("Deep Work", 10, "Deep Work — 10 Minute Distillation")]
    [InlineData(null, 10, "CerebraStill Output")]
    [InlineData("", 5, "CerebraStill Output")]
    [InlineData("Dune", 9.5, "Dune — 10 Minute Distillation")] // AwayFromZero rounding
    [InlineData("Dune", 10.4, "Dune — 10 Minute Distillation")]
    public void Format_TitleDerivation(string? bookTitle, double targetMinutes, string expectedTitle)
    {
        var result = _service.Format("content", ExportFormat.Markdown, Meta(bookTitle: bookTitle, targetMinutes: targetMinutes));
        Assert.Contains($"title: \"{expectedTitle}\"", result);
    }

    [Fact]
    public void Format_YamlEscapesQuotesAndBackslashes()
    {
        var result = _service.Format("content", ExportFormat.Markdown, Meta(bookTitle: "Say \"hi\" \\ now", author: null));
        Assert.Contains("title: \"Say \\\"hi\\\" \\\\ now — 10 Minute Distillation\"", result);
    }

    [Fact]
    public void Format_GeneratedAt_IsDateOnlyInvariant()
    {
        var result = _service.Format("content", ExportFormat.Markdown, Meta(generatedAt: new DateTime(2026, 1, 5, 23, 59, 59, DateTimeKind.Utc)));
        Assert.Contains("generated_at: \"2026-01-05\"", result);
    }

    // ---------- Plain text formatting ----------

    [Fact]
    public void Format_PlainText_StripsMarkdownSyntax()
    {
        const string content = "# Heading One\n\nA **bold** and *italic* paragraph with `code`.\n\n## Sub heading\n\n1. first item\n2. second item\n\n- bullet a\n- bullet b\n\n---\n\nSee [the source](https://example.com) and ![alt text](img.png).\n\n> a quote";
        var result = _service.Format(content, ExportFormat.PlainText, Meta());

        Assert.DoesNotContain("#", result["Generated: 2026-12-13\n\n".Length..]); // no heading markers in the body
        Assert.DoesNotContain("**", result);
        Assert.DoesNotContain("`", result);
        Assert.DoesNotContain("[the source]", result);
        Assert.DoesNotContain("https://example.com", result);
        Assert.DoesNotContain("---", result["Generated: 2026-12-13\n\n".Length..]);

        Assert.Contains("Heading One", result);
        Assert.Contains("Sub heading", result);
        Assert.Contains("A bold and italic paragraph with code.", result);
        Assert.Contains("1. first item", result);
        Assert.Contains("2. second item", result);
        Assert.Contains("- bullet a", result);
        Assert.Contains("the source", result);
        Assert.Contains("alt text", result);
        Assert.Contains("a quote", result);
    }

    [Fact]
    public void Format_PlainText_KeepsParagraphSeparation()
    {
        var result = _service.Format("first paragraph\n\nsecond paragraph", ExportFormat.PlainText, Meta());
        Assert.Contains("first paragraph\n\nsecond paragraph", result);
    }

    [Fact]
    public void Format_PlainText_ContainsReadableMetadataHeader()
    {
        var result = _service.Format("content", ExportFormat.PlainText, Meta());
        Assert.Contains("Title: Deep Work — 10 Minute Distillation", result);
        Assert.Contains("Author: Cal Newport", result);
        Assert.Contains("Target duration: 10 minutes", result);
        Assert.Contains("Word count: 1240", result);
        Assert.Contains("Estimated reading duration: 6.2 minutes", result);
        Assert.Contains("Estimated speaking duration: 9.5 minutes", result);
        Assert.Contains("Generated: 2026-12-13", result);
    }

    // ---------- omission section (issue: What Was Left Out) ----------

    [Fact]
    public void Format_OmissionSection_SurvivesMarkdownVerbatim_AndPlainTextStripping()
    {
        // The exact section shape OutputGenerationService.BuildOmissionSection produces for Markdown.
        const string content = "The script text.\n\n---\n\n## What Was Left Out\n\n- Examples: 2 (~50 words) did not fit within the selected duration's word budget (ranked below the cut line by importance).\n- Narrative coverage: 1 retained concept was not covered by any narrative step.\n- Unprocessed source material: 2 source chunks produced no extracted knowledge and could not be represented.\n";

        var markdown = _service.Format(content, ExportFormat.Markdown, Meta());
        Assert.Contains(content, markdown); // Markdown export keeps the content verbatim after the front matter

        var plain = _service.Format(content, ExportFormat.PlainText, Meta());
        Assert.Contains("What Was Left Out", plain);
        Assert.DoesNotContain("## What Was Left Out", plain); // heading marker stripped
        Assert.DoesNotContain("---", plain["Generated: 2026-12-13\n\n".Length..]); // the rule before the heading is dropped
        Assert.Contains("- Examples: 2 (~50 words) did not fit", plain);
        Assert.Contains("- Unprocessed source material: 2 source chunks produced no extracted knowledge and could not be represented.", plain);
    }

    // ---------- Unicode ----------

    [Fact]
    public async Task ExportAsync_Unicode_RoundTripsAsUtf8()
    {
        Directory.CreateDirectory(_tempDir);
        const string content = "# Überprüfung — 日本語\n\nCafé naïve ñ • εἰσὶν Ἕλληνες — emoji: 🎉";
        var path = TempFile("unicode.md");

        await _service.ExportAsync(path, content, ExportFormat.Markdown, Meta(bookTitle: "Möbius — 日本語"));

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "No BOM expected.");
        var text = await File.ReadAllTextAsync(path, Encoding.UTF8);
        Assert.Contains(content, text);
        Assert.Contains("Möbius — 日本語 — 10 Minute Distillation", text);
    }

    // ---------- Empty and malformed content ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t ")]
    public async Task Format_EmptyContent_StillProducesValidMetadataHeader(string? content)
    {
        var markdown = _service.Format(content, ExportFormat.Markdown, Meta(wordCount: 0));
        Assert.StartsWith("---\n", markdown);
        Assert.Contains("word_count: 0", markdown);
        Assert.Contains("\n---\n", markdown); // front matter is closed

        var plain = _service.Format(content, ExportFormat.PlainText, Meta(wordCount: 0));
        Assert.Contains("Title: Deep Work — 10 Minute Distillation", plain);

        // And it must survive an actual write.
        Directory.CreateDirectory(_tempDir);
        var path = TempFile("empty.md");
        await _service.ExportAsync(path, content, ExportFormat.Markdown, Meta(wordCount: 0));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Format_MalformedMarkdown_NeverThrows()
    {
        const string malformed = "**unclosed bold *and italic\n# unclosed heading with `code\n[a link with (unbalanced)\n___\n***\n- item\n_underscore_variable_name\n![broken image\n## ";
        var markdown = _service.Format(malformed, ExportFormat.Markdown, Meta());
        Assert.EndsWith(malformed, markdown); // Markdown keeps content verbatim.

        var plain = _service.Format(malformed, ExportFormat.PlainText, Meta());
        Assert.Contains("unclosed bold", plain);
        Assert.Contains("item", plain);
        // Horizontal rules are dropped even when malformed-adjacent.
        Assert.DoesNotContain("***", plain);
    }

    // ---------- File export failure handling ----------

    [Fact]
    public async Task ExportAsync_NonExistentDirectory_Throws()
    {
        var path = Path.Combine(_tempDir, "missing-dir", "out.md"); // parent never created
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            _service.ExportAsync(path, "content", ExportFormat.Markdown, Meta()));
    }

    [Fact]
    public async Task ExportAsync_InvalidPath_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.ExportAsync("invalid\0path.md", "content", ExportFormat.Markdown, Meta()));
    }

    [Fact]
    public async Task ExportAsync_WritesExactlyTheFormattedBytes()
    {
        Directory.CreateDirectory(_tempDir);
        var path = TempFile("exact.txt");
        var metadata = Meta();
        var expected = _service.Format("# Title\n\nHello **world**.", ExportFormat.PlainText, metadata);

        await _service.ExportAsync(path, "# Title\n\nHello **world**.", ExportFormat.PlainText, metadata);

        Assert.Equal(expected, await File.ReadAllTextAsync(path, Encoding.UTF8));
    }

    // ---------- Source references (issue: Source References in Generated Output) ----------

    private const string SourceReferencedContent =
        "The author argues that deliberate practice requires specific goals.\n\n---\n\n## Source References\n\n- Step 1 — Open with the central idea.: Pages 82–86\n- Step 2 — Close: Pages unavailable";

    [Fact]
    public void Format_Markdown_PreservesSourceReferences()
    {
        var result = _service.Format(SourceReferencedContent, ExportFormat.Markdown, Meta());

        Assert.EndsWith(SourceReferencedContent, result); // content verbatim after the front matter
        Assert.Contains("Pages 82–86", result);
        Assert.Contains("Pages unavailable", result);
    }

    [Fact]
    public void Format_PlainText_SourceReferenceLinesStayReadable()
    {
        var result = _service.Format(SourceReferencedContent, ExportFormat.PlainText, Meta());

        Assert.Contains("Pages 82–86", result);
        Assert.Contains("Pages unavailable", result);
        Assert.Contains("Step 1", result);
    }
}