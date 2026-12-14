using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the Chunks table — one semantic chunk (persistence.md: Chunks).</summary>
public class ChunkEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Books.Id.</summary>
    public Guid BookId { get; set; }

    /// <summary>Zero-based order of the chunk inside its book.</summary>
    public int ChunkIndex { get; set; }

    public int? StartPage { get; set; }

    public int? EndPage { get; set; }

    public long? CharacterStart { get; set; }

    public long? CharacterEnd { get; set; }

    public int? TokenCount { get; set; }

    /// <summary>The chunk text itself — immutable after creation.</summary>
    public string Text { get; set; } = "";

    /// <summary>SHA-256 hex digest of the normalized text (cache validation key).</summary>
    public string? TextHash { get; set; }

    /// <value>null until an embedding model is run on this chunk.</value>
    public string? EmbeddingHash { get; set; }

    /// <summary>Evolving JSON document — stored as a single JSONB column, never flattened (persistence.md: Metadata).</summary>
    public ChunkMetadataDocument? Metadata { get; set; }
}

public class ChunkEntityConfiguration : IEntityTypeConfiguration<ChunkEntity>
{
    public void Configure(EntityTypeBuilder<ChunkEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // FK to Books (convention via the BookId name). Spec: one book has many chunks.
        builder.HasIndex(e => e.BookId);

        // Metadata is one JSON document column ("Metadata") — evolving structure, so changes to
        // ChunkMetadataDocument never require a migration. Serialization lives in JsonDocumentConverter only.
        builder.Property(e => e.Metadata).HasConversion(new JsonDocumentConverter<ChunkMetadataDocument>());

        // Real FK constraint: one book has many chunks.
        builder.HasOne<BookEntity>().WithMany().HasForeignKey(e => e.BookId);
    }
}
