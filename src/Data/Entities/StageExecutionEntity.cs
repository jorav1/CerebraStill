using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the StageExecutions table — one stage within one run (persistence.md: StageExecutions).</summary>
public class StageExecutionEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → PipelineRuns.Id.</summary>
    public Guid PipelineRunId { get; set; }

    public PipelineStage Stage { get; set; }

    // Reuses PipelineStatus: a stage has no richer state machine than the run's (minimal, per foundation ticket).
    public PipelineStatus Status { get; set; } = PipelineStatus.Running;

    public DateTime? StartedUtc { get; set; }

    public DateTime? FinishedUtc { get; set; }

    public long? DurationMs { get; set; }

    /// <summary>SHA-256 hex digest of the stage input (cache validation).</summary>
    public string? InputHash { get; set; }

    /// <summary>SHA-256 hex digest of the stage output.</summary>
    public string? OutputHash { get; set; }

    public string? Error { get; set; }

    /// <summary>Evolving JSON document — stored as a single JSONB column, never flattened (persistence.md: Metrics).</summary>
    public StageMetricsDocument? Metrics { get; set; }
}

public class StageExecutionEntityConfiguration : IEntityTypeConfiguration<StageExecutionEntity>
{
    public void Configure(EntityTypeBuilder<StageExecutionEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // FK to PipelineRuns (convention via the PipelineRunId name). Spec: one run has many stage executions.
        builder.HasIndex(e => e.PipelineRunId);

        // Metrics is one JSON document column — serialization lives in JsonDocumentConverter only.
        builder.Property(e => e.Metrics).HasConversion(new JsonDocumentConverter<StageMetricsDocument>());

        // Real FK constraint: one run has many stage executions.
        builder.HasOne<PipelineRunEntity>().WithMany().HasForeignKey(e => e.PipelineRunId);
    }
}
