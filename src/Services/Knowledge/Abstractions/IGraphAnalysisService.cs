using CerebraStill.Models;

namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>
/// The graph analysis stage (issue: Graph Analysis &amp; Progressive Distillation;
/// docs/knowledge-graph.md: Graph Analysis): computes deterministic per-node metrics
/// (degree/connectivity, PageRank, dependency depth, source-frequency and theme signals)
/// that drive distillation. Fully deterministic — no LLM involvement.
/// </summary>
public interface IGraphAnalysisService
{
    /// <summary>
    /// Analyzes a knowledge graph and returns per-node metrics keyed by node id.
    /// An empty graph yields an empty result, never an exception.
    /// </summary>
    /// <exception cref="ArgumentNullException">The graph is null.</exception>
    GraphAnalysisResult Analyze(KnowledgeGraph graph);
}