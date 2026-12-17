using CerebraStill.Data;
using CerebraStill.Data.Entities;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Project;

/// <inheritdoc/>
public sealed class ProjectService : IProjectService
{
    private readonly IDatabaseService _database;

    public ProjectService(IDatabaseService database) => _database = database;

    /// <summary>One context per call, disposed at the end. The project row and its settings row are written in one transaction.</summary>
    public async Task<ProjectEntity> CreateProjectAsync(string name, string? description = null, string? rootDirectory = null, CancellationToken cancellationToken = default)
    {
        var displayName = (name ?? "").Trim();
        if (displayName.Length == 0)
            throw new ArgumentException("A project needs a non-empty display name.", nameof(name));

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // The settings row carries its startup defaults from the entity's property initializers — exactly one per project.
        var project = new ProjectEntity { Name = displayName, Description = description?.Trim(), RootDirectory = rootDirectory };
        context.Projects.Add(project);
        context.ProjectSettings.Add(new ProjectSettingsEntity { ProjectId = project.Id });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken); // explicit commit; the dispose at scope end rolls back any failure path instead.

        return project;
    }

    /// <inheritdoc/>
    public async Task<ProjectEntity?> SetRootDirectoryAsync(Guid id, string rootDirectory, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        var project = await context.Projects.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (project is null)
            return null;

        project.RootDirectory = rootDirectory;
        await context.SaveChangesAsync(cancellationToken);
        return project;
    }

    public async Task<ProjectEntity?> GetProjectByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ProjectEntity>> GetAllProjectsAsync(CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        return await context.Projects.AsNoTracking().OrderBy(p => p.CreatedUtc).ToListAsync(cancellationToken);
    }
}
