using CerebraStill.Data;
using CerebraStill.Services.Common;
using CerebraStill.Data.Entities;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Project;

/// <inheritdoc/>
public sealed class BookService : IBookService
{
    private readonly IDatabaseService _database;

    public BookService(IDatabaseService database) => _database = database;

    /// <summary>The original file is only read (hashed), never modified.</summary>
    public async Task<BookEntity> AddBookToProjectAsync(Guid projectId, string title, string sourceFile, CancellationToken cancellationToken = default)
    {
        var bookTitle = (title ?? "").Trim();
        if (bookTitle.Length == 0)
            throw new ArgumentException("A book needs a non-empty title.", nameof(title));

        // ponytail: whole-file read + one hash pass. If books ever exceed several hundred MB, switch to a chunked streaming pass instead of this buffer.
        var fileBytes = await File.ReadAllBytesAsync(sourceFile, cancellationToken); // FileNotFoundException when the import is missing — an honest failure for the caller to surface.

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        // The book can only point at an existing project: clear message here, FK itself as the backstop (persistence.md integrity).
        if (!await context.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, cancellationToken))
            throw new KeyNotFoundException($"Project {projectId} does not exist in this workspace.");

        var book = new BookEntity
        {
            ProjectId = projectId,
            Title = bookTitle,
            SourceFile = sourceFile,
            FileHash = Hashing.Sha256Hex(fileBytes), // canonical identity: SHA-256 of the imported bytes.
        };

        context.Books.Add(book);
        await context.SaveChangesAsync(cancellationToken);
        return book;
    }

    /// <inheritdoc/>
    public async Task<BookEntity?> FindBookByHashAsync(Guid projectId, string fileHash, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Books.AsNoTracking()
            .FirstOrDefaultAsync(b => b.ProjectId == projectId && b.FileHash == fileHash, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BookEntity>> GetBooksByProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Books.AsNoTracking()
            .Where(b => b.ProjectId == projectId)
            .OrderBy(b => b.ImportedUtc)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<BookEntity?> GetBookByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> GetChunkCountAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Chunks.AsNoTracking().CountAsync(c => c.BookId == bookId, cancellationToken);
    }
}
