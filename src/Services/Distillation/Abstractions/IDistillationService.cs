using CerebraStill.Models;

namespace CerebraStill.Services.Distillation.Abstractions;

/// <summary>
/// The Progressive Distillation stage (issue: Graph Analysis &amp; Progressive Distillation;
/// docs/knowledge-graph.md: Progressive Distillation): selects the smallest useful subgraph of a
/// KnowledgeGraph for a target spoken duration. Selection + pruning only — never rewriting, never an LLM.
/// The input graph is never mutated.
/// </summary>
public interface IDistillationService
{
    /// <summary>
    /// Distills a graph down to a target duration. Protected nodes and dependency prerequisites are
    /// always retained even when they exceed the word budget (dependency preservation overrides
    /// importance — docs/knowledge-graph.md: Dependency Preservation).
    /// </summary>
    /// <exception cref="ArgumentNullException">The graph is null.</exception>
    /// <exception cref="GraphValidationException">The distilled subgraph fails graph validation (should not happen for valid inputs).</exception>
    DistillationGraph Distill(KnowledgeGraph graph, TimeSpan targetDuration, DistillationSettings? settings = null);
}