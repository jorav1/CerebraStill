using System.Security.Cryptography;
using System.Text;
using CerebraStill.Data.Entities;
using CerebraStill.Models;

namespace CerebraStill.Services;

/// <summary>
/// Deterministic semantic chunker (issue: Semantic Chunking). Pure transformation — no database, no LLM, no
/// randomness in content. Normalized page text is split into line-based blocks, packed into chunks that target
/// <c>chunkSize</c> tokens (word-count approximation, same convention as DocumentImportService), with configurable
/// trailing overlap cut at line boundaries. Character offsets are document-wide into the concatenation of the
/// non-empty normalized page texts joined with '\n' (the same join TextNormalizer uses between lines).
/// </summary>
public sealed class ChunkingService : IChunkingService
{
    // Same sentence-ender set as TextNormalizer — the chunker must not invent its own punctuation model.
    private static readonly char[] SentenceEnders = ['.', '!', '?', ':', ';'];

    // Punctuation actually used to cut oversized lines into sentence pieces (':' and ';' would split mid-thought).
    private static readonly char[] SentenceSplits = ['.', '!', '?'];

    // Conservative heading heuristic: a short line starting uppercase and ending without sentence punctuation.
    // TextNormalizer already merges broken prose lines, so anything left standing on its own like this is
    // heading-like. Deliberately narrow — inventing structure on plain prose is worse than missing a heading.
    private const int MaxHeadingLength = 80;

    /// <inheritdoc/>
    public IReadOnlyList<ChunkEntity> Chunk(Guid bookId, IReadOnlyList<string> normalizedPageTexts, int chunkSize, int chunkOverlap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1, nameof(chunkSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkOverlap, 0, nameof(chunkOverlap));

        // Overlap may never be able to fill a chunk by itself, or no new content could ever enter a chunk.
        var overlapLimit = Math.Min(chunkOverlap, chunkSize - 1);

        var pieces = BuildPieces(normalizedPageTexts, chunkSize);
        var headingAt = HeadingIndices(pieces); // headingAt[i] = index of the last heading piece at or before i (-1 = none)

        var chunks = new List<ChunkEntity>();
        var current = new List<Piece>();
        var currentTokens = 0;
        var chunkStart = 0; // index into pieces of the current chunk's first piece

        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];

            if (current.Count > 0 && currentTokens + piece.Tokens > chunkSize)
            {
                chunks.Add(Finalize(bookId, chunks.Count, current, HeadingFor(pieces, headingAt, chunkStart)));
                current = OverlapTail(current, overlapLimit); // whole lines only — never a mid-sentence fragment
                currentTokens = current.Sum(p => p.Tokens);
                chunkStart = i;

                // The overlap prefix must never push the chunk past chunkSize: drop it from the front
                // (it stays contiguous) until the incoming piece fits. A single piece always fits alone.
                while (current.Count > 0 && currentTokens + piece.Tokens > chunkSize)
                {
                    currentTokens -= current[0].Tokens;
                    current.RemoveAt(0);
                }
            }

