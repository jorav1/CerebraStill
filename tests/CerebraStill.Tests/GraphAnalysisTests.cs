using System.Text.Json;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Knowledge;

namespace CerebraStill.Tests;

/// <summary>
/// Graph analysis tests (issue: Graph Analysis &amp; Progressive Distillation).
/// Pure in-memory graphs — no database needed. Determinism and the documented metrics
/// (degree, PageRank, components, dependency depth, theme membership) are verified.
/// </summary>
public sealed class GraphAnalysisTests
{
    private static GraphAnalysisService CreateService() => new(new DistillationSettings());

    private static GraphNode Node(string id, GraphNodeType type) => new()
    {
        Id = id,
        Type = type,
        Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = id },
        SourceReferences = ["chunk-0"],
    };

    private static GraphEdge Edge(string source, string target, RelationshipType type) => new()
    {
        Id = StableId.For("edge", $"{source}|{target}|{type}"),
        Source = source,
        Target = target,
        Type = type,
        Weight = 1.0,
        SourceReferences = ["chunk-0"],
    };

    [Fact]
    public void Analyze_EmptyGraph_ReturnsEmptyResultWithoutThrowing()
    {
        var result = CreateService().Analyze(new KnowledgeGraph());

        Assert.Empty(result.NodeAnalyses);
        Assert.Equal(0, result.ComponentCount);
    }

    [Fact]
    public void Analyze_StarGraph_RanksHubAboveLeavesOnDegreeAndPageRank()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("hub", GraphNodeType.Concept),
                Node("leaf-a", GraphNodeType.Claim),
                Node("leaf-b", GraphNodeType.Claim),
                Node("leaf-c", GraphNodeType.Claim),
            ],
            Edges =
            [
                Edge("hub", "leaf-a", RelationshipType.RelatedTo),
                Edge("hub", "leaf-b", RelationshipType.RelatedTo),
                Edge("hub", "leaf-c", RelationshipType.RelatedTo),
            ],
        };

        var result = CreateService().Analyze(graph);
        var hub = result.NodeAnalyses["hub"];
        var leaf = result.NodeAnalyses["leaf-a"];

        Assert.Equal(3, hub.Degree);
        Assert.Equal(1, leaf.Degree);
        Assert.Equal(1.0, hub.DegreeCentrality, precision: 3); // 3 / (4 - 1)
        Assert.True(hub.PageRank > leaf.PageRank, "the hub must outrank its leaves on PageRank");
        Assert.Equal(1, result.ComponentCount);
    }

    [Fact]
    public void Analyze_DisconnectedGraph_CountsAndLabelsComponents()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("x", GraphNodeType.Concept),
                Node("y", GraphNodeType.Concept),
                Node("z", GraphNodeType.Concept),
                Node("w", GraphNodeType.Concept),
            ],
            Edges = [Edge("x", "y", RelationshipType.RelatedTo), Edge("z", "w", RelationshipType.RelatedTo)],
        };

        var result = CreateService().Analyze(graph);

        Assert.Equal(2, result.ComponentCount);
        Assert.Equal(result.NodeAnalyses["x"].ComponentId, result.NodeAnalyses["y"].ComponentId);
        Assert.Equal(result.NodeAnalyses["z"].ComponentId, result.NodeAnalyses["w"].ComponentId);
        Assert.NotEqual(result.NodeAnalyses["x"].ComponentId, result.NodeAnalyses["z"].ComponentId);
    }

    [Fact]
    public void Analyze_DependencyChain_DepthGrowsAlongTheChain()
    {
        // a DependsOn b DependsOn c → c is the leaf prerequisite (depth 0).
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("a", GraphNodeType.Concept),
                Node("b", GraphNodeType.Concept),
                Node("c", GraphNodeType.Concept),
            ],
            Edges =
            [
                Edge("a", "b", RelationshipType.DependsOn),
                Edge("b", "c", RelationshipType.DependsOn),
            ],
        };

        var result = CreateService().Analyze(graph);

        Assert.Equal(0, result.NodeAnalyses["c"].DependencyDepth);
        Assert.Equal(1, result.NodeAnalyses["b"].DependencyDepth);
        Assert.Equal(2, result.NodeAnalyses["a"].DependencyDepth);
    }

    [Fact]
    public void Analyze_DependencyCycle_ReturnsDeterministicFallbackDepthWithoutHanging()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("a", GraphNodeType.Concept),
                Node("b", GraphNodeType.Concept),
                Node("c", GraphNodeType.Concept),
            ],
            Edges =
            [
                Edge("a", "b", RelationshipType.DependsOn),
                Edge("b", "a", RelationshipType.DependsOn),
                Edge("c", "a", RelationshipType.DependsOn),
            ],
        };

        var result = CreateService().Analyze(graph);

        // Cycle members and anything downstream of a cycle get the deterministic fallback depth 0.
        Assert.Equal(0, result.NodeAnalyses["a"].DependencyDepth);
        Assert.Equal(0, result.NodeAnalyses["b"].DependencyDepth);
        Assert.Equal(0, result.NodeAnalyses["c"].DependencyDepth);
    }

    [Fact]
    public void Analyze_ThemeMembership_CountsContainsEdgesFromThemeNodes()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("theme-1", GraphNodeType.Theme),
                Node("theme-2", GraphNodeType.Theme),
                Node("concept-1", GraphNodeType.Concept),
            ],
            Edges =
            [
                Edge("theme-1", "concept-1", RelationshipType.Contains),
                Edge("theme-2", "concept-1", RelationshipType.Contains),
            ],
        };

        var result = CreateService().Analyze(graph);

        Assert.Equal(2, result.NodeAnalyses["concept-1"].ThemeMembershipCount);
        Assert.Equal(0, result.NodeAnalyses["theme-1"].ThemeMembershipCount);
    }

    [Fact]
    public void Analyze_SourceFrequency_CountsSourceReferences()
    {
        var node = Node("busy", GraphNodeType.Concept);
        node.SourceReferences = ["chunk-0", "chunk-1", "chunk-2"];
        var graph = new KnowledgeGraph
        {
            Nodes = [node, Node("quiet", GraphNodeType.Concept)],
        };

        var result = CreateService().Analyze(graph);

        Assert.Equal(3, result.NodeAnalyses["busy"].SourceReferenceCount);
        Assert.Equal(1, result.NodeAnalyses["quiet"].SourceReferenceCount);
    }

    [Fact]
    public void Analyze_SameInput_SameSerializedResult()
    {
        var graph = new KnowledgeGraph
        {
            Nodes =
            [
                Node("hub", GraphNodeType.Concept),
                Node("leaf-a", GraphNodeType.Claim),
                Node("leaf-b", GraphNodeType.Claim),
            ],
            Edges =
            [
                Edge("hub", "leaf-a", RelationshipType.DependsOn),
                Edge("hub", "leaf-b", RelationshipType.Supports),
            ],
        };

        var service = CreateService();
        var first = JsonSerializer.Serialize(service.Analyze(graph));
        var second = JsonSerializer.Serialize(service.Analyze(graph));

        Assert.Equal(first, second);
    }
}