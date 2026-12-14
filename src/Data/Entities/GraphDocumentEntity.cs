using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the GraphDocuments table — one produced knowledge graph (persistence.md: GraphDocuments).</summary>
public class GraphDocumentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → PipelineRuns.Id.</summary>
    public Guid PipelineRunId { get; set; }

    public GraphType GraphType { get; set; }

    /// <value>null until the graph versioning feature lands (persistence.md future expansion).</value>
    public int? Version { get; set; }

    public long NodeCount { get; set; }

    public long EdgeCount { get; set; }

    /// <summary>SHA-256 hex digest of the serialized graph document.</summary>
    public string GraphHash { get; set; } = "";

    /// <summary>The complete graph — stored as a single JSONB column, never split across tables (persistence.md).</summary>
    public GraphData? Graph { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class GraphDocumentEntityConfiguration : IEntityTypeConfiguration<GraphDocumentEntity>
{
    public void Configure(EntityTypeBuilder<GraphDocumentEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // FK to PipelineRuns (convention via the PipelineRunId name). Spec: one run has many graph documents.
        builder.HasIndex(e => e.PipelineRunId);

        // Graph is one JSON document column — serialization lives in JsonDocumentConverter only.
        builder.Property(e => e.Graph).HasConversion(new JsonDocumentConverter<GraphData>());

        // Real FK constraint: one run has many graph documents.
        builder.HasOne<PipelineRunEntity>().WithMany().HasForeignKey(e => e.PipelineRunId);
    }
}
