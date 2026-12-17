using CerebraStill.Models;

namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>Minimal chunk information the structural graph needs: identity and order.</summary>
/// <param name="ChunkId">The chunk's id.</param>
/// <param name="ChunkIndex">Zero-based order of the chunk inside its book.</param>
public sealed record StructuralChunk(Guid ChunkId, int ChunkIndex);

/// <summary>
/// The graph construction stage (issue: Implement Concept Resolution &amp; Knowledge Graph Construction):
/// turns canonical concepts, resolved relationships and source information into validated
/// <see cref="KnowledgeGraph"/> documents. Fully deterministic — the LLM never constructs graphs directly
/// (docs/knowledge-graph.md: Graph Construction).
/// </summary>
public interface IGraphBuilder
{
    /// <summary>
    /// Builds the Concept graph (the primary semantic graph): Concept nodes for every canonical concept,
    /// Claim/Definition/Example/Entity/Question nodes for every fragment item, typed edges from resolved
    /// relationships, Defines edges for definitions whose term resolves to a concept, and References edges
    /// from item nodes to the concepts their text names.
    /// </summary>
    /// <exception cref="GraphValidationException">The built graph violates a validation rule.</exception>
    KnowledgeGraph BuildConceptGraph(Guid bookId, ConceptResolutionResult resolution);

    /// <summary>
    /// Builds the Structural graph (document hierarchy): a Book node and one Chunk node per chunk with
    /// Contains edges from the book and Precedes edges between consecutive chunks. Chapter/Section nodes
    /// are absent until a chunking ticket produces them — the repository has no chapter/section storage yet.
    /// </summary>
    /// <exception cref="GraphValidationException">The built graph violates a validation rule.</exception>
    KnowledgeGraph BuildStructuralGraph(Guid bookId, string bookTitle, IReadOnlyList<StructuralChunk> chunks);

    /// <summary>
    /// Builds the Theme graph: Theme nodes (deduplicated by normalized name, first-seen surface form wins)
    /// plus the canonical Concept nodes, with Contains edges from themes to the concepts observed in the
    /// same chunk and RelatedTo edges between themes that co-occur in a chunk. Themes organize concepts;
    /// they do not replace them.
    /// </summary>
    /// <exception cref="GraphValidationException">The built graph violates a validation rule.</exception>
    KnowledgeGraph BuildThemeGraph(Guid bookId, ConceptResolutionResult resolution);

    /// <summary>
    /// Validates a graph against docs/knowledge-graph.md (Validation): unique node and edge ids, defined
    /// node and edge types, every edge referencing existing nodes, no self-referencing edges, and source
    /// references on every node and edge. Disconnected graphs are allowed.
    /// </summary>
    /// <exception cref="GraphValidationException">The graph is invalid; the message lists every violation.</exception>
    void Validate(KnowledgeGraph graph);
}