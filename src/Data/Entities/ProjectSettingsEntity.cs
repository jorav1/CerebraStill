using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>
/// One row of the ProjectSettings table — exactly one per project, keyed by ProjectId (persistence.md: ProjectSettings).
/// </summary>
public class ProjectSettingsEntity
{
    /// <summary>Same value as Projects.Id — this column is the primary key.</summary>
    public Guid ProjectId { get; set; }

    // Startup defaults only, per persistence.md "user-configurable defaults".
    // Model names are intentionally unset (null) until a settings UI ships.
    /// <value>null = no model configured yet.</value>
    public string? DefaultModel { get; set; }

    /// <summary><see cref="string"/> or null — the embedding model is future/unused, so this stays unset by default.</summary>
    public string? EmbeddingModel { get; set; } = null;

    // Deterministic knowledge extraction: low temperature placeholder until a settings UI ships.
    public double Temperature { get; set; } = 0.2;

    // Placeholder chunking sizes (token-ish) until the Semantic Chunking ticket refines them.
    public int ChunkSize { get; set; } = 512;

    public int ChunkOverlap { get; set; } = 64;

    /// <summary>Default target reading time in minutes for generated outputs.</summary>
    public int DefaultOutputMinutes { get; set; } = 5;

    /// <summary>false until the Embeddings feature ships (persistence.md: future/unused).</summary>
    public bool UseEmbeddings { get; set; }

    public bool UseStreaming { get; set; } = true;

    public bool EnableCaching { get; set; } = true;

    public bool AutoSave { get; set; } = true;

    /// <value>null = derive from the project root when needed.</value>
    public string? OutputDirectory { get; set; }
}

public class ProjectSettingsEntityConfiguration : IEntityTypeConfiguration<ProjectSettingsEntity>
{
    public void Configure(EntityTypeBuilder<ProjectSettingsEntity> builder)
    {
        // 1-to-1 with Projects: the settings row is keyed by its project id, no separate Id.
        builder.HasKey(e => e.ProjectId);

        // Real FK constraint, 1:1: settings row is keyed by its project id and dies with the project.
        builder.HasOne<ProjectEntity>().WithOne().HasForeignKey<ProjectSettingsEntity>(e => e.ProjectId);
    }
}
