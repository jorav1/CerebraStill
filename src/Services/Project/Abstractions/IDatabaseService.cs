namespace CerebraStill.Services.Project.Abstractions;

/// <summary>Database lifecycle for the single SQLite workspace. No DbContext leaks out of here (persistence.md: repository pattern).</summary>
public interface IDatabaseService
{
    /// <summary>The database file path, computed at run time — exposed so tests and diagnostics can name what was opened.</summary>
    string DatabasePath { get; }

    /// <summary>Idempotent startup initialization (applies pending migrations). Failures are surfaced in an exception that names the workspace path.</summary>
    Task InitializeDatabaseAsync(CancellationToken cancellationToken = default);
}
