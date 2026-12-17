using System.Text;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Services.Knowledge;

/// <inheritdoc/>
public sealed class ConceptResolutionService : IConceptResolutionService
{
    /// <summary>
    /// Similarity at or above which two distinct resolved keys are merged by the optional embedding step.
    /// Never reached with the default <see cref="NoOpEmbeddingSimilarity"/> (it always reports 0.0).
    /// </summary>
    public const double EmbeddingMergeThreshold = 0.92;

    /// <summary>
    /// Built-in alias seed (resolution step 3): normalized alias → normalized canonical target, both sides
    /// already passed through <see cref="NormalizeName"/>. The repository has no alias data source, so this
    /// minimal explicit map is the deterministic alias data; extend it deliberately, never LLM-derived.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AliasMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AI"] = "ARTIFICIAL INTELLIGENCE",
        ["ML"] = "MACHINE LEARNING",
    };

    private readonly IDatabaseService _database;
    private readonly IEmbeddingSimilarity _embeddings;

    public ConceptResolutionService(IDatabaseService database, IEmbeddingSimilarity embeddings)
    {
        _database = database;
        _embeddings = embeddings;
    }

    /// <summary>
    /// Concept-name normalization (step 1): trim, collapse whitespace, case-fold (upper invariant), strip
    /// punctuation and symbols — letters, digits and single spaces survive. Deliberately NOT TextNormalizer,
    /// whose normalization is page-text specific.
    /// </summary>
    internal static string NormalizeName(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && builder.Length > 0)
                    builder.Append(' ');
                pendingSpace = false;
                builder.Append(char.ToUpperInvariant(ch));
            }
            else
            {
                pendingSpace = builder.Length > 0;
            }
        }
        return builder.ToString();
    }

    /// <summary>Maps a normalized name through the alias map to its canonical target key, guarding against alias cycles.</summary>
    internal static string ResolveAlias(string normalizedKey)
    {
        var key = normalizedKey;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (AliasMap.TryGetValue(key, out var target) && visited.Add(key))
            key = target;
        return key;
    }

    /// <inheritdoc/>
    public async Task<ConceptResolutionResult> ResolveBookAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        if (!await context.Books.AsNoTracking().AnyAsync(b => b.Id == bookId, cancellationToken))
            throw new KeyNotFoundException($"Book {bookId} does not exist in this workspace.");

        // ChunkIndex order is the deterministic processing order — everything downstream inherits it.
        var chunks = await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(cancellationToken);
        var chunkOrder = chunks.Select((c, i) => (c.Id, Index: i)).ToDictionary(x => x.Id, x => x.Index);
        var chunkIds = chunks.Select(c => c.Id).ToList();

        var rows = await context.ChunkKnowledge.AsNoTracking()
            .Where(k => chunkIds.Contains(k.ChunkId))
            .ToListAsync(cancellationToken);

        // Fragments never carry their chunk id (KnowledgeModels.cs) — traceability comes from the owning row.
        var fragments = rows
            .Where(r => r.Knowledge != null)
            .Select(r => new ChunkFragment(r.ChunkId, chunkOrder[r.ChunkId], r.Knowledge!))
            .OrderBy(f => f.ChunkIndex)
            .ToList();

        // Steps 1–2: normalize every concept observation and group by its (alias-resolved) key — exact matching.
        var observations = new List<Observation>();
        var order = 0;
        foreach (var fragment in fragments)
        foreach (var concept in fragment.Fragment.Concepts ?? [])
        {
            if (string.IsNullOrWhiteSpace(concept.Name))
                continue; // extraction validation rejects nameless concepts; defensive skip keeps resolution total.
            var surface = concept.Name.Trim();
            observations.Add(new Observation(surface, ResolveAlias(NormalizeName(surface)), fragment.ChunkId, concept.Description, concept.Confidence, order++));
        }

        var bucketKeys = new List<string>(); // first-seen order — the deterministic backbone.
        var buckets = new Dictionary<string, List<Observation>>(StringComparer.Ordinal);
        foreach (var observation in observations)
        {
            if (!buckets.TryGetValue(observation.Key, out var bucket))
            {
                bucket = new List<Observation>();
                buckets[observation.Key] = bucket;
                bucketKeys.Add(observation.Key);
            }
            bucket.Add(observation);
        }

        // Step 4 (optional): merge distinct resolved keys whose embedding similarity reaches the threshold.
        // Inert with the default no-op stub; a real implementation can only merge, never reorder, the keys.
        var anchors = new List<string>();
        var anchorOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in bucketKeys)
        {
            var anchor = anchors.FirstOrDefault(existing => _embeddings.Similarity(key, existing) >= EmbeddingMergeThreshold);
            if (anchor == null)
                anchors.Add(key); // new anchor — first-seen order is preserved by appending in key order.
            anchorOf[key] = anchor ?? key;
        }

        // Merge every bucket's observations into its anchor bucket (anchor order = first-seen key order).
        var merged = new List<MergedBucket>();
        var mergedIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in bucketKeys)
        {
            var anchor = anchorOf[key];
            if (!mergedIndex.TryGetValue(anchor, out var index))
            {
                index = merged.Count;
                mergedIndex[anchor] = index;
                merged.Add(new MergedBucket(anchor, new List<Observation>()));
            }
            merged[index].Observations.AddRange(buckets[key]);
        }

        // Canonical concepts: deterministic surface selection, aggregated counts/confidence/chunks, stable ids.
        var concepts = new List<CanonicalConcept>();
        var conceptIdByAnchor = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bucket in merged)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstSeen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var observation in bucket.Observations)
            {
                counts[observation.Surface] = counts.GetValueOrDefault(observation.Surface) + 1;
                firstSeen.TryAdd(observation.Surface, observation.Order);
            }

            // Tie-break rules (all deterministic): most frequent surface form, then longest, then first seen.
            var canonical = counts.Keys
                .OrderByDescending(s => counts[s])
                .ThenByDescending(s => s.Length)
                .ThenBy(s => firstSeen[s])
                .First();

            var concept = new CanonicalConcept
            {
                Id = StableId.For("concept", bucket.Anchor),
                Name = canonical,
                OccurrenceCount = bucket.Observations.Count,
                Aliases = firstSeen
                    .Where(pair => pair.Key != canonical)
                    .OrderBy(pair => pair.Value)
                    .Select(pair => pair.Key)
                    .ToList(),
                Description = bucket.Observations.Select(o => o.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)),
                Confidence = AverageOrNull(bucket.Observations.Select(o => o.Confidence)),
                SourceChunks = bucket.Observations.Select(o => o.ChunkId).Distinct().ToList(),
            };
            concepts.Add(concept);
            conceptIdByAnchor[bucket.Anchor] = concept.Id;
        }

        // Every resolved key (including embedding-merged non-anchor keys) maps to its canonical concept id.
        var conceptIdByResolvedKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in bucketKeys)
            if (conceptIdByAnchor.TryGetValue(anchorOf[key], out var conceptId))
                conceptIdByResolvedKey[key] = conceptId;

        // Relationship resolution: map fragment endpoints through the same normalization/alias/canonical lookup.
        var relationships = new List<ResolvedRelationship>();
        var byEndpoints = new Dictionary<(string Source, string Target, RelationshipType Type), ResolvedRelationship>();
        var unresolved = 0;
        var selfRelationships = 0;
        foreach (var fragment in fragments)
        foreach (var relationship in fragment.Fragment.Relationships ?? [])
        {
            if (!TryResolveConcept(relationship.Source, conceptIdByResolvedKey, out var sourceId)
                || !TryResolveConcept(relationship.Target, conceptIdByResolvedKey, out var targetId)
                || !Enum.IsDefined(relationship.Type))
            {
                unresolved++;
                continue;
            }
            if (sourceId == targetId)
            {
                selfRelationships++; // the graph builder rejects self-edges; never emit one.
                continue;
            }

            var endpoints = (sourceId, targetId, relationship.Type);
            if (byEndpoints.TryGetValue(endpoints, out var existing))
            {
                if (!existing.SourceChunks.Contains(fragment.ChunkId))
                    existing.SourceChunks.Add(fragment.ChunkId);
            }
            else
            {
                var resolved = new ResolvedRelationship(sourceId, targetId, relationship.Type, relationship.Confidence, [fragment.ChunkId]);
                byEndpoints[endpoints] = resolved;
                relationships.Add(resolved);
            }
        }

        return new ConceptResolutionResult(concepts, relationships, fragments, conceptIdByResolvedKey, unresolved, selfRelationships);
    }

    private static bool TryResolveConcept(string? name, IReadOnlyDictionary<string, string> conceptIdByResolvedKey, out string conceptId)
    {
        conceptId = "";
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return conceptIdByResolvedKey.TryGetValue(ResolveAlias(NormalizeName(name.Trim())), out conceptId!);
    }

    private static double? AverageOrNull(IEnumerable<double?> values)
    {
        var present = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return present.Count == 0 ? null : present.Average();
    }

    /// <summary>One raw concept observation with everything resolution needs; Order is the global first-seen sequence number.</summary>
    private sealed record Observation(string Surface, string Key, Guid ChunkId, string? Description, double? Confidence, int Order);

    /// <summary>All observations of one canonical concept, in global first-seen order.</summary>
    private sealed record MergedBucket(string Anchor, List<Observation> Observations);
}