using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// One traceable pointer from a generated narrative section back to the original document
/// (issue: Source References in Generated Output). Book identity and page ranges come from
/// persisted source provenance (the Chunks table) — the LLM is never asked for page numbers.
/// Null <see cref="StartPage"/>/<see cref="EndPage"/> mean the page provenance is unavailable;
/// it is never fabricated.
/// </summary>
public sealed record SourceReference
{
    /// <summary>The source book identifier (GUID string); null while the book is not yet known (planning stage).</summary>
    [JsonPropertyName("bookId")]
    public string? BookId { get; init; }

    /// <summary>First source page, 1-based; null when page provenance is unavailable.</summary>
    [JsonPropertyName("startPage")]
    public int? StartPage { get; init; }

    /// <summary>Last source page, 1-based; null when page provenance is unavailable.</summary>
    [JsonPropertyName("endPage")]
    public int? EndPage { get; init; }

    /// <summary>
    /// The supporting chunk's identifier. A chunk's knowledge fragment is 1:1 with the chunk
    /// (ChunkKnowledgeEntity), so this doubles as the knowledge-fragment identifier.
    /// </summary>
    [JsonPropertyName("chunkId")]
    public string? ChunkId { get; init; }

    /// <summary>The distilled-graph node (concept) that cites this chunk; null when no node is known.</summary>
    [JsonPropertyName("nodeId")]
    public string? NodeId { get; init; }

    /// <summary>True when a real page range is known — false means unavailable, never fabricated.</summary>
    [JsonIgnore]
    public bool HasPages => StartPage.HasValue && EndPage.HasValue;

    /// <summary>
    /// Human-readable page range — "Page 82" or "Pages 82–86" (endpoints ordered) — or null when
    /// page provenance is unavailable.
    /// </summary>
    [JsonIgnore]
    public string? PageLabel
    {
        get
        {
            if (!HasPages)
                return null;
            var start = Math.Min(StartPage!.Value, EndPage!.Value);
            var end = Math.Max(StartPage!.Value, EndPage!.Value);
            return start == end
                ? $"Page {start}"
                : $"Pages {start}–{end}";
        }
    }
}