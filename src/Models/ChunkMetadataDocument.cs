using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// Typed shape of a chunk's evolving Metadata JSON document (persistence.md: Chunk.Metadata, JSONB).
/// The column is mapped as one JSON blob by the persistence layer only — adding/renaming keys here must not require a database migration.
/// </summary>
public sealed class ChunkMetadataDocument
{
    [JsonPropertyName("chapter")]
    public string? Chapter { get; set; }

    [JsonPropertyName("section")]
    public string? Section { get; set; }

    [JsonPropertyName("heading")]
    public string? Heading { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }
}
