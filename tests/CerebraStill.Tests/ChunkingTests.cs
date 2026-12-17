using System.Security.Cryptography;
using System.Text;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Chunking;

namespace CerebraStill.Tests;

/// <summary>
/// Semantic chunking tests (issue: Semantic Chunking). The service is pure, so no temp dirs or database are
/// needed — same no-shared-state discipline as <see cref="DocumentImportTests"/>.
/// </summary>
public sealed class ChunkingTests
{
    private static readonly Guid BookId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static int CountTokens(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string ExpectedHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void AssertSameContent(ChunkEntity expected, ChunkEntity actual)
    {
        // Id is a random Guid by design (identity, not content) — determinism covers every content field.
        Assert.Equal(expected.BookId, actual.BookId);
        Assert.Equal(expected.ChunkIndex, actual.ChunkIndex);
        Assert.Equal(expected.StartPage, actual.StartPage);
        Assert.Equal(expected.EndPage, actual.EndPage);
        Assert.Equal(expected.CharacterStart, actual.CharacterStart);
        Assert.Equal(expected.CharacterEnd, actual.CharacterEnd);
        Assert.Equal(expected.TokenCount, actual.TokenCount);
        Assert.Equal(expected.Text, actual.Text);
        Assert.Equal(expected.TextHash, actual.TextHash);
        Assert.Equal(expected.Metadata?.Chapter, actual.Metadata?.Chapter);
        Assert.Equal(expected.Metadata?.Section, actual.Metadata?.Section);
        Assert.Equal(expected.Metadata?.Heading, actual.Metadata?.Heading);
        Assert.Equal(expected.Metadata?.Language, actual.Metadata?.Language);
    }

    // ---------- deterministic output ----------

    [Fact]
    public void Chunk_SameInputSameSettings_ProducesIdenticalContent()
    {
        var pages = new[]
        {
            "Chapter One The Beginning\nOnce upon a time there was a determinism test.",
            "Second page carries more prose that keeps going on and on.",
            "",
            "Fourth page finishes the thought entirely.",
        };
        var service = new ChunkingService();

        var first = service.Chunk(BookId, pages, chunkSize: 8, chunkOverlap: 2);
        var second = service.Chunk(BookId, pages, chunkSize: 8, chunkOverlap: 2);

        Assert.Equal(first.Count, second.Count);
        Assert.NotEmpty(first);
        for (var i = 0; i < first.Count; i++)
            AssertSameContent(first[i], second[i]);
    }

    // ---------- chunk size ----------

    [Fact]
    public void Chunk_EveryChunk_RespectsConfiguredChunkSize()
    {
        var pages = new[]
        {
            "alpha beta gamma delta epsilon zeta eta theta",
            "iota kappa lambda mu nu xi omicron pi rho sigma",
            "tau upsilon phi chi psi omega",
        };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 6, chunkOverlap: 2);

        Assert.NotEmpty(chunks);
        foreach (var chunk in chunks)
        {
            Assert.InRange(chunk.TokenCount!.Value, 1, 6);
            Assert.Equal(CountTokens(chunk.Text), chunk.TokenCount); // word-count convention, self-consistent
            Assert.False(string.IsNullOrWhiteSpace(chunk.Text));
        }
    }

    [Fact]
    public void Chunk_OversizedSingleLine_SplitsAtSentenceThenWordBoundaries()
    {
        // One 12-word line with chunkSize 4: sentence spans fit, but word tiles are needed only if a sentence
        // still exceeds the size — here sentences are short, so the line cuts at sentence boundaries.
        var line = "One two three four. Five six seven eight. Nine ten eleven twelve.";
        var chunks = new ChunkingService().Chunk(BookId, [line], chunkSize: 4, chunkOverlap: 0);

        Assert.All(chunks, c => Assert.InRange(c.TokenCount!.Value, 1, 4));
        Assert.Equal(line, string.Join(" ", chunks.Select(c => c.Text))); // exact tiling, no lost or doubled text

        // A sentence longer than chunkSize forces word-level splits that still respect the size.
        var longSentence = "word1 word2 word3 word4 word5 word6 word7 word8 word9 word10";
        var wordChunks = new ChunkingService().Chunk(BookId, [longSentence], chunkSize: 3, chunkOverlap: 0);

        Assert.All(wordChunks, c => Assert.InRange(c.TokenCount!.Value, 1, 3));
        Assert.Equal(longSentence, string.Join(" ", wordChunks.Select(c => c.Text)));
    }