            current.Add(piece);
            currentTokens += piece.Tokens;
        }

        if (current.Count > 0)
            chunks.Add(Finalize(bookId, chunks.Count, current, HeadingFor(pieces, headingAt, chunkStart)));

        return chunks;
    }

    /// <summary>One atomic packing unit: a whole line, or an exact tile of an oversized line (sentence, then word).</summary>
    private sealed record Piece(string Text, int PageNumber, long Start, long End, bool StartsLine, string? Heading)
    {
        public int Tokens => CountTokens(Text);
    }

    /// <summary>
    /// Splits every non-empty page into line pieces, assigning document-wide character offsets.
    /// A line that fits becomes one piece; an oversized line is cut at sentence boundaries, and a sentence that
    /// still exceeds chunkSize at word boundaries. Tiles are exact substrings, so rejoining them with a single
    /// space (or '\n' at line starts) reproduces the source exactly.
    /// </summary>
    private static List<Piece> BuildPieces(IReadOnlyList<string> normalizedPageTexts, int chunkSize)
    {
        var pieces = new List<Piece>();
        var offset = 0L;

        for (var pageIndex = 0; pageIndex < normalizedPageTexts.Count; pageIndex++)
        {
            var page = normalizedPageTexts[pageIndex];
            if (TextNormalizer.IsEmpty(page)) continue; // empty pages keep their numbering but contribute no text

            var pageNumber = pageIndex + 1; // 1-based, gapless — same convention as DocumentImportService page rows

            foreach (var rawLine in page.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue; // defensive: normalized pages have no empty lines, raw input might

                var lineStart = offset + (rawLine.Length - rawLine.TrimStart().Length);
                offset += rawLine.Length + 1; // every line is followed by '\n' — within a page and between pages alike

                if (CountTokens(line) <= chunkSize)
                {
                    pieces.Add(new Piece(line, pageNumber, lineStart, lineStart + line.Length, StartsLine: true,
                        Heading: IsHeadingLike(line) ? line : null));
                    continue;
                }

                AddSplitPieces(pieces, line, pageNumber, lineStart, chunkSize);
            }
        }

        return pieces;
    }

    /// <summary>Cuts an oversized line into sentence tiles, then word tiles for sentences that still do not fit.</summary>
    private static void AddSplitPieces(List<Piece> pieces, string line, int pageNumber, long lineStart, int chunkSize)
    {
        foreach (var (sentenceStart, sentenceEnd) in SentenceSpans(line))
        {
            var sentence = line[sentenceStart..sentenceEnd];
            if (CountTokens(sentence) <= chunkSize)
            {
                pieces.Add(new Piece(sentence, pageNumber, lineStart + sentenceStart, lineStart + sentenceEnd,
                    StartsLine: sentenceStart == 0, Heading: null));
                continue;
            }

            foreach (var (wordStart, wordEnd) in WordSpans(sentence))
                pieces.Add(new Piece(sentence[wordStart..wordEnd], pageNumber,
                    lineStart + sentenceStart + wordStart, lineStart + sentenceStart + wordEnd,
                    StartsLine: sentenceStart == 0 && wordStart == 0, Heading: null));
        }
    }

    /// <summary>
    /// Exact spans of sentence tiles: a tile ends at a sentence ender followed by a space (or end of line) and
    /// excludes that space, so tiles rejoin with a single space. TextNormalizer collapsed space runs, so one
    /// space is guaranteed after every ender.
    /// </summary>
    private static List<(int Start, int End)> SentenceSpans(string line)
    {
        var spans = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (SentenceSplits.Contains(line[i]) && (i + 1 == line.Length || line[i + 1] == ' '))
            {
                spans.Add((start, i + 1));
                start = i + 2; // skip the separating space
            }
        }
        if (start < line.Length) spans.Add((start, line.Length));
        return spans;
    }

    /// <summary>Exact spans of word tiles within one sentence; words rejoin with a single space.</summary>
    private static List<(int Start, int End)> WordSpans(string sentence)
    {
        var spans = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i < sentence.Length; i++)
        {
            if (sentence[i] == ' ')
            {
                if (i > start) spans.Add((start, i));
                start = i + 1;
            }
        }
        if (start < sentence.Length) spans.Add((start, sentence.Length));
        return spans;
    }

    /// <summary>
    /// Trailing whole-line pieces of a finished chunk worth up to <paramref name="overlapLimit"/> tokens, carried
    /// into the next chunk. Stops at the first non-whole-line piece (never duplicate a mid-sentence fragment) and
    /// is skipped entirely when it would duplicate the whole previous chunk — overlap must never re-copy a full
    /// section or chunk.
    /// </summary>
    private static List<Piece> OverlapTail(List<Piece> chunk, int overlapLimit)
    {
        if (overlapLimit == 0) return [];

        var tail = new List<Piece>();
        var tailTokens = 0;
        for (var i = chunk.Count - 1; i >= 0; i--)
        {
            var piece = chunk[i];
            if (!piece.StartsLine) break;
            if (tailTokens + piece.Tokens > overlapLimit) break;
            tail.Insert(0, piece);
            tailTokens += piece.Tokens;
        }

        return tailTokens == chunk.Sum(p => p.Tokens) ? [] : tail; // whole-chunk duplication guard
    }

    /// <summary>headingAt[i]: index of the last heading piece at or before piece i, or -1 when none was detected.</summary>
    private static int[] HeadingIndices(List<Piece> pieces)
    {
        var result = new int[pieces.Count];
        var last = -1;
        for (var i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].Heading is not null) last = i;
            result[i] = last;
        }
        return result;
    }

    /// <summary>
    /// Heading active at a chunk's first piece: the heading itself when the chunk starts with one, otherwise the
    /// most recent heading detected at or before it. null when nothing was detected — metadata is never invented.
    /// </summary>
    private static string? HeadingFor(List<Piece> pieces, int[] headingAt, int chunkStart) =>
        headingAt[chunkStart] >= 0 ? pieces[headingAt[chunkStart]].Heading : null;

    private static ChunkEntity Finalize(Guid bookId, int index, List<Piece> pieces, string? heading)
    {
        var text = JoinPieces(pieces);
        var pages = pieces.Select(p => p.PageNumber).ToList();

        return new ChunkEntity
        {
            BookId = bookId,
            ChunkIndex = index, // zero-based, gapless — list order is document order
            StartPage = pages.Min(),
            EndPage = pages.Max(),
            CharacterStart = pieces.Min(p => p.Start),
            CharacterEnd = pieces.Max(p => p.End),
            TokenCount = CountTokens(text),
            Text = text,
            TextHash = Hash(text),
            Metadata = heading is null ? null : new ChunkMetadataDocument { Section = heading, Heading = heading },
        };
    }

    /// <summary>Pieces rejoin exactly as sourced: '\n' between lines, a single space between tiles of one line.</summary>
    private static string JoinPieces(List<Piece> pieces)
    {
        var text = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i > 0) text.Append(pieces[i].StartsLine ? '\n' : ' ');
            text.Append(pieces[i].Text);
        }
        return text.ToString();
    }

    /// <summary>Conservative heading signal: short, starts uppercase, ends without sentence punctuation or a comma.</summary>
    private static bool IsHeadingLike(string line) =>
        line.Length is > 0 and <= MaxHeadingLength
        && char.IsUpper(line[0])
        && !SentenceEnders.Contains(line[^1])
        && line[^1] != ',';

    /// <summary>Word-count token approximation — same convention as DocumentImportService's word counting.</summary>
    private static int CountTokens(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>SHA-256 of the UTF-8 text, lowercase hex — same convention as DocumentImportService file hashing.</summary>
    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}