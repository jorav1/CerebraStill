using CerebraStill.Models;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Distillation.Abstractions;

namespace CerebraStill.Services.Distillation;

/// <inheritdoc/>
public sealed class DistillationService : IDistillationService
{
    private readonly IGraphAnalysisService _analysis;
    private readonly IGraphBuilder _graphBuilder;
    private readonly DistillationSettings _settings;

    /// <param name="analysis">Graph analysis stage — supplies the scoring signals.</param>
    /// <param name="graphBuilder">Existing validator, reused so the distilled subgraph is checked with the same integrity rules.</param>
    /// <param name="settings">DI-registered defaults; callers may override per call.</param>
    public DistillationService(IGraphAnalysisService analysis, IGraphBuilder graphBuilder, DistillationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(graphBuilder);
        ArgumentNullException.ThrowIfNull(settings);
        _analysis = analysis;
        _graphBuilder = graphBuilder;
        _settings = settings;
    }

    /// <inheritdoc/>
    public DistillationGraph Distill(KnowledgeGraph graph, TimeSpan targetDuration, DistillationSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var config = settings ?? _settings;

        var nodes = graph.Nodes ?? [];
        var edges = graph.Edges ?? [];
        if (nodes.Count == 0)
            return new DistillationGraph { TargetDuration = targetDuration }; // empty graph → empty result, coverage 0.

        var analysis = _analysis.Analyze(graph);

        // Stable id order everywhere — no reliance on collection enumeration order.
        var nodeIds = nodes.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        var nodeById = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var typeById = nodeById.ToDictionary(kv => kv.Key, kv => kv.Value.Type, StringComparer.Ordinal);

        var wordsById = nodeIds.ToDictionary(id => id, id => EstimateWordCount(nodeById[id], config.DefaultWordsPerNode));

        // Importance = weighted sum of per-signal values, each normalized by the graph's maximum so the
        // weights stay comparable across signals of different scales. Every weight comes from settings.
        var maxPageRank = analysis.NodeAnalyses.Values.Max(a => a.PageRank);
        var maxDegree = analysis.NodeAnalyses.Values.Max(a => a.Degree);
        var maxSourceFrequency = analysis.NodeAnalyses.Values.Max(a => a.SourceReferenceCount);
        var maxThemeMembership = analysis.NodeAnalyses.Values.Max(a => a.ThemeMembershipCount);
        var maxDependencyDepth = analysis.NodeAnalyses.Values.Max(a => a.DependencyDepth);

        var scores = nodeIds.ToDictionary(id => id, id =>
        {
            var a = analysis.NodeAnalyses[id];
            return config.CentralityWeight * Normalize(a.PageRank, maxPageRank)
                 + config.RelationshipWeight * Normalize(a.Degree, maxDegree)
                 + config.SourceFrequencyWeight * Normalize(a.SourceReferenceCount, maxSourceFrequency)
                 + config.ThemeWeight * Normalize(a.ThemeMembershipCount, maxThemeMembership)
                 + config.DependencyWeight * Normalize(a.DependencyDepth, maxDependencyDepth);
        });

        // Selection: protected node types first (they consume budget and are never dropped), then
        // highest-importance nodes while they fit the word budget. Ties break on node id (ordinal).
        var targetWords = targetDuration.TotalMinutes * config.WordsPerMinute;
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var usedWords = 0;

        foreach (var id in nodeIds.Where(id => config.ProtectedNodeTypes.Contains(typeById[id]))
                     .OrderByDescending(id => scores[id]).ThenBy(id => id, StringComparer.Ordinal))
        {
            selected.Add(id);
            usedWords += wordsById[id];
        }

        foreach (var id in nodeIds.Where(id => !selected.Contains(id))
                     .OrderByDescending(id => scores[id]).ThenBy(id => id, StringComparer.Ordinal))
        {
            if (usedWords + wordsById[id] > targetWords)
                continue;
            selected.Add(id);
            usedWords += wordsById[id];
        }

        // Dependency preservation overrides the budget: transitively retain every prerequisite of a
        // selected node, even if this pushes the estimate past the target (docs: Dependency Preservation).
        var dependencyTargets = nodeIds.ToDictionary(id => id, _ => new List<string>());
        foreach (var edge in edges)
        {
            if (!config.DependencyEdgeTypes.Contains(edge.Type))
                continue;
            if (!dependencyTargets.ContainsKey(edge.Source) || !dependencyTargets.ContainsKey(edge.Target))
                continue;
            dependencyTargets[edge.Source].Add(edge.Target);
        }

        var frontier = new Queue<string>(selected.OrderBy(id => id, StringComparer.Ordinal));
        while (frontier.Count > 0)
        {
            var current = frontier.Dequeue();
            foreach (var prerequisite in dependencyTargets[current].OrderBy(id => id, StringComparer.Ordinal))
            {
                if (selected.Add(prerequisite))
                    frontier.Enqueue(prerequisite);
            }
        }

        // Prune edges whose endpoints are no longer both selected; originals are reused, never mutated.
        var selectedEdges = edges
            .Where(e => selected.Contains(e.Source) && selected.Contains(e.Target))
            .ToList();

        var selectedNodes = nodeIds
            .Where(selected.Contains)
            .OrderByDescending(id => scores[id]).ThenBy(id => id, StringComparer.Ordinal)
            .Select(id => nodeById[id])
            .ToList();

        var removedNodes = nodeIds.Where(id => !selected.Contains(id)).ToList();

        var totalScore = scores.Values.Sum();
        var retainedScore = scores.Where(kv => selected.Contains(kv.Key)).Sum(kv => kv.Value);

        var result = new DistillationGraph
        {
            SelectedNodes = selectedNodes,
            SelectedEdges = selectedEdges,
            ImportanceScores = scores,
            RemovedNodes = removedNodes,
            // Structured exclusion info for the omission summary (issue: What Was Left Out):
            // removedNodes is already ordinal-ordered, so ExcludedNodes stays deterministic.
            ExcludedNodes = removedNodes.Select(id => new ExcludedNodeInfo
            {
                Id = id,
                Type = typeById[id],
                ImportanceScore = scores[id],
                EstimatedWords = wordsById[id],
            }).ToList(),
            CoverageMetrics = new CoverageMetrics
            {
                CoverageRatio = totalScore > 0 ? retainedScore / totalScore : 0,
                RetainedScore = retainedScore,
                TotalScore = totalScore,
                RetainedNodeCount = selected.Count,
                TotalNodeCount = nodeIds.Count,
            },
            TargetDuration = targetDuration,
            EstimatedWordCount = selected.Sum(id => wordsById[id]),
        };

        // The distilled subgraph must be as valid as any constructed graph (no dangling edges, traceability intact).
        _graphBuilder.Validate(new GraphData { Nodes = result.SelectedNodes, Edges = result.SelectedEdges });
        return result;
    }

    /// <summary>Normalizes a signal into [0,1] by the graph's maximum; 0 when every node shares the maximum of 0.</summary>
    private static double Normalize(double value, double max) => max > 0 ? value / max : 0;

    /// <summary>
    /// Approximate spoken word count of a node: words across its property values (claim/definition/text
    /// payloads); falls back to the configured default when the node carries no text.
    /// </summary>
    private static int EstimateWordCount(GraphNode node, int fallbackWords)
    {
        if (node.Properties is null || node.Properties.Count == 0)
            return fallbackWords;
        var words = node.Properties.Values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Sum(v => v.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries).Length);
        return words > 0 ? words : fallbackWords;
    }
}