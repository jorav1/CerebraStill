using CerebraStill.Models;
using CerebraStill.Services.Knowledge.Abstractions;

namespace CerebraStill.Services.Knowledge;

/// <inheritdoc/>
public sealed class GraphAnalysisService : IGraphAnalysisService
{
    // shortcut: betweenness centrality and community detection are not implemented (the issue does not
    // require them); add them here if distillation quality demands it.

    private readonly DistillationSettings _settings;

    /// <param name="settings">Tunables (damping factor, iteration count, dependency edge types).</param>
    public GraphAnalysisService(DistillationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <inheritdoc/>
    public GraphAnalysisResult Analyze(KnowledgeGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var nodes = graph.Nodes ?? [];
        var edges = graph.Edges ?? [];
        if (nodes.Count == 0)
            return new GraphAnalysisResult { ComponentCount = 0 };

        // Every iteration runs in stable id order — dictionary/HashSet order is unspecified.
        var nodeIds = nodes.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        var nodeById = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var typeById = nodeById.ToDictionary(kv => kv.Key, kv => kv.Value.Type, StringComparer.Ordinal);

        // Undirected adjacency (each edge links both endpoints); edges with unknown endpoints are skipped
        // so analysis never crashes on a malformed graph.
        var adjacency = nodeIds.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var edge in edges)
        {
            if (!adjacency.ContainsKey(edge.Source) || !adjacency.ContainsKey(edge.Target))
                continue;
            adjacency[edge.Source].Add(edge.Target);
            adjacency[edge.Target].Add(edge.Source);
        }

        var componentIds = ComputeComponents(nodeIds, adjacency);
        var degreeCentralityDenominator = Math.Max(1, nodeIds.Count - 1);
        var pageRank = ComputePageRank(nodeIds, adjacency);
        var dependencyDepth = ComputeDependencyDepth(nodeIds, edges);

        // Theme membership: Contains edges whose source node is a Theme node (0 in graphs without themes).
        var themeMembership = nodeIds.ToDictionary(id => id, _ => 0);
        foreach (var edge in edges)
        {
            if (edge.Type != RelationshipType.Contains)
                continue;
            if (typeById.TryGetValue(edge.Source, out var sourceType) && sourceType == GraphNodeType.Theme
                && themeMembership.ContainsKey(edge.Target))
                themeMembership[edge.Target]++;
        }

        var analyses = new Dictionary<string, NodeAnalysis>(StringComparer.Ordinal);
        foreach (var id in nodeIds)
        {
            var node = nodeById[id];
            analyses[id] = new NodeAnalysis(
                NodeId: id,
                Degree: adjacency[id].Count,
                DegreeCentrality: adjacency[id].Count / (double)degreeCentralityDenominator,
                PageRank: pageRank[id],
                ComponentId: componentIds[id],
                DependencyDepth: dependencyDepth[id],
                SourceReferenceCount: node.SourceReferences?.Count ?? 0,
                ThemeMembershipCount: themeMembership[id]);
        }

        return new GraphAnalysisResult
        {
            NodeAnalyses = analyses,
            ComponentCount = componentIds.Values.Distinct().Count(),
        };
    }

    /// <summary>
    /// Connected components over the undirected view. Component ids are assigned in stable id order
    /// (the component containing the smallest unvisited id gets the next index), so results are deterministic.
    /// </summary>
    private static Dictionary<string, int> ComputeComponents(List<string> nodeIds, Dictionary<string, HashSet<string>> adjacency)
    {
        var componentIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var componentIndex = 0;
        foreach (var start in nodeIds)
        {
            if (componentIds.ContainsKey(start))
                continue;
            var queue = new Queue<string>();
            queue.Enqueue(start);
            componentIds[start] = componentIndex;
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var neighbor in adjacency[current].OrderBy(n => n, StringComparer.Ordinal))
                {
                    if (componentIds.ContainsKey(neighbor))
                        continue;
                    componentIds[neighbor] = componentIndex;
                    queue.Enqueue(neighbor);
                }
            }
            componentIndex++;
        }
        return componentIds;
    }

    /// <summary>
    /// PageRank with configurable damping and a fixed iteration count, iterating nodes in stable id order;
    /// scores are normalized at the end so they sum to 1. Dead-end rank is redistributed uniformly (standard variant).
    /// </summary>
    private Dictionary<string, double> ComputePageRank(List<string> nodeIds, Dictionary<string, HashSet<string>> adjacency)
    {
        var damping = _settings.DampingFactor;
        var rank = nodeIds.ToDictionary(id => id, _ => 1.0 / nodeIds.Count);

        for (var iteration = 0; iteration < _settings.PageRankIterations; iteration++)
        {
            var next = nodeIds.ToDictionary(id => id, _ => (1.0 - damping) / nodeIds.Count);
            foreach (var id in nodeIds)
            {
                var links = adjacency[id];
                if (links.Count == 0)
                {
                    // Dead end: redistribute this node's rank uniformly over all nodes.
                    var share = rank[id] / nodeIds.Count;
                    foreach (var target in nodeIds)
                        next[target] += damping * share;
                }
                else
                {
                    var share = damping * rank[id] / links.Count;
                    foreach (var target in links.OrderBy(n => n, StringComparer.Ordinal))
                        next[target] += share;
                }
            }
            rank = next;
        }

        // Normalize so scores sum to 1 (guard: floating-point sums are always > 0 here).
        var total = rank.Values.Sum();
        if (total > 0)
            foreach (var id in nodeIds)
                rank[id] /= total;
        return rank;
    }

    /// <summary>
    /// Dependency depth: longest chain of dependency edges below each node (a node with no dependency
    /// targets is 0; a node depending only on depth-d nodes is d+1). Computed by topological peeling over
    /// dependency edges; nodes caught in dependency cycles get a deterministic fallback depth of 0.
    /// </summary>
    private Dictionary<string, int> ComputeDependencyDepth(List<string> nodeIds, List<GraphEdge> edges)
    {
        // dependencyTargets[id] = ids this node DependsOn; dependents[target] = ids that DependOn target.
        var dependencyTargets = nodeIds.ToDictionary(id => id, _ => new List<string>());
        var dependents = nodeIds.ToDictionary(id => id, _ => new List<string>());
        foreach (var edge in edges)
        {
            if (!_settings.DependencyEdgeTypes.Contains(edge.Type))
                continue;
            if (!dependencyTargets.ContainsKey(edge.Source) || !dependencyTargets.ContainsKey(edge.Target))
                continue;
            dependencyTargets[edge.Source].Add(edge.Target);
            dependents[edge.Target].Add(edge.Source);
        }

        var depth = nodeIds.ToDictionary(id => id, _ => -1); // -1 = not yet resolved
        var unresolvedTargets = nodeIds.ToDictionary(id => id, nodeId => dependencyTargets[nodeId].Count);
        var queue = new Queue<string>(nodeIds.Where(id => unresolvedTargets[id] == 0)); // stable id order
        foreach (var id in queue)
            depth[id] = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var dependent in dependents[current].OrderBy(d => d, StringComparer.Ordinal))
            {
                // depth[dependent] is the max over its resolved targets plus one.
                depth[dependent] = Math.Max(depth[dependent], depth[current] + 1);
                if (--unresolvedTargets[dependent] == 0)
                    queue.Enqueue(dependent);
            }
        }

        // Cycle fallback: nodes never resolved (inside or downstream of a DependsOn cycle) get depth 0.
        foreach (var id in nodeIds)
            if (depth[id] < 0)
                depth[id] = 0;
        return depth;
    }
}