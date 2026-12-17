using CerebraStill.Data.Entities;

namespace CerebraStill.Services.Project.Abstractions;

/// <summary>Workspace projects (persistence.md: Projects / ProjectSettings). One repository-style service, no DbContext leakage.</summary>
public interface IProjectService
{
    /// <summary>Creates the project row AND its exactly-one settings row atomically. Returns a detached entity safe to hold after disposal.</summary>
    Task<ProjectEntity> CreateProjectAsync(string name, string? description = null, string? rootDirectory = null, CancellationToken cancellationToken = default);

    /// <summary>Points the project at a folder on disk — the folder picked with "Open Project" — so downstream pickers (PDF import) can start inside it. Null when no such project exists.</summary>
    Task<ProjectEntity?> SetRootDirectoryAsync(Guid id, string rootDirectory, CancellationToken cancellationToken = default);

    /// <summary>null when no such project exists — callers decide how "not found" renders (persistence.md philosophy: the data layer does not guess UI semantics).</summary>
    Task<ProjectEntity?> GetProjectByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>All projects in the workspace, oldest first (issue: Build the MVP Avalonia UI — the sidebar project list).</summary>
    Task<IReadOnlyList<ProjectEntity>> GetAllProjectsAsync(CancellationToken cancellationToken = default);
}
