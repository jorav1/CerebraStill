using System.Text.Json;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Common;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Knowledge;

/// <inheritdoc/>
public sealed class KnowledgeGraphService : IKnowledgeGraphService
{
    private readonly IDatabaseService _database;
    private readonly IConceptResolutionService _resolution;
    private readonly IGraphBuilder _graphBuilder;

    public KnowledgeGraphService(IDatabaseService database, IConceptResolutionService resolution, IGraphBuilder graphBuilder)
    {
        _database = database;
        _resolution = resolution;
        _graphBuilder = graphBuilder;
    }

    /// <inheritdoc/>
    public async Task<KnowledgeGraphBuildSummary> BuildGraphsAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        var book = await context.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, cancellationToken)
            ?? throw new KeyNotFoundException($"Book {bookId} does not exist in this workspace.");

        var chunks = await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(cancellationToken);

        // Fragments → canonical concepts → resolved relationships (deterministic, no LLM).
        var resolution = await _resolution.ResolveBookAsync(bookId, cancellationToken);

        var graphs = new (KnowledgeGraph Graph, GraphType Type)[]
        {
            (_graphBuilder.BuildStructuralGraph(bookId, book.Title, chunks.Select(c => new StructuralChunk(c.Id, c.ChunkIndex)).ToList()), GraphType.Structural),
            (_graphBuilder.BuildConceptGraph(bookId, resolution), GraphType.Concept),
            (_graphBuilder.BuildThemeGraph(bookId, resolution), GraphType.Theme),
        };

        // The run row owns the required PipelineRunId FK — see IKnowledgeGraphService for the choice.
        var run = new PipelineRunEntity
        {
            BookId = bookId,
            Status = PipelineStatus.Completed,
            LastCompletedStage = PipelineStage.KnowledgeGraphConstruction,
            FinishedUtc = DateTime.UtcNow,
        };
        context.PipelineRuns.Add(run);

        var documents = new List<GraphDocumentInfo>(graphs.Length);
        foreach (var (graph, graphType) in graphs)
        {
            // GraphData adds nothing to KnowledgeGraph (see GraphData.cs) — the persisted document is the graph itself.
            var document = new GraphData { Nodes = graph.Nodes, Edges = graph.Edges, Metadata = graph.Metadata };

            // The hash covers the exact string that is stored: default JsonSerializer settings, the same
            // ones JsonDocumentConverter uses for the Graph column.
            var json = JsonSerializer.Serialize(document);
            var hash = Hashing.Sha256Hex(json);

            documents.Add(new GraphDocumentInfo(graphType, document.Nodes?.Count ?? 0, document.Edges?.Count ?? 0, hash));
            context.GraphDocuments.Add(new GraphDocumentEntity
            {
                PipelineRunId = run.Id,
                GraphType = graphType,
                NodeCount = document.Nodes?.Count ?? 0,
                EdgeCount = document.Edges?.Count ?? 0,
                GraphHash = hash,
                Graph = document,
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        return new KnowledgeGraphBuildSummary(run.Id, documents);
    }
}