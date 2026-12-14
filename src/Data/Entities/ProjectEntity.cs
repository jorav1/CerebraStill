using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the Projects table — a CerebraStill workspace (persistence.md: Projects).</summary>
public class ProjectEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name. Required.</summary>
    public string Name { get; set; } = "";

    public string? Description { get; set; }

    /// <summary>Workspace location on the user's filesystem (metadata only — content files live outside the database).</summary>
    public string? RootDirectory { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastOpenedUtc { get; set; }

    /// <summary>The book currently open in the UI (metadata only).</summary>
    public Guid? CurrentBookId { get; set; }

    /// <summary>Pipeline run considered current for this workspace.</summary>
    public Guid? ActiveRunId { get; set; }

    /// <summary>Saved schema/version marker of the project payload. Not a concurrency token.</summary>
    public int Version { get; set; } = 1;

    public bool IsArchived { get; set; }
}

public class ProjectEntityConfiguration : IEntityTypeConfiguration<ProjectEntity>
{
    public void Configure(EntityTypeBuilder<ProjectEntity> builder)
    {
        builder.HasKey(e => e.Id);
        // Name is the user-facing identity of a project — keep lookups cheap.
        builder.HasIndex(e => e.Name);
    }
}
