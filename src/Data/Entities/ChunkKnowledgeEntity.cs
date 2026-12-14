using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the ChunkKnowledge table — one knowledge extraction per chunk (persistence.md: ChunkKnowledge).</summary>
public class ChunkKnowledgeEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Chunks.Id. One-to-one with its chunk.</summary>
    public Guid ChunkId { get; set; }

    /// <summary>Version of the extraction prompt/schema that produced Knowledge (written by the Knowledge Extraction service).</summary>
    public int? ExtractionVersion { get; set; }

    /// <summary>
    /// Effective prompt revision that produced Knowledge (e.g. "knowledge-extraction-1.0" or, when the user
    /// edited the prompt, "knowledge-extraction-1.0-user-edit"). Null on rows written before this column existed —
    /// those count as produced by the built-in default prompt. Chunks whose row carries a different revision are
    /// re-extracted in place, so a prompt edit actually reaches already-extracted chunks.
    /// </summary>
    public string? PromptVersion { get; set; }

    /// <summary>The self-contained knowledge document — stored as a single JSONB column, never normalized (persistence.md: Knowledge).</summary>
    public KnowledgeFragment? Knowledge { get; set; }

    /// <summary>Mean confidence across all extracted items; null when the fragment contains no items.</summary>
    public double? Confidence { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class ChunkKnowledgeEntityConfiguration : IEntityTypeConfiguration<ChunkKnowledgeEntity>
{
    public void Configure(EntityTypeBuilder<ChunkKnowledgeEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // Real FK constraint, 1:1: a chunk has at most one knowledge row (persistence.md) — hence the unique index.
        builder.HasIndex(e => e.ChunkId).IsUnique();
        builder.HasOne<ChunkEntity>().WithOne().HasForeignKey<ChunkKnowledgeEntity>(e => e.ChunkId);

        // Knowledge is one JSON document column — serialization lives in JsonDocumentConverter only.
        builder.Property(e => e.Knowledge).HasConversion(new JsonDocumentConverter<KnowledgeFragment>());
    }
}
