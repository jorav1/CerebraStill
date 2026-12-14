using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>One row of the Books table — one imported document (persistence.md: Books).</summary>
public class BookEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Projects.Id.</summary>
    public Guid ProjectId { get; set; }

    public string Title { get; set; } = "";

    public string? Subtitle { get; set; }

    public string? Author { get; set; }

    public string? Publisher { get; set; }

    /// <value>null until the import/parse ticket fills it.</value>
    public string? Language { get; set; }

    public string? ISBN { get; set; }

    /// <summary>Absolute path of the imported file on disk (the original PDF is never modified).</summary>
    public string SourceFile { get; set; } = "";

    /// <summary>SHA-256 hex digest of the imported file bytes — canonical identity, used for cache validation.</summary>
    public string FileHash { get; set; } = "";

    /// <value>null until a PDF import fills it (see IDocumentImportService).</value>
    public int? PageCount { get; set; }

    /// <value>null until a PDF import fills it (see IDocumentImportService).</value>
    public long? WordCount { get; set; }

    public DateTime ImportedUtc { get; set; } = DateTime.UtcNow;

    public BookStatus Status { get; set; } = BookStatus.Pending;

    public string? Notes { get; set; }
}

public class BookEntityConfiguration : IEntityTypeConfiguration<BookEntity>
{
    public void Configure(EntityTypeBuilder<BookEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // FK to Projects (convention via the ProjectId name). Spec: one project has many books.
        // FileHash is a lookup key but NOT unique — identical content can be imported into several projects.
        builder.HasIndex(e => new { e.ProjectId });
        builder.HasIndex(e => e.FileHash);

        // Real FK constraint (scalar-only FKs emit none on their own): one project has many books.
        builder.HasOne<ProjectEntity>().WithMany().HasForeignKey(e => e.ProjectId);
    }
}
