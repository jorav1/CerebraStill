using System.Security.Cryptography;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Project;

namespace CerebraStill.Tests;

/// <summary>
/// Foundation persistence tests (issue: Establish CerebraStill Foundation &amp; Persistence).
/// Each test gets its own temp directory and deletes it afterwards — no shared state, no global database paths.
/// </summary>
public sealed class PersistenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private DatabaseService CreateDatabaseService() => new(_dbPath);

    [Fact]
    public async Task InitializeDatabase_CreatesFile_AndAppliesMigration()
    {
        Assert.False(File.Exists(_dbPath));

        await CreateDatabaseService().InitializeDatabaseAsync();

        Assert.True(File.Exists(_dbPath), "InitializeDatabaseAsync must create the SQLite file.");

        // The Projects table must be queryable — proof the migration actually ran (MigrateAsync is a no-op without migrations).
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        Assert.Equal(0, await context.Projects.CountAsync());
    }

    [Fact]
    public async Task CreateProject_PersistsProjectAndSettings_AcrossRestart()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();

        var projectService = new ProjectService(CreateDatabaseService());
        var created = await projectService.CreateProjectAsync("Test Project", "A description");

        // Data survives "restart": a brand-new context over the same file returns the same row.
        var reloaded = await projectService.GetProjectByIdAsync(created.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Test Project", reloaded!.Name);
        Assert.Equal("A description", reloaded.Description);

        // Exactly one settings row was created alongside the project.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var settings = await context.ProjectSettings.AsNoTracking().Where(s => s.ProjectId == created.Id).ToListAsync();
        Assert.Single(settings);
    }

    [Fact]
    public async Task ProjectFolder_RoundTrips_ThroughCreateAndSetRootDirectory()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();
        var projectService = new ProjectService(CreateDatabaseService());

        var created = await projectService.CreateProjectAsync("Folder Project", rootDirectory: "/srv/folder-project");
        Assert.Equal("/srv/folder-project", (await projectService.GetProjectByIdAsync(created.Id))!.RootDirectory);

        // "Open Project" re-points an existing project at the newly picked folder.
        var updated = await projectService.SetRootDirectoryAsync(created.Id, "/srv/moved");
        Assert.Equal("/srv/moved", updated!.RootDirectory);
        Assert.Equal("/srv/moved", (await projectService.GetProjectByIdAsync(created.Id))!.RootDirectory);

        Assert.Null(await projectService.SetRootDirectoryAsync(Guid.NewGuid(), "/srv/whatever"));
    }

    [Fact]
    public async Task AddBookToProject_PersistsBook_WithSha256Hash_AndProjectRelationship()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();

        var project = await new ProjectService(CreateDatabaseService()).CreateProjectAsync("Book Project");

        var sourceFile = Path.Combine(_tempDir, "source.txt");
        var fileBytes = "hello cerebrastill"u8.ToArray();
        await File.WriteAllBytesAsync(sourceFile, fileBytes);
        var expectedHash = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();

        var book = await new BookService(CreateDatabaseService()).AddBookToProjectAsync(project.Id, "My Book", sourceFile);

        // Query through a fresh context: Project → Book relationship and canonical hash must round-trip.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var stored = await context.Books.AsNoTracking().SingleAsync();
        Assert.Equal(project.Id, stored.ProjectId);
        Assert.Equal(expectedHash, stored.FileHash);
        Assert.Equal("My Book", stored.Title);
        Assert.Equal(sourceFile, stored.SourceFile);
        Assert.Equal(book.Id, stored.Id);
    }

    [Fact]
    public async Task AddBookToProject_WithoutProject_Throws()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();

        var sourceFile = Path.Combine(_tempDir, "source.txt");
        await File.WriteAllBytesAsync(sourceFile, [1, 2, 3]);

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => new BookService(CreateDatabaseService()).AddBookToProjectAsync(Guid.NewGuid(), "Orphan", sourceFile));
    }

    [Fact]
    public async Task ForeignKeys_AreEnforced_OrphanBookIsRejected()
    {
        await CreateDatabaseService().InitializeDatabaseAsync();

        // Bypass BookService's friendly check and hit the FK directly: SQLite must reject the orphan row.
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        context.Books.Add(new BookEntity
        {
            ProjectId = Guid.NewGuid(),
            Title = "Orphan",
            SourceFile = "nowhere.pdf",
            FileHash = "0000",
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }
}