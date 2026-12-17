using System.Globalization;
using CerebraStill.Models;
using CerebraStill.Services.Knowledge.Abstractions;

namespace CerebraStill.Services.Knowledge;

/// <inheritdoc/>
public sealed class GraphBuilder : IGraphBuilder
{
    /// <summary>Builds the Concept graph — see <see cref="IGraphBuilder.BuildConceptGraph"/>.</summary>
    public KnowledgeGraph BuildConceptGraph(Guid bookId, ConceptResolutionResult resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);

        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        var edgeIds = new HashSet<string>(StringComparer.Ordinal);

        // Normalized surface form (canonical name + aliases) → concept id, for term/text lookups.
        var conceptIdBySurface = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var concept in resolution.Concepts)
        {
            foreach (var surface in new[] { concept.Name }.Concat(concept.Aliases))
                conceptIdBySurface.TryAdd(ConceptResolutionService.NormalizeName(surface), concept.Id);

            nodes.Add(new GraphNode
            {
                Id = concept.Id,
                Type = GraphNodeType.Concept,
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["name"] = concept.Name,
                    ["occurrences"] = concept.OccurrenceCount.ToString(CultureInfo.InvariantCulture),
                },
                SourceReferences = concept.SourceChunks.Select(id => id.ToString()).ToList(),
            });
            if (concept.Description is { } description)
                nodes[^1].Properties!["description"] = description;
            if (concept.Confidence is { } confidence)
                nodes[^1].Properties!["confidence"] = confidence.ToString("R", CultureInfo.InvariantCulture);
            if (concept.Aliases.Count > 0)
                nodes[^1].Properties!["aliases"] = string.Join(", ", concept.Aliases);
        }

        // Item nodes and their typed edges, in chunk order then item order — fully deterministic.
        foreach (var fragment in resolution.Fragments)
        {
            var chunkRef = fragment.ChunkId.ToString();

            foreach (var (index, claim) in (fragment.Fragment.Claims ?? []).Index())
            {
                var node = AddItemNode(nodes, "claim", fragment.ChunkId, index, GraphNodeType.Claim, chunkRef);
                node.Properties!["text"] = claim.Text ?? "";
                AddConfidence(node, claim.Confidence);
                AddReferencesEdges(edges, edgeIds, node, chunkRef, claim.Text ?? "", conceptIdBySurface);
            }

            foreach (var (index, definition) in (fragment.Fragment.Definitions ?? []).Index())
            {
                var node = AddItemNode(nodes, "definition", fragment.ChunkId, index, GraphNodeType.Definition, chunkRef);
                node.Properties!["term"] = definition.Term ?? "";
                node.Properties!["text"] = definition.Text ?? "";
                AddConfidence(node, definition.Confidence);

                // A definition whose term resolves to a canonical concept defines that concept.
                if (TryResolveTerm(definition.Term, resolution, conceptIdBySurface, out var conceptId))
                    AddEdge(edges, edgeIds, node.Id, conceptId, RelationshipType.Defines, chunkRef);
            }

            foreach (var (index, example) in (fragment.Fragment.Examples ?? []).Index())
            {
                var node = AddItemNode(nodes, "example", fragment.ChunkId, index, GraphNodeType.Example, chunkRef);
                node.Properties!["text"] = example.Text ?? "";
                AddConfidence(node, example.Confidence);
                AddReferencesEdges(edges, edgeIds, node, chunkRef, example.Text ?? "", conceptIdBySurface);
            }

            foreach (var (index, entity) in (fragment.Fragment.Entities ?? []).Index())
            {
                var node = AddItemNode(nodes, "entity", fragment.ChunkId, index, GraphNodeType.Entity, chunkRef);
                node.Properties!["name"] = entity.Name ?? "";
                if (entity.Kind is { } kind)
                    node.Properties!["kind"] = kind;
                AddConfidence(node, entity.Confidence);
                AddReferencesEdges(edges, edgeIds, node, chunkRef, entity.Name ?? "", conceptIdBySurface);
            }

            foreach (var (index, question) in (fragment.Fragment.Questions ?? []).Index())
            {
                var node = AddItemNode(nodes, "question", fragment.ChunkId, index, GraphNodeType.Question, chunkRef);
                node.Properties!["text"] = question.Text ?? "";
                AddConfidence(node, question.Confidence);
                AddReferencesEdges(edges, edgeIds, node, chunkRef, question.Text ?? "", conceptIdBySurface);
            }
        }

        // Resolved relationships become typed edges between canonical concept nodes. The resolver already
        // merged duplicates by (source, target, type), so these are unique; weight mirrors confidence.
        foreach (var relationship in resolution.Relationships)
            AddEdge(edges, edgeIds, relationship.SourceConceptId, relationship.TargetConceptId, relationship.Type,
                string.Join(", ", relationship.SourceChunks.Select(id => id.ToString())), relationship.Confidence);

        var graph = new GraphData { Nodes = nodes, Edges = edges, Metadata = Metadata(bookId) };
        Validate(graph);
        return graph;
    }

    /// <inheritdoc/>
    public KnowledgeGraph BuildStructuralGraph(Guid bookId, string bookTitle, IReadOnlyList<StructuralChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        var bookRef = bookId.ToString();
        var nodes = new List<GraphNode>
        {
            new()
            {
                Id = StableId.For("book", bookRef),
                Type = GraphNodeType.Book,
                Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = bookTitle },
                SourceReferences = [bookRef],
            },
        };
        var edges = new List<GraphEdge>();
        var edgeIds = new HashSet<string>(StringComparer.Ordinal);

        var previousChunkId = (string?)null;
        foreach (var chunk in chunks.OrderBy(c => c.ChunkIndex)) // ChunkIndex order is the document order.
        {
            var chunkRef = chunk.ChunkId.ToString();
            nodes.Add(new GraphNode
            {
                Id = StableId.For("chunk", chunkRef),
                Type = GraphNodeType.Chunk,
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["index"] = chunk.ChunkIndex.ToString(CultureInfo.InvariantCulture),
                },
                SourceReferences = [chunkRef],
            });
            AddEdge(edges, edgeIds, nodes[0].Id, StableId.For("chunk", chunkRef), RelationshipType.Contains, chunkRef);

            if (previousChunkId != null)
                AddEdge(edges, edgeIds, previousChunkId, StableId.For("chunk", chunkRef), RelationshipType.Precedes, chunkRef);
            previousChunkId = StableId.For("chunk", chunkRef);
        }

        var graph = new GraphData { Nodes = nodes, Edges = edges, Metadata = Metadata(bookId) };
        Validate(graph);
        return graph;
    }

    /// <inheritdoc/>
    public KnowledgeGraph BuildThemeGraph(Guid bookId, ConceptResolutionResult resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);

        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        var edgeIds = new HashSet<string>(StringComparer.Ordinal);

        // Theme nodes: deduplicated by normalized name; the first-seen surface form is the canonical name.
        var themeNodeByKey = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        foreach (var fragment in resolution.Fragments)
        foreach (var theme in fragment.Fragment.Themes ?? [])
        {
            if (string.IsNullOrWhiteSpace(theme.Name))
                continue;
            var key = ConceptResolutionService.NormalizeName(theme.Name);
            if (themeNodeByKey.ContainsKey(key))
                continue;

            var node = new GraphNode
            {
                Id = StableId.For("theme", key),
                Type = GraphNodeType.Theme,
                Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = theme.Name.Trim() },
                SourceReferences = [fragment.ChunkId.ToString()],
            };
            if (theme.Description is { } description)
                node.Properties!["description"] = description;
            if (theme.Confidence is { } confidence)
                node.Properties!["confidence"] = confidence.ToString("R", CultureInfo.InvariantCulture);
            themeNodeByKey[key] = node;
            nodes.Add(node);
        }

        // Canonical concept nodes — the theme graph organizes concepts, it does not replace them.
        foreach (var concept in resolution.Concepts)
            nodes.Add(new GraphNode
            {
                Id = concept.Id,
                Type = GraphNodeType.Concept,
                Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = concept.Name },
                SourceReferences = concept.SourceChunks.Select(id => id.ToString()).ToList(),
            });

        // Contains: theme → concept when a concept observation appears in a fragment carrying the theme.
        // RelatedTo: between themes co-occurring in one fragment; endpoints ordered by id for determinism.
        var relatedSeen = new HashSet<string>(StringComparer.Ordinal); // "firstId|secondId" pairs, ordinal-ordered.
        foreach (var fragment in resolution.Fragments)
        {
            var fragmentThemes = (fragment.Fragment.Themes ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                .Select(t => themeNodeByKey[ConceptResolutionService.NormalizeName(t.Name!)])
                .DistinctBy(n => n.Id)
                .ToList();
            if (fragmentThemes.Count == 0)
                continue;

            var chunkRef = fragment.ChunkId.ToString();
            var fragmentConcepts = (fragment.Fragment.Concepts ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => TryResolveTerm(c.Name, resolution, null, out var id) ? id : null)
                .Where(id => id != null)
                .Select(id => id!)
                .Distinct()
                .ToList();

            foreach (var theme in fragmentThemes)
            {
                foreach (var conceptId in fragmentConcepts)
                    AddEdge(edges, edgeIds, theme.Id, conceptId, RelationshipType.Contains, chunkRef);

                for (var i = 0; i < fragmentThemes.Count; i++)
                for (var j = i + 1; j < fragmentThemes.Count; j++)
                {
                    var (first, second) = string.CompareOrdinal(fragmentThemes[i].Id, fragmentThemes[j].Id) <= 0
                        ? (fragmentThemes[i].Id, fragmentThemes[j].Id)
                        : (fragmentThemes[j].Id, fragmentThemes[i].Id);
                    if (relatedSeen.Add($"{first}|{second}"))
                        AddEdge(edges, edgeIds, first, second, RelationshipType.RelatedTo, chunkRef);
                }
            }
        }

        var graph = new GraphData { Nodes = nodes, Edges = edges, Metadata = Metadata(bookId) };
        Validate(graph);
        return graph;
    }

    /// <inheritdoc/>
    public void Validate(KnowledgeGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var problems = new List<string>();
        var nodeIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in graph.Nodes ?? [])
        {
            if (string.IsNullOrWhiteSpace(node.Id))
                problems.Add("node with empty id");
            else if (!nodeIds.Add(node.Id))
                problems.Add($"duplicate node id '{node.Id}'");
            if (!Enum.IsDefined(node.Type))
                problems.Add($"node '{node.Id}' has undefined type '{node.Type}'");
            if (node.SourceReferences is null || node.SourceReferences.Count == 0)
                problems.Add($"node '{node.Id}' has no source references (traceability is mandatory)");
        }

        var edgeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges ?? [])
        {
            if (string.IsNullOrWhiteSpace(edge.Id))
                problems.Add("edge with empty id");
            else if (!edgeIds.Add(edge.Id))
                problems.Add($"duplicate edge id '{edge.Id}'");
            if (!Enum.IsDefined(edge.Type))
                problems.Add($"edge '{edge.Id}' has undefined type '{edge.Type}'");
            if (edge.Source == edge.Target)
                problems.Add($"edge '{edge.Id}' is a self-reference");
            if (!nodeIds.Contains(edge.Source))
                problems.Add($"edge '{edge.Id}' references missing source node '{edge.Source}'");
            if (!nodeIds.Contains(edge.Target))
                problems.Add($"edge '{edge.Id}' references missing target node '{edge.Target}'");
            if (edge.SourceReferences is null || edge.SourceReferences.Count == 0)
                problems.Add($"edge '{edge.Id}' has no source references (traceability is mandatory)");
        }

        if (problems.Count > 0)
            throw new GraphValidationException($"Graph failed validation ({problems.Count} violation(s)): " + string.Join("; ", problems));
    }

    // ---------- deterministic construction helpers ----------

    private static Dictionary<string, string> Metadata(Guid bookId) => new(StringComparer.Ordinal)
    {
        ["bookId"] = bookId.ToString(),
    };

    private static GraphNode AddItemNode(List<GraphNode> nodes, string idPrefix, Guid chunkId, int index, GraphNodeType type, string chunkRef)
    {
        // Ids derive from stable inputs only (chunk id + ordinal) — never GUIDs or time values.
        var node = new GraphNode
        {
            Id = StableId.For(idPrefix, $"{chunkId}:{index}"),
            Type = type,
            Properties = new Dictionary<string, string>(StringComparer.Ordinal),
            SourceReferences = [chunkRef],
        };
        nodes.Add(node);
        return node;
    }

    private static void AddConfidence(GraphNode node, double? confidence)
    {
        if (confidence is { } value)
            node.Properties!["confidence"] = value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static void AddEdge(List<GraphEdge> edges, HashSet<string> edgeIds, string source, string target,
        RelationshipType type, string sourceReference, double? confidence = null)
    {
        var id = StableId.For("edge", $"{source}|{target}|{type}");
        if (!edgeIds.Add(id))
            return; // duplicate edge — the first occurrence wins, deterministically.
        edges.Add(new GraphEdge
        {
            Id = id,
            Source = source,
            Target = target,
            Type = type,
            Weight = confidence ?? 1.0,
            Confidence = confidence,
            SourceReferences = [sourceReference],
        });
    }

    /// <summary>
    /// Adds References edges from an item node to every canonical concept whose normalized name or alias
    /// appears as whole tokens in the item's normalized text (punctuation-insensitive, no substring noise).
    /// </summary>
    private static void AddReferencesEdges(List<GraphEdge> edges, HashSet<string> edgeIds, GraphNode node, string chunkRef,
        string text, Dictionary<string, string> conceptIdBySurface)
    {
        var textTokens = Tokenize(ConceptResolutionService.NormalizeName(text));
        if (textTokens.Length == 0)
            return;

        foreach (var surface in conceptIdBySurface.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var conceptId = conceptIdBySurface[surface];
            if (node.Id == conceptId)
                continue;
            if (ContainsTokens(textTokens, Tokenize(surface)))
                AddEdge(edges, edgeIds, node.Id, conceptId, RelationshipType.References, chunkRef);
        }
    }

    private static bool TryResolveTerm(string? term, ConceptResolutionResult resolution, Dictionary<string, string>? conceptIdBySurface, out string conceptId)
    {
        conceptId = "";
        if (string.IsNullOrWhiteSpace(term))
            return false;
        var normalized = ConceptResolutionService.NormalizeName(term.Trim());
        if (resolution.ConceptIdByResolvedKey.TryGetValue(normalized, out conceptId!))
            return true;
        return conceptIdBySurface != null && conceptIdBySurface.TryGetValue(normalized, out conceptId!);
    }

    private static string[] Tokenize(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>True when the key's tokens appear as a contiguous run inside the text's tokens.</summary>
    private static bool ContainsTokens(string[] textTokens, string[] keyTokens)
    {
        if (keyTokens.Length == 0 || keyTokens.Length > textTokens.Length)
            return false;
        for (var start = 0; start <= textTokens.Length - keyTokens.Length; start++)
        {
            var matched = true;
            for (var offset = 0; offset < keyTokens.Length; offset++)
            {
                if (!string.Equals(textTokens[start + offset], keyTokens[offset], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
                return true;
        }
        return false;
    }

}