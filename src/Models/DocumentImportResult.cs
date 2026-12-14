using CerebraStill.Data.Entities;

namespace CerebraStill.Models;

/// <summary>The structured failure categories of a document import (issue: Error Handling). The import never throws for these — it returns them.</summary>
public enum DocumentImportErrorKind
{
    FileNotFound = 0,
    InvalidDocument = 1,
    CorruptedDocument = 2,
    PasswordProtected = 3,
    EmptyDocument = 4,
    ImageOnly = 5,
    UnsupportedFormat = 6,
}

/// <summary>
/// Outcome of a document import. On success carries the persisted <see cref="BookEntity"/> (and the total character count
/// computed from its pages); on failure carries a structured error instead of an exception.
/// Everything the acceptance report needs is here or on <see cref="Book"/>: Title, Pages (Book.PageCount),
/// Characters (<see cref="CharacterCount"/>), Words (Book.WordCount), import time (Book.ImportedUtc), file hash (Book.FileHash).
/// </summary>
public sealed record DocumentImportResult
{
    public required bool Success { get; init; }

    /// <summary>null on success.</summary>
    public DocumentImportErrorKind? ErrorKind { get; init; }

    /// <summary>null on success.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>The persisted book row. null on failure.</summary>
    public BookEntity? Book { get; init; }

    /// <summary>Sum of the stored pages' character counts — the reportable "Characters" figure.</summary>
    public int CharacterCount { get; init; }

    /// <summary>true when an already-imported file hash was reused and the document was not re-parsed.</summary>
    public bool FromCache { get; init; }

    public static DocumentImportResult Ok(BookEntity book, int characterCount, bool fromCache = false) =>
        new() { Success = true, Book = book, CharacterCount = characterCount, FromCache = fromCache };

    public static DocumentImportResult Fail(DocumentImportErrorKind kind, string message) =>
        new() { Success = false, ErrorKind = kind, ErrorMessage = message };
}