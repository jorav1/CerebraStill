namespace CerebraStill.Models;

/// <summary>
/// A concept after resolution (knowledge-graph.md: Canonical Concepts): the merged, canonical form of
/// every raw <see cref="Concept"/> observation that referred to the same underlying idea.
/// Produced deterministically by IConceptResolutionService — the Id is a stable hash of the normalized
/// canonical name, so the same book data always yields the same ids.
/// </summary>
public sealed class CanonicalConcept
{
    /// <summary>Deterministic id: "concept-" plus a stable hash of the normalized canonical name.</summary>
    public string Id { get; set; } = "";

    /// <summary>The canonical surface form chosen by the resolver's deterministic tie-break rules.</summary>
    public string Name { get; set; } = "";

    /// <summary>Every other surface form observed for this concept, in first-seen order. Never contains Name.</summary>
    public List<string> Aliases { get; set; } = new();

    /// <value>null when no observation carried a description.</value>
    public string? Description { get; set; }

    /// <summary>Mean confidence across all merged observations; null when none carried a confidence.</summary>
    public double? Confidence { get; set; }

    /// <summary>How many raw concept observations were merged into this canonical concept.</summary>
    public int OccurrenceCount { get; set; }

    /// <summary>Ids of the chunks this concept was observed in, in chunk order. Source traceability.</summary>
    public List<Guid> SourceChunks { get; set; } = new();
}