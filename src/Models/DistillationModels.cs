using System.Globalization;
using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// Configuration for the Graph Analysis and Progressive Distillation stages
/// (issue: Graph Analysis &amp; Progressive Distillation). DI-registered defaults, mirroring
/// <see cref="LlmSettings"/> — every tunable lives here so no magic constants end up in service code.
/// </summary>
public sealed class DistillationSettings
{
    /// <summary>Weight of the centrality signal (PageRank importance) in the importance score.</summary>
    public double CentralityWeight { get; init; } = 1.0;

    /// <summary>Weight of the relationship signal (node degree) in the importance score.</summary>
    public double RelationshipWeight { get; init; } = 1.0;

    /// <summary>Weight of the source-frequency signal (count of <see cref="GraphNode.SourceReferences"/>) in the importance score.</summary>
    public double SourceFrequencyWeight { get; init; } = 0.5;

    /// <summary>Weight of the theme-membership signal (Contains edges from Theme nodes) in the importance score.</summary>
    public double ThemeWeight { get; init; } = 0.5;

    /// <summary>Weight of the dependency signal (dependency depth) in the importance score.</summary>
    public double DependencyWeight { get; init; } = 0.5;

    /// <summary>
    /// Words per minute used by the duration model: TargetWords = TargetMinutes × WordsPerMinute.
    /// Default 120 is a conservative rate appropriate for understandable non-native-speaker narration.
    /// </summary>
    public double WordsPerMinute { get; init; } = 120;

    /// <summary>PageRank damping factor (standard default 0.85).</summary>
    public double DampingFactor { get; init; } = 0.85;

    /// <summary>Fixed PageRank iteration count — determinism requires a fixed number, not convergence.</summary>
    public int PageRankIterations { get; init; } = 100;

    /// <summary>Fallback spoken word count for nodes whose properties carry no text.</summary>
    public int DefaultWordsPerNode { get; init; } = 10;

    /// <summary>
    /// Node types that are always retained regardless of budget or ranking (protected knowledge:
    /// core definitions and concepts — docs/knowledge-graph.md: Dependency Preservation).
    /// </summary>
    public HashSet<GraphNodeType> ProtectedNodeTypes { get; init; } =
        [GraphNodeType.Definition, GraphNodeType.Concept];

    /// <summary>
    /// Edge types that encode prerequisites ("A DependsOn B" → B must not be removed while A remains).
    /// </summary>
    public HashSet<RelationshipType> DependencyEdgeTypes { get; init; } =
        [RelationshipType.DependsOn];
}

/// <summary>
/// Per-node metrics computed by the graph analysis stage (docs/knowledge-graph.md: Graph Analysis).
/// All values are deterministic for a given input graph.
/// </summary>
/// <param name="NodeId">The analyzed node's id.</param>
/// <param name="Degree">Undirected degree: every incident edge counts once per endpoint (in + out).</param>
/// <param name="DegreeCentrality">Degree normalized by (node count − 1); 0 for single-node graphs.</param>
/// <param name="PageRank">PageRank score normalized so all scores sum to 1.</param>
/// <param name="ComponentId">Index of the node's connected component (edges treated as undirected), assigned in stable id order.</param>
/// <param name="DependencyDepth">Longest dependency chain below this node over dependency edges (leaves are 0); nodes inside dependency cycles get 0 as a deterministic fallback.</param>
/// <param name="SourceReferenceCount">Count of the node's <see cref="GraphNode.SourceReferences"/> (source-frequency signal).</param>
/// <param name="ThemeMembershipCount">Count of Contains edges from Theme nodes pointing at this node; 0 in graphs without themes.</param>
public sealed record NodeAnalysis(
    string NodeId,
    int Degree,
    double DegreeCentrality,
    double PageRank,
    int ComponentId,
    int DependencyDepth,
    int SourceReferenceCount,
    int ThemeMembershipCount);

/// <summary>
/// Result of the graph analysis stage: per-node metrics keyed by node id plus the component count.
/// </summary>
public sealed class GraphAnalysisResult
{
    /// <summary>Per-node analysis keyed by node id (ordinal comparer). Empty for an empty graph.</summary>
    [JsonPropertyName("nodeAnalyses")]
    public IReadOnlyDictionary<string, NodeAnalysis> NodeAnalyses { get; init; } =
        new Dictionary<string, NodeAnalysis>(StringComparer.Ordinal);

    /// <summary>Number of connected components (undirected view). 0 for an empty graph.</summary>
    [JsonPropertyName("componentCount")]
    public int ComponentCount { get; init; }
}

/// <summary>
/// How much of the graph's important knowledge a distillation retained
/// (docs/knowledge-graph.md: Distillation Graph — coverage is user-visible).
/// </summary>
public sealed class CoverageMetrics
{
    /// <summary>Retained importance ÷ total importance; 0 when total importance is 0 (never NaN).</summary>
    [JsonPropertyName("coverageRatio")]
    public double CoverageRatio { get; init; }