    [Fact]
    public void Chunk_InvalidSettings_Throw()
    {
        var service = new ChunkingService();
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Chunk(BookId, ["text"], chunkSize: 0, chunkOverlap: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Chunk(BookId, ["text"], chunkSize: 4, chunkOverlap: -1));
    }

    // ---------- chunk overlap ----------

    [Fact]
    public void Chunk_Overlap_CarriesTrailingWholeLinesIntoNextChunk()
    {
        var pages = new[] { "one two\nthree four\nfive six\nseven eight" };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 6, chunkOverlap: 2);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("one two\nthree four\nfive six", chunks[0].Text);
        // The trailing 2-token line of chunk 0 is carried into chunk 1 — cut at a line boundary, not mid-sentence.
        Assert.StartsWith("five six", chunks[1].Text);
        Assert.InRange(chunks[1].TokenCount!.Value, 1, 6); // overlap never pushes a chunk past chunkSize
    }

    [Fact]
    public void Chunk_Overlap_NeverDuplicatesWholeChunk_AndRespectsCap()
    {
        // chunkSize 4 with 3-token lines and overlap 3: the natural tail would be the entire previous chunk —
        // the whole-chunk guard must skip it instead of duplicating.
        var pages = new[] { "aaa bbb ccc\nddd eee fff\nggg hhh iii" };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 4, chunkOverlap: 3);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("aaa bbb ccc", chunks[0].Text);
        Assert.Equal("ddd eee fff", chunks[1].Text); // no overlap duplication
        Assert.Equal("ggg hhh iii", chunks[2].Text);

        // With zero overlap, consecutive chunks share no carried content.
        var noOverlap = new ChunkingService().Chunk(BookId, pages, chunkSize: 4, chunkOverlap: 0);
        Assert.Equal(3, noOverlap.Count);
        Assert.DoesNotContain(noOverlap[0].Text.Split('\n').Last(), noOverlap[1].Text);
    }

    // ---------- page traceability ----------

    [Fact]
    public void Chunk_MultiPageInput_TracesChunksToSourcePages()
    {
        // Page 2 is blank: it keeps its numbering (gapless, like DocumentImportService page rows) but carries no text.
        var pages = new[] { "one two", "", "three four five", "six seven" };
        var service = new ChunkingService();

        // Small chunks stay inside single pages — the blank page 2 must never surface as a source page.
        var small = service.Chunk(BookId, pages, chunkSize: 4, chunkOverlap: 0);
        Assert.All(small, c => Assert.Equal(c.StartPage, c.EndPage));
        Assert.Equal(new[] { 1, 3, 4 }, small.Select(c => c.StartPage!.Value));

        // A chunk big enough to span the blank page traces across it: 1 → 4, page 2 included in the range.
        var spanning = Assert.Single(service.Chunk(BookId, pages, chunkSize: 7, chunkOverlap: 0));
        Assert.Equal(1, spanning.StartPage);
        Assert.Equal(4, spanning.EndPage);
    }

    [Fact]
    public void Chunk_CharacterOffsets_PointIntoConcatenatedNormalizedDocument()
    {
        var pages = new[] { "first line here", "second line" };
        var document = string.Join('\n', pages); // non-empty pages joined with '\n' — the service's offset frame
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 10, chunkOverlap: 0);

        foreach (var chunk in chunks)
        {
            Assert.InRange(chunk.CharacterStart!.Value, 0, document.Length);
            Assert.InRange(chunk.CharacterEnd!.Value, 0, document.Length);
            Assert.True(chunk.CharacterEnd > chunk.CharacterStart);
            Assert.Equal(document[(int)chunk.CharacterStart!..(int)chunk.CharacterEnd!].Split('\n').Length,
                chunk.Text.Split('\n').Length);
        }
    }

    // ---------- hash stability ----------

    [Fact]
    public void Chunk_Hashes_AreStableDeterministicSha256()
    {
        var pages = new[] { "hash me exactly like this", "and me too in another page" };
        var service = new ChunkingService();

        var first = service.Chunk(BookId, pages, chunkSize: 8, chunkOverlap: 0);
        var second = service.Chunk(BookId, pages, chunkSize: 8, chunkOverlap: 0);

        foreach (var (a, b) in first.Zip(second))
        {
            Assert.Equal(a.TextHash, b.TextHash);
            Assert.Matches("^[0-9a-f]{64}$", a.TextHash!);
            Assert.Equal(ExpectedHash(a.Text), a.TextHash); // identical text → identical hash, exact-match
        }

        // Different text must produce a different hash.
        var other = service.Chunk(BookId, ["completely different words here"], chunkSize: 8, chunkOverlap: 0);
        Assert.DoesNotContain(other[0].TextHash!, first.Select(c => c.TextHash));
    }

    // ---------- empty paragraph handling ----------

    [Fact]
    public void Chunk_EmptyPagesAndLines_ProduceNoEmptyChunks_AndKeepIndexingGapless()
    {
        var pages = new[] { "", "   ", "\n\n", "real content survives here", "", "more real content here" };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 4, chunkOverlap: 1);

        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Text)));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.ChunkIndex)); // gapless, zero-based
        Assert.All(chunks, c => Assert.Contains(c.StartPage!.Value, new[] { 4, 6 })); // only the content pages exist
    }

    [Fact]
    public void Chunk_AllPagesEmpty_ProducesNoChunks()
    {
        var chunks = new ChunkingService().Chunk(BookId, ["", "  ", "\n"], chunkSize: 8, chunkOverlap: 2);
        Assert.Empty(chunks);
    }

    // ---------- section boundaries ----------

    [Fact]
    public void Chunk_DetectedHeading_PopulatesSectionAndHeadingMetadata()
    {
        var pages = new[]
        {
            "Results And Discussion\nThe first result line follows the heading.",
            "The discussion continues across the page break.",
        };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 6, chunkOverlap: 0);

        var headingChunk = Assert.Single(chunks, c => c.Text.StartsWith("Results And Discussion"));
        Assert.NotNull(headingChunk.Metadata);
        Assert.Equal("Results And Discussion", headingChunk.Metadata!.Heading);
        Assert.Equal("Results And Discussion", headingChunk.Metadata.Section);
        Assert.Null(headingChunk.Metadata.Chapter); // never invented — no chapter signal exists
        Assert.Null(headingChunk.Metadata.Language);

        // The heading stays active for chunks that follow it, and nothing is invented before it.
        var following = chunks.Where(c => c.ChunkIndex > headingChunk.ChunkIndex).ToList();
        Assert.All(following, c => Assert.Equal("Results And Discussion", c.Metadata?.Heading));
    }

    [Fact]
    public void Chunk_PlainProse_InventsNoMetadata()
    {
        var pages = new[]
        {
            "This is plain prose that ends with a period.",
            "Another sentence follows right after it.",
        };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 8, chunkOverlap: 0);

        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.Null(c.Metadata)); // negative case: no heading signal → no metadata keys
    }

    // ---------- coverage ----------

    [Fact]
    public void Chunk_WithoutOverlap_ChunkTextsReconstructTheNormalizedInput()
    {
        var pages = new[]
        {
            "Chapter One The Beginning\nOnce upon a time there was a test.",
            "",
            "The second page continues the story arc.",
        };
        var chunks = new ChunkingService().Chunk(BookId, pages, chunkSize: 10, chunkOverlap: 0);

        var nonEmpty = pages.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        Assert.Equal(string.Join('\n', nonEmpty), string.Join('\n', chunks.Select(c => c.Text)));
    }
}