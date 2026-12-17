using CerebraStill.Data;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Project;

/// <summary>The single SQLite workspace: one database file per user, migrations applied at startup (persistence.md).</summary>
public sealed class DatabaseService : IDatabaseService
{
    public string DatabasePath { get; } = DefaultDatabasePath;

    /// <param name="databasePath">A non-default location for tests/tools. Null → the runtime-computed workspace path.</param>
    public DatabaseService(string? databasePath = null) => DatabasePath = databasePath ?? DefaultDatabasePath;

    private static string DefaultDatabasePath => CerebraStillWorkspace.DatabasePath;

    /// <inheritdoc/>
    public async Task InitializeDatabaseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(DatabasePath));
            await context.Database.MigrateAsync(cancellationToken); // idempotent: a no-op once every migration is applied.
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not initialize the CerebraStill database at '{DatabasePath}'.", ex);
        }
    }

    /// <summary>One context per unit of work — callers create these and dispose them, nothing escapes.</summary>
    internal CerebraStillDbContext CreateContext() => new(CerebraStillDbContext.BuildSqliteOptions(DatabasePath));
}
