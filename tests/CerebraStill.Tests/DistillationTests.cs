using System.Text.Json;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Distillation;
using CerebraStill.Services.Knowledge;

namespace CerebraStill.Tests;

/// <summary>
/// Progressive distillation tests (issue: Graph Analysis &amp; Progressive Distillation).
/// Pure in-memory graphs — no database needed. Covers importance scoring, dependency preservation,
/// duration scaling, edge cases (empty/disconnected/cyclic), determinism and serialization.
/// </summary>
public sealed class DistillationTests
{
    private static DistillationService CreateService(DistillationSettings? settings = null)
    {
        var config = settings ?? new DistillationSettings();
        return new DistillationService(new GraphAnalysisService(config), new GraphBuilder(), config);
    }

    private static GraphNode Node(string id, GraphNodeType type, int textWords = 0, int sourceRefs = 1)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        if (textWords > 0)
            properties["text"] = string.Join(" ", Enumerable.Repeat("word", textWords));
        return new GraphNode
        {
            Id = id,
            Type = type,
            Properties = properties.Count > 0 ? properties : null,
            SourceReferences = Enumerable.Range(0, sourceRefs).Select(i => $"chunk-{i}").ToList(),
        };
    }

    private static GraphEdge Edge(string source, string target, RelationshipType type) => new()
    {
        Id = StableId.For("edge", $"{source}|{target}|{type}"),
        Source = source,
        Target = target,
        Type = type,
        Weight = 1.0,
        SourceReferences = ["chunk-0"],
    };

    /// <summary>
    /// Fixture: a protected Concept hub ("core", 5 words, degree 40) that 20 Claims (10 words each)
    /// depend on and are supported by. Equal-size claims make the greedy selection monotonic in budget.
    /// </summary>
    private static KnowledgeGraph BuildScalingFixture()
    {
        var nodes = new List<GraphNode> { Node("core", GraphNodeType.Concept, textWords: 5) };
        var edges = new List<GraphEdge>();
        for (var i = 0; i < 20; i++)
        {
            var id = $"claim-{i:D2}";
            nodes.Add(Node(id, GraphNodeType.Claim, textWords: 10));
            edges.Add(Edge(id, "core", RelationshipType.DependsOn));
            edges.Add(Edge("core", id, RelationshipType.Supports));
        }
        return new KnowledgeGraph { Nodes = nodes, Edges = edges };
    }

    [Fact]
    public void Distill_ShorterDurationSelectsFewerNodesAndKeepsTopConcept()
    {
        var graph = BuildScalingFixture();
        var service = CreateService();

        var oneMinute = service.Distill(graph, TimeSpan.FromMinutes(1));
        var threeAndAHalfMinutes = service.Distill(graph, TimeSpan.FromMinutes(3.5)); // arbitrary duration, no special-casing
        var tenMinutes = service.Distill(graph, TimeSpan.FromMinutes(10));

        Assert.True(oneMinute.SelectedNodes.Count < tenMinutes.SelectedNodes.Count,
            "1 minute must select strictly fewer nodes than 10 minutes");
        Assert.True(oneMinute.SelectedNodes.Count <= threeAndAHalfMinutes.SelectedNodes.Count);
        Assert.True(threeAndAHalfMinutes.SelectedNodes.Count <= tenMinutes.SelectedNodes.Count);

        // The highest-importance concept survives at every duration.
        Assert.Contains("core", oneMinute.SelectedNodes.Select(n => n.Id));
        Assert.Contains("core", tenMinutes.SelectedNodes.Select(n => n.Id));

        // 10 minutes (1200 words) comfortably fits the whole fixture (205 words).
        Assert.Equal(21, tenMinutes.SelectedNodes.Count);
        Assert.Equal(TimeSpan.FromMinutes(3.5), threeAndAHalfMinutes.TargetDuration);
    }

    [Fact]
    public void Distill_ProtectedNodesAreRetainedEvenWithZeroBudget()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("def-1", GraphNodeType.Definition, textWords: 5),
                Node("claim-1", GraphNodeType.Claim, textWords: 5),
                Node("claim-2", GraphNodeType.Claim, textWords: 5),
            ],
        };

        var result = CreateService().Distill(graph, TimeSpan.Zero);

        Assert.Equal(new[] { "def-1" }, result.SelectedNodes.Select(n => n.Id)); // Definitions are protected by default
        Assert.Equal(new[] { "claim-1", "claim-2" }, result.RemovedNodes);
    }

    [Fact]
    public void Distill_ExcludedNodes_CaptureTypeScoreAndWords_ForEveryRemovedNode()
    {
        // Zero budget: only the protected Definition survives; both Claims are removed.
        // Nodes are added out of ordinal order to prove ExcludedNodes stays ordinal-id ordered.
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("def-1", GraphNodeType.Definition, textWords: 5),
                Node("claim-2", GraphNodeType.Claim, textWords: 7),
                Node("claim-1", GraphNodeType.Claim, textWords: 3),
            ],
        };

        var result = CreateService().Distill(graph, TimeSpan.Zero);

        Assert.Equal(new[] { "claim-1", "claim-2" }, result.ExcludedNodes.Select(n => n.Id)); // ordinal id order
        Assert.Equal(new[] { GraphNodeType.Claim, GraphNodeType.Claim }, result.ExcludedNodes.Select(n => n.Type));
        Assert.Equal(new[] { 3, 7 }, result.ExcludedNodes.Select(n => n.EstimatedWords)); // whitespace-split word estimates
        foreach (var excluded in result.ExcludedNodes)
            Assert.Equal(result.ImportanceScores[excluded.Id], excluded.ImportanceScore); // the score at distillation time
        Assert.DoesNotContain("def-1", result.ExcludedNodes.Select(n => n.Id)); // protected nodes are never exclusions
        Assert.Equal(result.RemovedNodes, result.ExcludedNodes.Select(n => n.Id)); // same ids, same order
    }

    [Fact]
    public void Distill_EverythingRetained_ExcludedNodesIsEmpty()
    {
        // 10 minutes comfortably fits the whole fixture — nothing is removed, nothing is excluded.
        var result = CreateService().Distill(BuildScalingFixture(), TimeSpan.FromMinutes(10));

        Assert.Empty(result.RemovedNodes);
        Assert.Empty(result.ExcludedNodes);
    }

    [Fact]
    public void Distill_DependencyPreservation_KeepsPrerequisitesEvenOverBudget()
    {
        // "top" is the most important node but depends on "base", whose 200-word text exceeds the
        // remaining budget — preservation must still retain it (docs: Dependency Preservation).
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("top", GraphNodeType.Claim, textWords: 5, sourceRefs: 5),
                Node("base", GraphNodeType.Claim, textWords: 200),
                Node("leaf-0", GraphNodeType.Claim, textWords: 5),
                Node("leaf-1", GraphNodeType.Claim, textWords: 5),
                Node("leaf-2", GraphNodeType.Claim, textWords: 5),
            ],
            Edges =
            [
                Edge("top", "leaf-0", RelationshipType.RelatedTo),
                Edge("top", "leaf-1", RelationshipType.RelatedTo),
                Edge("top", "leaf-2", RelationshipType.RelatedTo),
                Edge("top", "base", RelationshipType.DependsOn),
            ],
        };

        var result = CreateService().Distill(graph, TimeSpan.FromMinutes(1)); // 120-word budget

        Assert.Contains("top", result.SelectedNodes.Select(n => n.Id));
        Assert.Contains("base", result.SelectedNodes.Select(n => n.Id)); // forced in by dependency closure
        Assert.Contains(result.SelectedEdges, e => e.Source == "top" && e.Target == "base");
        Assert.True(result.EstimatedWordCount > 120, "preservation is allowed to exceed the word budget");
        AssertAllEdgeEndpointsSelected(result);
    }

    [Fact]
    public void Distill_ChangingWeightsReordersImportance()
    {
        // "hub" wins on degree (5 edges); "rich" wins on source frequency (10 references).
        var nodes = new List<GraphNode> { Node("hub", GraphNodeType.Claim), Node("rich", GraphNodeType.Claim, sourceRefs: 10) };
        var edges = new List<GraphEdge>();
        for (var i = 0; i < 5; i++)
            edges.Add(Edge("hub", $"leaf-{i}", RelationshipType.RelatedTo));
        nodes.AddRange(Enumerable.Range(0, 5).Select(i => Node($"leaf-{i}", GraphNodeType.Claim)));
        var graph = new KnowledgeGraph { Nodes = nodes, Edges = edges };

        var relationshipOnly = CreateService(new DistillationSettings
        {
            CentralityWeight = 0, RelationshipWeight = 1, SourceFrequencyWeight = 0, ThemeWeight = 0, DependencyWeight = 0,
        });
        var sourceFrequencyOnly = CreateService(new DistillationSettings
        {
            CentralityWeight = 0, RelationshipWeight = 0, SourceFrequencyWeight = 1, ThemeWeight = 0, DependencyWeight = 0,
        });

        var byRelationship = relationshipOnly.Distill(graph, TimeSpan.FromMinutes(10));
        var bySourceFrequency = sourceFrequencyOnly.Distill(graph, TimeSpan.FromMinutes(10));

        Assert.True(byRelationship.ImportanceScores["hub"] > byRelationship.ImportanceScores["rich"]);
        Assert.True(bySourceFrequency.ImportanceScores["rich"] > bySourceFrequency.ImportanceScores["hub"]);
    }

    [Fact]
    public void Distill_EmptyGraph_ReturnsEmptyResultWithZeroCoverage()
    {
        var result = CreateService().Distill(new KnowledgeGraph(), TimeSpan.FromMinutes(5));

        Assert.Empty(result.SelectedNodes);
        Assert.Empty(result.SelectedEdges);
        Assert.Empty(result.RemovedNodes);
        Assert.Empty(result.ExcludedNodes); // issue: What Was Left Out — no nodes, no exclusions
        Assert.Equal(0, result.CoverageMetrics.CoverageRatio);
        Assert.Equal(0, result.EstimatedWordCount);
        Assert.Equal(TimeSpan.FromMinutes(5), result.TargetDuration);
    }

    [Fact]
    public void Distill_DisconnectedGraph_DistillsWithoutError()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("a-1", GraphNodeType.Concept, textWords: 5),
                Node("a-2", GraphNodeType.Claim, textWords: 5),
                Node("b-1", GraphNodeType.Concept, textWords: 5),
                Node("b-2", GraphNodeType.Claim, textWords: 5),
            ],
            Edges =
            [
                Edge("a-1", "a-2", RelationshipType.Supports),
                Edge("b-1", "b-2", RelationshipType.Supports),
            ],
        };

        var result = CreateService().Distill(graph, TimeSpan.FromMinutes(1));

        Assert.All(result.SelectedEdges, e =>
        {
            Assert.Contains(result.SelectedNodes, n => n.Id == e.Source);
            Assert.Contains(result.SelectedNodes, n => n.Id == e.Target);
        });
    }

    [Fact]
    public void Distill_DenseCyclicGraph_DistillsWithoutError()
    {
        // Fully connected 6-node graph plus a DependsOn cycle — exercises cycles and dense adjacency.
        var ids = Enumerable.Range(0, 6).Select(i => $"n{i}").ToList();
        var nodes = ids.Select(id => Node(id, GraphNodeType.Claim, textWords: 5)).ToList();
        var edges = new List<GraphEdge>();
        for (var i = 0; i < ids.Count; i++)
            for (var j = i + 1; j < ids.Count; j++)
                edges.Add(Edge(ids[i], ids[j], RelationshipType.RelatedTo));
        edges.Add(Edge("n0", "n1", RelationshipType.DependsOn));
        edges.Add(Edge("n1", "n2", RelationshipType.DependsOn));
        edges.Add(Edge("n2", "n0", RelationshipType.DependsOn));
        var graph = new KnowledgeGraph { Nodes = nodes, Edges = edges };

        var result = CreateService().Distill(graph, TimeSpan.FromMinutes(1));

        Assert.NotEmpty(result.SelectedNodes);
        AssertAllEdgeEndpointsSelected(result);
    }

    [Fact]
    public void Distill_NodesWithoutText_UseConfiguredFallbackWordCount()
    {
        var graph = new KnowledgeGraph
        {
            Nodes = [Node("a", GraphNodeType.Claim), Node("b", GraphNodeType.Claim)],
        };
        var settings = new DistillationSettings { DefaultWordsPerNode = 7 };

        var result = CreateService(settings).Distill(graph, TimeSpan.FromMinutes(1));

        Assert.Equal(14, result.EstimatedWordCount); // 2 nodes × 7 fallback words
    }

    [Fact]
    public void Distill_SameInput_ProducesIdenticalOutputAndLeavesInputUnmodified()
    {
        var graph = BuildScalingFixture();
        var inputBefore = JsonSerializer.Serialize(graph);
        var service = CreateService();

        var first = JsonSerializer.Serialize(service.Distill(graph, TimeSpan.FromMinutes(2)));
        var second = JsonSerializer.Serialize(service.Distill(graph, TimeSpan.FromMinutes(2)));

        Assert.Equal(first, second); // determinism
        Assert.Equal(inputBefore, JsonSerializer.Serialize(graph)); // original graph untouched
    }

    [Fact]
    public void Distill_ResultSurvivesJsonRoundTrip()
    {
        var result = CreateService().Distill(BuildScalingFixture(), TimeSpan.FromMinutes(1)); // 1 minute removes nodes, so ExcludedNodes is exercised too

        var json = JsonSerializer.Serialize(result);
        var restored = JsonSerializer.Deserialize<DistillationGraph>(json);

        Assert.NotNull(restored);
        Assert.Equal(result.SelectedNodes.Count, restored!.SelectedNodes.Count);
        Assert.Equal(result.SelectedNodes.Select(n => n.Id), restored.SelectedNodes.Select(n => n.Id));
        Assert.Equal(result.SelectedEdges.Count, restored.SelectedEdges.Count);
        Assert.Equal(result.RemovedNodes, restored.RemovedNodes);
        Assert.Equal(result.ExcludedNodes.Count, restored.ExcludedNodes.Count);
        foreach (var (expected, actual) in result.ExcludedNodes.Zip(restored.ExcludedNodes))
        {
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Type, actual.Type);
            Assert.Equal(expected.ImportanceScore, actual.ImportanceScore);
            Assert.Equal(expected.EstimatedWords, actual.EstimatedWords);
        }
        Assert.Equal(result.ImportanceScores.Count, restored.ImportanceScores.Count);
        foreach (var (id, score) in result.ImportanceScores)
            Assert.Equal(score, restored.ImportanceScores[id]);
        Assert.Equal(result.CoverageMetrics.CoverageRatio, restored.CoverageMetrics.CoverageRatio);
        Assert.Equal(result.TargetDuration, restored.TargetDuration);
        Assert.Equal(result.EstimatedWordCount, restored.EstimatedWordCount);
    }

    [Fact]
    public void Distill_ToGraphData_PassesGraphValidationAndCarriesScores()
    {
        var result = CreateService().Distill(BuildScalingFixture(), TimeSpan.FromMinutes(2));

        var graphData = result.ToGraphData();

        new GraphBuilder().Validate(graphData); // persistable through GraphDocumentEntity without migration
        Assert.Equal(GraphType.Distillation.ToString(), graphData.Metadata!["graphType"]);
        Assert.Equal(result.ImportanceScores.Count, graphData.Metadata!.Keys.Count(k => k.StartsWith("score.", StringComparison.Ordinal)));
        Assert.Equal(result.CoverageMetrics.CoverageRatio.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            graphData.Metadata["coverageRatio"]);
    }

    [Fact]
    public void Distill_CoverageReflectsRetainedImportance()
    {
        var result = CreateService().Distill(BuildScalingFixture(), TimeSpan.FromMinutes(1));

        var expected = result.ImportanceScores
            .Where(kv => result.SelectedNodes.Any(n => n.Id == kv.Key))
            .Sum(kv => kv.Value) / result.ImportanceScores.Values.Sum();

        Assert.InRange(result.CoverageMetrics.CoverageRatio, expected - 1e-9, expected + 1e-9);
        Assert.InRange(result.CoverageMetrics.CoverageRatio, 0.0, 1.0);
        Assert.True(result.CoverageMetrics.CoverageRatio < 1.0, "a 1-minute distillation is not full coverage");
    }

    private static void AssertAllEdgeEndpointsSelected(DistillationGraph result)
    {
        var selectedIds = result.SelectedNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(result.SelectedEdges, e =>
        {
            Assert.Contains(e.Source, selectedIds);
            Assert.Contains(e.Target, selectedIds);
        });
    }
}