using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the PipelineRuns table — one complete pipeline execution (persistence.md: PipelineRuns).</summary>
public class PipelineRunEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Books.Id.</summary>
    public Guid BookId { get; set; }

    /// <value>null until the LLM communication ticket names models in a stable way.</value>
    public string? Model { get; set; }

    /// <value>null = no prompt versioning yet (prompt versions are future per persistence.md).</value>
    public int? PromptVersion { get; set; }

    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? FinishedUtc { get; set; }

    public long? DurationMs { get; set; }

    public PipelineStatus Status { get; set; } = PipelineStatus.Running;

    /// <value>null until at least one stage has completed.</value>
    public PipelineStage? LastCompletedStage { get; set; }

    public bool Cancelled { get; set; }

    public string? Error { get; set; }
}

public class PipelineRunEntityConfiguration : IEntityTypeConfiguration<PipelineRunEntity>
{
    public void Configure(EntityTypeBuilder<PipelineRunEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // Real FK constraint: one book has many runs.
        builder.HasOne<BookEntity>().WithMany().HasForeignKey(e => e.BookId);
        builder.HasIndex(e => e.BookId);
    }
}
