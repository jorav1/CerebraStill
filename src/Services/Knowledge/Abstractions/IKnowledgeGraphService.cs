using CerebraStill.Models;

namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>One persisted graph document (a GraphDocuments row).</summary>
/// <param name="GraphType">The kind of graph that was built.</param>
/// <param name="NodeCount">Number of nodes in the stored graph.</param>
/// <param name="EdgeCount">Number of edges in the stored graph.</param>
/// <param name="GraphHash">SHA-256 hex digest (lowercase) of the exact serialized graph document that is stored.</param>
public sealed record GraphDocumentInfo(GraphType GraphType, long NodeCount, long EdgeCount, string GraphHash);

/// <summary>Outcome of one graph construction run.</summary>
/// <param name="PipelineRunId">The PipelineRuns row created for this build.</param>
/// <param name="Graphs">The persisted graphs, in build order: Structural, Concept, Theme.</param>
public sealed record KnowledgeGraphBuildSummary(Guid PipelineRunId, IReadOnlyList<GraphDocumentInfo> Graphs);

/// <summary>
/// The knowledge graph construction stage (issue: Implement Concept Resolution &amp; Knowledge Graph
/// Construction): loads a book's fragments, resolves concepts, builds the Structural, Concept and Theme
/// graphs and persists each as one GraphDocuments row (complete graph in a single JSON document —
/// never split across relational tables, persistence.md). Deterministic; no LLM involvement.
/// </summary>
public interface IKnowledgeGraphService
{
    /// <summary>
    /// Builds and persists the Structural, Concept and Theme graphs for a book.
    /// GraphDocumentEntity.PipelineRunId is a required FK and pipeline orchestration is a later ticket,
    /// so this service creates one PipelineRunEntity row per build: Status = Completed,
    /// LastCompletedStage = KnowledgeGraphConstruction.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The book does not exist in this workspace.</exception>
    /// <exception cref="GraphValidationException">A built graph violated the validation rules.</exception>
    Task<KnowledgeGraphBuildSummary> BuildGraphsAsync(Guid bookId, CancellationToken cancellationToken = default);
}