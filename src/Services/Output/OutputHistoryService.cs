using CerebraStill.Data;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Output;

/// <inheritdoc/>
/// <remarks>
/// Opens its own <see cref="CerebraStillDbContext"/> per call via
/// <see cref="CerebraStillDbContext.BuildSqliteOptions"/> — the KnowledgeGraphService/OutputGenerationService
/// pattern: no DbContext escapes the Services layer.
/// </remarks>
public sealed class OutputHistoryService : IOutputHistoryService
{
    private readonly IDatabaseService _database;

    /// <param name="database">Workspace database — every saved output lives in its GeneratedOutputs table.</param>
    public OutputHistoryService(IDatabaseService database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<GeneratedOutputSummary>> GetForBookAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        // Inner join on the enforced FK: an output whose run row is missing cannot exist, and any
        // hypothetical orphan is excluded here instead of crashing the list. Content is never projected.
        return await context.GeneratedOutputs.AsNoTracking()
            .Join(context.PipelineRuns.AsNoTracking(), o => o.PipelineRunId, r => r.Id, (o, r) => new { Output = o, Run = r })
            .Where(x => x.Run.BookId == bookId)
            .OrderByDescending(x => x.Output.CreatedUtc)
            .Select(x => new GeneratedOutputSummary(
                x.Output.Id,
                x.Output.PipelineRunId,
                x.Output.Title,
                x.Output.OutputType,
                x.Output.TargetMinutes,
                x.Output.WordCount,
                x.Output.EstimatedReadingMinutes,
                x.Output.EstimatedSpeakingMinutes,
                x.Output.Model,
                x.Output.PromptVersion,
                x.Output.CreatedUtc))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<GeneratedOutputDetail?> GetAsync(Guid outputId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        return await context.GeneratedOutputs.AsNoTracking()
            .Where(o => o.Id == outputId)
            .Select(o => new GeneratedOutputDetail(
                o.Id,
                o.PipelineRunId,
                o.Title,
                o.OutputType,
                o.TargetMinutes,
                o.WordCount,
                o.EstimatedReadingMinutes,
                o.EstimatedSpeakingMinutes,
                o.CreatedUtc,
                o.Model,
                o.PromptVersion,
                o.Content,
                o.FocusInstructions))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid outputId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        var row = await context.GeneratedOutputs.FirstOrDefaultAsync(o => o.Id == outputId, cancellationToken);
        if (row is null)
            return; // idempotent: the row is already gone.

        // Delete ONLY this output row — the FK is child-side, so no cascade can reach the book,
        // the runs, the stage executions or the graph documents.
        context.GeneratedOutputs.Remove(row);
        await context.SaveChangesAsync(cancellationToken);
    }
}