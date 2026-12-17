using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Common;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Parsing;

/// <inheritdoc/>
public sealed class DocumentImportService : IDocumentImportService
{
    private readonly IDatabaseService _database;
    private readonly IDocumentParser _parser;

    public DocumentImportService(IDatabaseService database, IDocumentParser parser)
    {
        _database = database;
        _parser = parser;
    }

    /// <summary>
    /// Imports a document: structured result on every path, one transaction for the book + page rows.
    /// A missing project throws <see cref="KeyNotFoundException"/> exactly like <see cref="IBookService.AddBookToProjectAsync"/> —
    /// that is a caller error, not an import error.
    /// </summary>
    public async Task<DocumentImportResult> ImportAsync(Guid projectId, string documentPath, string? title = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentPath) || !File.Exists(documentPath))
            return DocumentImportResult.Fail(DocumentImportErrorKind.FileNotFound, $"Document file not found: '{documentPath}'.");

        // Canonical identity: SHA-256 of the file bytes, streamed (the file may be large). Lowercase hex, same convention as BookService.
        string fileHash;
        using (var stream = new FileStream(documentPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            fileHash = Hashing.Sha256Hex(stream);

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        if (!await context.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, cancellationToken))
            throw new KeyNotFoundException($"Project {projectId} does not exist in this workspace.");

        // Cache check keyed on (ProjectId, FileHash) — never filename or timestamp (persistence.md: Caching).
        var existing = await context.Books.FirstOrDefaultAsync(
            b => b.ProjectId == projectId && b.FileHash == fileHash, cancellationToken);

        if (existing is not null && existing.Status == BookStatus.Completed && File.Exists(existing.SourceFile))
        {
            var cachedChars = await context.BookPages.AsNoTracking()
                .Where(p => p.BookId == existing.Id)
                .SumAsync(p => (int?)p.CharacterCount, cancellationToken) ?? 0;
            return DocumentImportResult.Ok(existing, cachedChars, fromCache: true);
        }

        Document document;
        try
        {
            document = _parser.Parse(documentPath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ClassifyParseError(ex);
        }

        var normalizedPages = TextNormalizer.NormalizePages(document.Pages.Select(p => p.Text).ToList());

        if (normalizedPages.Count == 0)
            return DocumentImportResult.Fail(DocumentImportErrorKind.EmptyDocument, "The document contains no pages.");

        if (normalizedPages.All(TextNormalizer.IsEmpty))
            return DocumentImportResult.Fail(DocumentImportErrorKind.ImageOnly, "The document contains no extractable text — it appears to be image-only (OCR is not implemented).");

        var bookTitle = string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(documentPath)
            : title.Trim();

        var sourceFilePath = Path.GetFullPath(documentPath); // absolute, so the cache check's File.Exists stays valid regardless of the caller's working directory.
        var book = existing ?? new BookEntity { ProjectId = projectId, Title = bookTitle, SourceFile = sourceFilePath, FileHash = fileHash };

        // Re-import of a stale row (failed earlier or source file moved): replace its content in the same transaction.
        if (existing is not null)
        {
            var stalePages = await context.BookPages.Where(p => p.BookId == existing.Id).ToListAsync(cancellationToken);
            context.BookPages.RemoveRange(stalePages);

            var staleFigures = await context.BookFigures.Where(f => f.BookId == existing.Id).ToListAsync(cancellationToken);
            context.BookFigures.RemoveRange(staleFigures);
        }

        var words = 0L;
        var characters = 0;
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        book.Title = bookTitle;
        book.SourceFile = sourceFilePath;
        book.FileHash = fileHash;
        book.PageCount = normalizedPages.Count;
        book.Status = BookStatus.Completed;
        book.ImportedUtc = DateTime.UtcNow;

        for (var i = 0; i < normalizedPages.Count; i++)
        {
            var text = normalizedPages[i];
            words += text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            characters += text.Length;

            context.BookPages.Add(new BookPageEntity
            {
                BookId = book.Id,
                PageNumber = i + 1, // 1-based, gapless — empty pages included so boundaries survive.
                Text = text,
                CharacterCount = text.Length,
            });
            // Figures detected by the parser ride the same transaction (issue: Figure Information Pipeline).
            foreach (var figure in document.Pages[i].Figures)
            {
                context.BookFigures.Add(new BookFigureEntity
                {
                    BookId = book.Id,
                    PageNumber = figure.PageNumber,
                    FigureIndex = figure.FigureIndex,
                    CaptionText = figure.Caption,
                    BoundsLeft = figure.Left,
                    BoundsBottom = figure.Bottom,
                    BoundsWidth = figure.Width,
                    BoundsHeight = figure.Height,
                    WidthInSamples = figure.WidthInSamples,
                    HeightInSamples = figure.HeightInSamples,
                    ImageHash = figure.ImageHash,
                });
            }
        }

        book.WordCount = words;
        if (existing is null) context.Books.Add(book); // new row; an already-tracked existing book is picked up by change tracking.

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken); // explicit commit; dispose at scope end rolls back any failure path.

        return DocumentImportResult.Ok(book, characters);
    }

    /// <summary>The parser has already classified its library's failures; anything else is an unreadable/corrupt file.</summary>
    private static DocumentImportResult ClassifyParseError(Exception ex) => ex switch
    {
        DocumentParseException parse => DocumentImportResult.Fail(parse.Kind, parse.Message),
        _ => DocumentImportResult.Fail(DocumentImportErrorKind.CorruptedDocument, "The document could not be read: " + ex.Message),
    };
}