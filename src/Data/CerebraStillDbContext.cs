using CerebraStill.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CerebraStill.Data;

/// <summary>The single EF Core model of the whole app (persistence.md). One context type, twelve entity sets.</summary>
public class CerebraStillDbContext : DbContext
{
    /// <param name="options">Options built by <see cref="BuildSqliteOptions"/> for a specific database file. Always pass this when you need a non-default path (tests/tools); the parameterless constructor is only for headless defaults.</param>
    public CerebraStillDbContext(DbContextOptions<CerebraStillDbContext>? options = null) : base(options ?? BuildDefaultOptions()) { }

    /// <summary>
    /// The single place that knows how a CerebraStill database is opened: one file, foreign keys enforced on every connection.
    /// </summary>
    public static DbContextOptions<CerebraStillDbContext> BuildSqliteOptions(string databasePath)
    {
        // The parent directory may not exist yet — creating it here keeps callers honest about the location they asked for.
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(databasePath)!);

        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            // PRAGMA foreign_keys=ON on every open — required because SQLite leaves FKs OFF by default (persistence.md: integrity).
            ForeignKeys = true,
        };

        return new DbContextOptionsBuilder<CerebraStillDbContext>()
            .UseSqlite(connectionString.ToString())
            .Options;
    }

    internal static DbContextOptions<CerebraStillDbContext> BuildDefaultOptions() => BuildSqliteOptions(CerebraStillWorkspace.DatabasePath);

    public DbSet<ProjectEntity> Projects { get; set; } = default!;
    public DbSet<ProjectSettingsEntity> ProjectSettings { get; set; } = default!;
    public DbSet<BookEntity> Books { get; set; } = default!;
    public DbSet<BookPageEntity> BookPages { get; set; } = default!;
    public DbSet<BookFigureEntity> BookFigures { get; set; } = default!;
    public DbSet<ChunkEntity> Chunks { get; set; } = default!;
    public DbSet<ChunkKnowledgeEntity> ChunkKnowledge { get; set; } = default!;
    public DbSet<PipelineRunEntity> PipelineRuns { get; set; } = default!;
    public DbSet<StageExecutionEntity> StageExecutions { get; set; } = default!;
    public DbSet<GraphDocumentEntity> GraphDocuments { get; set; } = default!;
    public DbSet<GeneratedOutputEntity> GeneratedOutputs { get; set; } = default!;
    public DbSet<EmbeddingEntity> Embeddings { get; set; } = default!;

    protected override void OnModelCreating(ModelBuilder builder) =>
        builder.ApplyConfigurationsFromAssembly(typeof(CerebraStillDbContext).Assembly);
}
