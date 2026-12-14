using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CerebraStill.Data.Entities;

/// <summary>
/// One row of the BookPages table — the normalized text of one source page (issue: PDF Import & Document Text Extraction).
/// Page boundaries are preserved here so every later chunk (ChunkEntity.StartPage/EndPage) stays traceable to its source page.
/// Empty pages still get a row so numbering stays gapless.
/// </summary>
public class BookPageEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK → Books.Id.</summary>
    public Guid BookId { get; set; }

    /// <summary>1-based page number within the source PDF.</summary>
    public int PageNumber { get; set; }

    /// <summary>The normalized page text — immutable after creation.</summary>
    public string Text { get; set; } = "";

    public int CharacterCount { get; set; }
}

public class BookPageEntityConfiguration : IEntityTypeConfiguration<BookPageEntity>
{
    public void Configure(EntityTypeBuilder<BookPageEntity> builder)
    {
        builder.HasKey(e => e.Id);

        // FK to Books (convention via the BookId name). One book has many pages.
        builder.HasIndex(e => e.BookId);

        // Page numbers are the traceability key: one row per page per book, never duplicated.
        builder.HasIndex(e => new { e.BookId, e.PageNumber }).IsUnique();

        // Real FK constraint: one book has many pages (deleting a book removes its pages).
        builder.HasOne<BookEntity>().WithMany().HasForeignKey(e => e.BookId);
    }
}