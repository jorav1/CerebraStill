using CerebraStill.Data.Entities;

namespace CerebraStill.Services.Project.Abstractions;

/// <summary>Imported books (persistence.md: Books). The original file on disk is never modified — only referenced and hashed.</summary>
public interface IBookService
{
    /// <summary>Attaches a book to an existing project. Computes the canonical SHA-256 of the source file bytes as FileHash; fails when the project or file does not exist (the data layer reports facts, it never invents them).</summary>
    Task<BookEntity> AddBookToProjectAsync(Guid projectId, string title, string sourceFile, CancellationToken cancellationToken = default);

    /// <summary>Finds a book in a project by its canonical SHA-256 file hash (cache validation key — never filename or timestamp). null when not found.</summary>
    Task<BookEntity?> FindBookByHashAsync(Guid projectId, string fileHash, CancellationToken cancellationToken = default);

    /// <summary>Books of one project in import order (issue: Build the MVP Avalonia UI — the sidebar book list).</summary>
    Task<IReadOnlyList<BookEntity>> GetBooksByProjectAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>A single book by id, or null when it does not exist (issue: Build the MVP Avalonia UI — the book information panel).</summary>
    Task<BookEntity?> GetBookByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Number of semantic chunks persisted for a book — the "Chunks" figure of the book information panel (issue: Build the MVP Avalonia UI).</summary>
    Task<int> GetChunkCountAsync(Guid bookId, CancellationToken cancellationToken = default);
}
