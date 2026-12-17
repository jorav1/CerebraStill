namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>
/// Optional step 4 of concept resolution (knowledge-graph.md: Concept Resolution): similarity between two
/// normalized concept names in [0, 1]. Embeddings are never mandatory — resolution works end-to-end without
/// them, and the default <see cref="NoOpEmbeddingSimilarity"/> never merges anything.
/// </summary>
public interface IEmbeddingSimilarity
{
    /// <param name="a">A normalized concept name (see ConceptResolutionService.NormalizeName).</param>
    /// <param name="b">Another normalized concept name.</param>
    /// <returns>Similarity in [0, 1]; 0.0 means "no opinion" — the names are not merged on this signal.</returns>
    double Similarity(string a, string b);
}

/// <summary>
/// The no-op default embedding stub: always reports 0.0, so embedding-based merging never fires.
/// Replaced by a real embedding implementation only when one exists — resolution must not depend on it.
/// </summary>
public sealed class NoOpEmbeddingSimilarity : IEmbeddingSimilarity
{
    public double Similarity(string a, string b) => 0.0;
}