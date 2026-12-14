using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the GeneratedOutputs table — one user-facing output (persistence.md: GeneratedOutputs).</summary>
public class GeneratedOutputEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → PipelineRuns.Id.</summary>
    public Guid PipelineRunId { get; set; }

    public OutputType OutputType { get; set; }
    /// <value>Display title of the output (auto-generated at generation time, e.g. "10-minute Markdown"); null for legacy rows.</value>
    public string? Title { get; set; }

    /// <value>Requested spoken duration in whole minutes (set by the output generation stage); null for legacy rows.</value>
    public int? TargetMinutes { get; set; }

    public long? WordCount { get; set; }
    /// <value>Estimated reading duration in minutes (word count ÷ reading words-per-minute); null for legacy rows.</value>
    public double? EstimatedReadingMinutes { get; set; }

    /// <value>Estimated speaking duration in minutes (word count ÷ speaking words-per-minute); null for legacy rows.</value>
    public double? EstimatedSpeakingMinutes { get; set; }

    /// <summary>SHA-256 hex digest of the generated content.</summary>
    public string ArtifactHash { get; set; } = "";
    /// <value>Identifier of the LLM model that produced the content; null for legacy rows.</value>
    public string? Model { get; set; }

    /// <value>Version of the output-generation prompt used (user-edited prompts carry the "-user-edit" suffix); null for legacy rows.</value>
    public string? PromptVersion { get; set; }

    /// <value>The user's focus instructions ("What should this distillation focus on?") at generation time,
    /// normalized (trimmed; empty/whitespace stored as null); null for legacy rows and runs without focus
    /// (issue: Custom Focus Instructions).</value>
    public string? FocusInstructions { get; set; }

    /// <summary>The output text itself. Future binary formats will store file paths here instead (persistence.md).</summary>
    public string Content { get; set; } = "";

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class GeneratedOutputEntityConfiguration : IEntityTypeConfiguration<GeneratedOutputEntity>
{
    public void Configure(EntityTypeBuilder<GeneratedOutputEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // Real FK constraint: one run has many generated outputs.
        builder.HasOne<PipelineRunEntity>().WithMany().HasForeignKey(e => e.PipelineRunId);
        builder.HasIndex(e => e.PipelineRunId);
    }
}
