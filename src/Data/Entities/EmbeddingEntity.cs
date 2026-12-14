using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the Embeddings table — future per persistence.md, but part of this ticket's required models.</summary>
public class EmbeddingEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Chunks.Id. One chunk can have embeddings from several models (persistence.md: multiple embedding models).</summary>
    public Guid ChunkId { get; set; }

    public string? Model { get; set; }

    /// <value>null until the vector dimensionality is known for this model.</value>
    public int? Dimensions { get; set; }

    /// <summary>The raw vector — BLOB, never JSON (persistence.md).</summary>
    public byte[] Vector { get; set; } = [];

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class EmbeddingEntityConfiguration : IEntityTypeConfiguration<EmbeddingEntity>
{
    public void Configure(EntityTypeBuilder<EmbeddingEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // Real FK constraint: one chunk can have embeddings from several models (persistence.md).
        builder.HasOne<ChunkEntity>().WithMany().HasForeignKey(e => e.ChunkId);
        builder.HasIndex(e => e.ChunkId);

        // Vectors are stored as binary BLOBs — never serialized as JSON.
        builder.Property(e => e.Vector)
            .HasColumnType("BLOB")
            .IsRequired();
    }
}
