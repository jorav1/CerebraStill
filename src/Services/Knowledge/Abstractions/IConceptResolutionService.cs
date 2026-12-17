using CerebraStill.Models;

namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>One relationship between two canonical concepts, resolved from a raw fragment relationship.</summary>
/// <param name="SourceConceptId">Canonical concept id of the resolved source endpoint.</param>
/// <param name="TargetConceptId">Canonical concept id of the resolved target endpoint.</param>
/// <param name="Type">The fragment relationship's type — one of the canonical <see cref="RelationshipType"/> members.</param>
/// <param name="Confidence">The fragment relationship's confidence, if it carried one.</param>
/// <param name="SourceChunks">Ids of the chunks the relationship was observed in, in chunk order.</param>
public sealed record ResolvedRelationship(
    string SourceConceptId,
    string TargetConceptId,
    RelationshipType Type,
    double? Confidence,
    List<Guid> SourceChunks);

/// <summary>One chunk's raw knowledge fragment together with the traceability the fragment itself does not carry: its chunk.</summary>
/// <param name="ChunkId">Owning chunk id (ChunkKnowledgeEntity.ChunkId — see KnowledgeModels.cs).</param>
/// <param name="ChunkIndex">Zero-based chunk order inside the book.</param>
/// <param name="Fragment">The extracted fragment.</param>
public sealed record ChunkFragment(Guid ChunkId, int ChunkIndex, KnowledgeFragment Fragment);

/// <summary>
/// Outcome of one concept resolution run over a book (knowledge-graph.md: Concept Resolution).
/// </summary>
/// <param name="Concepts">Canonical concepts in first-seen order. Every id is a stable hash of the normalized name.</param>
/// <param name="Relationships">Fragment relationships whose both endpoints resolved to canonical concepts, in chunk order.</param>
/// <param name="Fragments">Every chunk fragment with a knowledge row, in chunk order — the graph builder's source information.</param>
/// <param name="ConceptIdByResolvedKey">Maps every resolved concept key (normalized name after alias resolution) to its canonical concept id — the graph builder's lookup for fragment-level concept references.</param>
/// <param name="UnresolvedRelationships">Fragment relationships dropped because an endpoint did not resolve to a canonical concept.</param>
/// <param name="SelfRelationships">Resolved relationships dropped because source and target were the same concept (the graph builder rejects self-edges).</param>
public sealed record ConceptResolutionResult(
    IReadOnlyList<CanonicalConcept> Concepts,
    IReadOnlyList<ResolvedRelationship> Relationships,
    IReadOnlyList<ChunkFragment> Fragments,
    IReadOnlyDictionary<string, string> ConceptIdByResolvedKey,
    int UnresolvedRelationships,
    int SelfRelationships);

/// <summary>
/// The concept resolution stage (issue: Implement Concept Resolution &amp; Knowledge Graph Construction):
/// merges duplicate raw <see cref="Concept"/> observations from persisted ChunkKnowledge fragments into
/// canonical concepts. Deterministic — no LLM involvement (knowledge-graph.md: "The LLM is not involved").
/// </summary>
public interface IConceptResolutionService
{
    /// <summary>
    /// Loads every ChunkKnowledge row of a book (in chunk order) and resolves its concept observations:
    /// normalization → exact match → alias match → optional embedding similarity. Also resolves fragment
    /// relationships to canonical concept ids; relationships with unresolvable endpoints are dropped and counted.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The book does not exist in this workspace.</exception>
    Task<ConceptResolutionResult> ResolveBookAsync(Guid bookId, CancellationToken cancellationToken = default);
}