    /// <summary>Sum of importance scores of retained nodes.</summary>
    [JsonPropertyName("retainedScore")]
    public double RetainedScore { get; init; }

    /// <summary>Sum of importance scores over all nodes.</summary>
    [JsonPropertyName("totalScore")]
    public double TotalScore { get; init; }

    /// <summary>Number of retained nodes.</summary>
    [JsonPropertyName("retainedNodeCount")]
    public int RetainedNodeCount { get; init; }

    /// <summary>Total number of nodes in the analyzed graph.</summary>
    [JsonPropertyName("totalNodeCount")]
    public int TotalNodeCount { get; init; }
}

/// <summary>
/// Structured record of one node the distillation stage removed (issue: What Was Left Out): the
/// basis for the omission summary. References, not copies — the original graph stays the single
/// source of truth and the full node is never duplicated here. JSON-serializable like the rest
/// of the distillation result.
/// </summary>
public sealed record ExcludedNodeInfo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("type")]
    public GraphNodeType Type { get; init; }

    [JsonPropertyName("importanceScore")]
    public double ImportanceScore { get; init; }

    [JsonPropertyName("estimatedWords")]
    public int EstimatedWords { get; init; }
}

/// <summary>
/// Output of the Progressive Distillation stage (docs/knowledge-graph.md: Distillation Graph):
/// the selected subgraph plus its scores, coverage and duration model. Selection only — removed
/// knowledge is never destroyed, the original graph remains intact. JSON-serializable so the result
/// can be persisted through the existing GraphDocument mechanism (GraphType.Distillation).
/// </summary>
public sealed class DistillationGraph
{
    /// <summary>Retained nodes — the original <see cref="GraphNode"/> objects, ids reused, ordered by importance.</summary>
    [JsonPropertyName("selectedNodes")]
    public List<GraphNode> SelectedNodes { get; init; } = [];

    /// <summary>Retained edges — only edges whose both endpoints are selected; the originals are never mutated.</summary>
    [JsonPropertyName("selectedEdges")]
    public List<GraphEdge> SelectedEdges { get; init; } = [];

    /// <summary>Importance score per node (all analyzed nodes), keyed by node id.</summary>
    [JsonPropertyName("importanceScores")]
    public Dictionary<string, double> ImportanceScores { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Ids of removed nodes — excluded from the active graph, not deleted (ordinal order).</summary>
    [JsonPropertyName("removedNodes")]
    public List<string> RemovedNodes { get; init; } = [];

    /// <summary>
    /// Structured info about the removed nodes — same ids and ordinal order as <see cref="RemovedNodes"/>:
    /// node type, importance score and estimated spoken words. The structured basis for the
    /// "What Was Left Out" omission summary (issue: What Was Left Out); references, not node copies.
    /// </summary>
    [JsonPropertyName("excludedNodes")]
    public List<ExcludedNodeInfo> ExcludedNodes { get; init; } = [];

    /// <summary>How aggressively the graph was distilled.</summary>
    [JsonPropertyName("coverageMetrics")]
    public CoverageMetrics CoverageMetrics { get; init; } = new();

    /// <summary>The requested output duration this distillation targets.</summary>
    [JsonPropertyName("targetDuration")]
    public TimeSpan TargetDuration { get; init; }

    /// <summary>Estimated spoken word count of the selected nodes.</summary>
    [JsonPropertyName("estimatedWordCount")]
    public int EstimatedWordCount { get; init; }

    /// <summary>
    /// Converts the selected subgraph into a <see cref="GraphData"/> so it can be persisted through the
    /// existing GraphDocument mechanism (GraphType.Distillation, no migration). Scores and coverage are
    /// carried in Metadata as strings; keys are added in ordinal order for deterministic serialization.
    /// </summary>
    public GraphData ToGraphData()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["graphType"] = GraphType.Distillation.ToString(),
            ["targetMinutes"] = TargetDuration.TotalMinutes.ToString("R", CultureInfo.InvariantCulture),
            ["estimatedWordCount"] = EstimatedWordCount.ToString(CultureInfo.InvariantCulture),
            ["coverageRatio"] = CoverageMetrics.CoverageRatio.ToString("R", CultureInfo.InvariantCulture),
            ["retainedScore"] = CoverageMetrics.RetainedScore.ToString("R", CultureInfo.InvariantCulture),
            ["totalScore"] = CoverageMetrics.TotalScore.ToString("R", CultureInfo.InvariantCulture),
            ["retainedNodeCount"] = CoverageMetrics.RetainedNodeCount.ToString(CultureInfo.InvariantCulture),
            ["totalNodeCount"] = CoverageMetrics.TotalNodeCount.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var nodeId in ImportanceScores.Keys.OrderBy(k => k, StringComparer.Ordinal))
            metadata["score." + nodeId] = ImportanceScores[nodeId].ToString("R", CultureInfo.InvariantCulture);

        return new GraphData { Nodes = SelectedNodes, Edges = SelectedEdges, Metadata = metadata };
    }
}