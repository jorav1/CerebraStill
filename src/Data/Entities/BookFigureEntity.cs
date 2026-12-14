using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>
/// One row of the BookFigures table — one content image detected on a source page
/// (issue: Figure Information Pipeline). Captions are associated at parse time; the image bytes are never
/// stored (they are re-extracted from <see cref="BookEntity.SourceFile"/> on demand), so this row stays small.
/// </summary>
public class BookFigureEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Books.Id.</summary>
    public Guid BookId { get; set; }

    /// <summary>1-based page number within the source PDF.</summary>
    public int PageNumber { get; set; }

    /// <summary>Zero-based index of the figure within its page (content images only; masks excluded).</summary>
    public int FigureIndex { get; set; }

    /// <summary>The caption line detected near the figure — null when no caption was found. Never invented.</summary>
    public string? CaptionText { get; set; }

    /// <summary>Figure bounds in PDF page space (points, y bottom-up). Nullable: bounds are best-effort.</summary>
    public double? BoundsLeft { get; set; }

    public double? BoundsBottom { get; set; }

    public double? BoundsWidth { get; set; }

    public double? BoundsHeight { get; set; }

    public int WidthInSamples { get; set; }

    public int HeightInSamples { get; set; }

    /// <summary>SHA-256 hex of the figure's extractable bytes — a dedup/cache key, never identity. Null when unreadable.</summary>
    public string? ImageHash { get; set; }

    /// <summary>
    /// Vision-model description of the figure (issue: Figure Information Pipeline, phase 2). Null until
    /// enrichment runs or when the figure has a usable caption — null means "unknown", never silently absent.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>Model that produced the description, for provenance.</summary>
    public string? DescriptionModel { get; set; }

    /// <summary>Prompt version that produced the description, for provenance.</summary>
    public string? DescriptionPromptVersion { get; set; }

    /// <summary>UTC time the description was committed.</summary>
    public DateTime? DescribedUtc { get; set; }
}

public class BookFigureEntityConfiguration : IEntityTypeConfiguration<BookFigureEntity>
{
    public void Configure(EntityTypeBuilder<BookFigureEntity> builder)
    {
        builder.HasKey(e => e.Id);

        builder.HasIndex(e => e.BookId);

        // One row per figure per page per book — the figure's identity is (book, page, index).
        builder.HasIndex(e => new { e.BookId, e.PageNumber, e.FigureIndex }).IsUnique();

        // Real FK constraint: one book has many figures (deleting a book removes its figures, like its pages).
        builder.HasOne<BookEntity>().WithMany().HasForeignKey(e => e.BookId);
    }
}