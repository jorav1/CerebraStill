using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using CerebraStill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Project;
using CerebraStill.Services.Knowledge.Abstractions;

namespace CerebraStill.Tests;

/// <summary>
/// Graph construction tests (issue: Implement Concept Resolution &amp; Knowledge Graph Construction).
/// Deterministic graphs built from seeded fragments; validation rules from docs/knowledge-graph.md.
/// Database setup follows KnowledgeExtractionTests: one temp directory per test, deleted afterwards.
/// </summary>
public sealed class GraphConstructionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public GraphConstructionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-graph-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "cerebrastill.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private DatabaseService CreateDatabaseService() => new(_dbPath);

    private async Task InitializeAsync() => await CreateDatabaseService().InitializeDatabaseAsync();

    private async Task<(Guid BookId, List<Guid> ChunkIds)> SeedBookWithFragmentsAsync(params KnowledgeFragment[] fragments)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var project = new ProjectEntity { Name = "Test Project" };
        var book = new BookEntity { ProjectId = project.Id, Title = "Test Book", SourceFile = "book.pdf", FileHash = "0000" };
        context.Projects.Add(project);
        context.Books.Add(book);
        var chunks = fragments
            .Select((f, i) => new ChunkEntity { BookId = book.Id, ChunkIndex = i, Text = $"Chunk text number {i}." })
            .ToList();
        context.Chunks.AddRange(chunks);
        context.ChunkKnowledge.AddRange(chunks.Select((c, i) => new ChunkKnowledgeEntity { ChunkId = c.Id, Knowledge = fragments[i] }));
        await context.SaveChangesAsync();
        return (book.Id, chunks.Select(c => c.Id).ToList());
    }

    private ConceptResolutionService CreateResolver() =>
        new(CreateDatabaseService(), new NoOpEmbeddingSimilarity());

    private GraphBuilder CreateBuilder() => new();

    private async Task<ConceptResolutionResult> ResolveAsync(Guid bookId) =>
        await CreateResolver().ResolveBookAsync(bookId);

    // ---------- concept graph ----------

    [Fact]
    public async Task BuildConceptGraph_ProducesValidGraphWithTypedNodesAndResolvedRelationshipEdges()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Concepts =
            [
                new Concept { Name = "Habit", Confidence = 0.9 },
                new Concept { Name = "Identity", Confidence = 0.9 },
            ],
            Claims = [new Claim { Text = "Habit shapes Identity.", Confidence = 0.8 }],
            Definitions = [new Definition { Term = "Habit", Text = "A repeated behavior.", Confidence = 0.9 }],
            Relationships = [new Relationship { Source = "Habit", Target = "Identity", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "e" }],
        });
        var resolution = await ResolveAsync(bookId);

        var graph = CreateBuilder().BuildConceptGraph(bookId, resolution);
        CreateBuilder().Validate(graph); // the builder validates internally; assert it again explicitly.

        var habit = Assert.Single(resolution.Concepts.Where(c => c.Name == "Habit"));
        var identity = Assert.Single(resolution.Concepts.Where(c => c.Name == "Identity"));

        // Canonical concept nodes carry deterministic ids and traceability.
        var habitNode = graph.Nodes!.Single(n => n.Id == habit.Id);
        Assert.Equal(GraphNodeType.Concept, habitNode.Type);
        Assert.Equal("Habit", habitNode.Properties!["name"]);
        Assert.Equal([chunkIds[0].ToString()], habitNode.SourceReferences);

        // The resolved relationship becomes a typed edge between the canonical concept nodes.
        var supports = Assert.Single(graph.Edges!, e => e.Type == RelationshipType.Supports);
        Assert.Equal(habit.Id, supports.Source);
        Assert.Equal(identity.Id, supports.Target);
        Assert.Equal(0.7, supports.Confidence);
        Assert.Equal(0.7, supports.Weight);
        Assert.Equal([chunkIds[0].ToString()], supports.SourceReferences);

        // The definition's term resolves to the concept → a Defines edge from the definition node.
        var defines = Assert.Single(graph.Edges!, e => e.Type == RelationshipType.Defines);
        var definitionNode = Assert.Single(graph.Nodes!, n => n.Type == GraphNodeType.Definition);
        Assert.Equal(definitionNode.Id, defines.Source); // definition node → Habit concept.
        Assert.Equal(habit.Id, defines.Target);

        // Item nodes exist for the claim, with a References edge to the concepts its text names.
        Assert.Contains(graph.Nodes!, n => n.Type == GraphNodeType.Claim);
        var references = graph.Edges!.Where(e => e.Type == RelationshipType.References).ToList();
        Assert.Contains(references, e => e.Target == identity.Id);

        // Every edge references existing nodes and every node/edge is traceable.
        var nodeIds = graph.Nodes!.Select(n => n.Id).ToHashSet();
        Assert.All(graph.Edges!, e => Assert.True(nodeIds.Contains(e.Source) && nodeIds.Contains(e.Target)));
        Assert.All(graph.Nodes!, n => Assert.NotEmpty(n.SourceReferences!));
        Assert.All(graph.Edges!, e => Assert.NotEmpty(e.SourceReferences!));
        Assert.All(graph.Nodes!, n => Assert.True(Enum.IsDefined(n.Type)));
        Assert.All(graph.Edges!, e => Assert.True(Enum.IsDefined(e.Type)));

        // Disconnected graphs are allowed — nothing here asserts connectivity.
        Assert.Equal(bookId.ToString(), graph.Metadata!["bookId"]);
    }

    [Fact]
    public async Task BuildStructuralGraph_BookContainsChunksInOrderWithPrecedesEdges()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(
            new KnowledgeFragment(), new KnowledgeFragment(), new KnowledgeFragment());
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var chunks = await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId).OrderBy(c => c.ChunkIndex).ToListAsync();

        var graph = CreateBuilder().BuildStructuralGraph(bookId, "Test Book",
            chunks.Select(c => new StructuralChunk(c.Id, c.ChunkIndex)).ToList());

        Assert.Equal(4, graph.Nodes!.Count); // Book + 3 chunks.
        Assert.Equal(1, graph.Nodes!.Count(n => n.Type == GraphNodeType.Book));
        Assert.Equal(3, graph.Nodes!.Count(n => n.Type == GraphNodeType.Chunk));

        var contains = graph.Edges!.Where(e => e.Type == RelationshipType.Contains).ToList();
        Assert.Equal(3, contains.Count);
        Assert.All(contains, e => Assert.Equal(StableId.For("book", bookId.ToString()), e.Source));

        // Precedes chains the chunks in ChunkIndex order.
        var precedes = graph.Edges!.Where(e => e.Type == RelationshipType.Precedes).ToList();
        Assert.Equal(2, precedes.Count);
        for (var i = 0; i < precedes.Count; i++)
        {
            Assert.Equal(StableId.For("chunk", chunkIds[i].ToString()), precedes[i].Source);
            Assert.Equal(StableId.For("chunk", chunkIds[i + 1].ToString()), precedes[i].Target);
        }
    }

    [Fact]
    public async Task BuildThemeGraph_ThemesContainCoOccurringConceptsAndLinkToEachOther()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Themes = [new Theme { Name = "Productivity", Confidence = 0.9 }, new Theme { Name = "Motivation", Confidence = 0.8 }],
            Concepts = [new Concept { Name = "Habits", Confidence = 0.9 }],
        }, new KnowledgeFragment
        {
            Themes = [new Theme { Name = "productivity", Confidence = 0.7 }], // case variant — same theme.
            Concepts = [new Concept { Name = "Focus", Confidence = 0.8 }],
        });
        var resolution = await ResolveAsync(bookId);

        var graph = CreateBuilder().BuildThemeGraph(bookId, resolution);

        var themes = graph.Nodes!.Where(n => n.Type == GraphNodeType.Theme).ToList();
        Assert.Equal(2, themes.Count); // "productivity" deduplicates into "Productivity"; "Motivation" is separate.

        var productivity = Assert.Single(themes, t => (string)t.Properties!["name"] == "Productivity");
        var habits = Assert.Single(resolution.Concepts.Where(c => c.Name == "Habits"));
        var focus = Assert.Single(resolution.Concepts.Where(c => c.Name == "Focus"));

        var contains = graph.Edges!.Where(e => e.Type == RelationshipType.Contains).ToList();
        Assert.Contains(contains, e => e.Source == productivity.Id && e.Target == habits.Id);
        Assert.Contains(contains, e => e.Source == productivity.Id && e.Target == focus.Id);
        var motivation = Assert.Single(themes, t => (string)t.Properties!["name"] == "Motivation");
        Assert.Contains(contains, e => e.Source == motivation.Id && e.Target == habits.Id); // chunk 0 themes both contain Habits.
        Assert.Equal(3, contains.Count);

        var related = Assert.Single(graph.Edges!, e => e.Type == RelationshipType.RelatedTo);
        Assert.Contains(productivity.Id, new[] { related.Source, related.Target });
        var otherEndpoint = related.Source == productivity.Id ? related.Target : related.Source;
        var otherTheme = Assert.Single(graph.Nodes!, n => n.Id == otherEndpoint);
        Assert.Equal(GraphNodeType.Theme, otherTheme.Type);
        Assert.Equal("Motivation", otherTheme.Properties!["name"]); // the other endpoint is the Motivation theme node.
    }

    // ---------- validation rules ----------

    private static GraphNode Node(string id, GraphNodeType type = GraphNodeType.Concept, List<string>? sources = null) =>
        new() { Id = id, Type = type, SourceReferences = sources ?? [id] };

    private static GraphEdge Edge(string source, string target, RelationshipType type = RelationshipType.Supports, List<string>? sources = null) =>
        new() { Id = StableId.For("edge", $"{source}|{target}|{type}"), Source = source, Target = target, Type = type, Weight = 1.0, SourceReferences = sources ?? [source] };

    private static KnowledgeGraph Graph(params GraphNode[] nodes) => new() { Nodes = nodes.ToList(), Edges = [] };

    [Fact]
    public void Validate_DisconnectedGraphWithValidNodes_Passes()
    {
        CreateBuilder().Validate(Graph(Node("a"), Node("b"))); // no edges — disconnected is allowed.
    }

    [Fact]
    public void Validate_DuplicateNodeIds_IsRejected()
    {
        var builder = CreateBuilder();
        Assert.Throws<GraphValidationException>(() => builder.Validate(Graph(Node("a"), Node("a"))));
    }

    [Fact]
    public void Validate_EdgeReferencingMissingNode_IsRejected()
    {
        var builder = CreateBuilder();
        var graph = Graph(Node("a"));
        graph.Edges = [Edge("a", "ghost")];
        Assert.Throws<GraphValidationException>(() => builder.Validate(graph));
    }

    [Fact]
    public void Validate_SelfReferencingEdge_IsRejected()
    {
        var builder = CreateBuilder();
        var graph = Graph(Node("a"));
        graph.Edges = [Edge("a", "a")];
        Assert.Throws<GraphValidationException>(() => builder.Validate(graph));
    }

    [Fact]
    public void Validate_UndefinedNodeOrEdgeType_IsRejected()
    {
        var builder = CreateBuilder();

        var badNode = Graph(Node("a", (GraphNodeType)999));
        Assert.Throws<GraphValidationException>(() => builder.Validate(badNode));

        var badEdge = Graph(Node("a"), Node("b"));
        badEdge.Edges = [Edge("a", "b", (RelationshipType)999)];
        Assert.Throws<GraphValidationException>(() => builder.Validate(badEdge));
    }

    [Fact]
    public void Validate_MissingSourceReferences_IsRejected()
    {
        var builder = CreateBuilder();

        var untraceableNode = Graph(new GraphNode { Id = "a", Type = GraphNodeType.Concept });
        Assert.Throws<GraphValidationException>(() => builder.Validate(untraceableNode));

        var untraceableEdge = Graph(Node("a"), Node("b"));
        untraceableEdge.Edges = [Edge("a", "b", sources: [])];
        Assert.Throws<GraphValidationException>(() => builder.Validate(untraceableEdge));
    }

    [Fact]
    public void Validate_DuplicateEdgeIds_IsRejected()
    {
        var builder = CreateBuilder();
        var graph = Graph(Node("a"), Node("b"));
        graph.Edges = [Edge("a", "b"), Edge("a", "b")]; // same endpoints + type → same deterministic id.
        Assert.Throws<GraphValidationException>(() => builder.Validate(graph));
    }

    // ---------- serialization ----------

    [Fact]
    public async Task Serialization_RoundTripsWithoutInformationLoss()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Habit", Confidence = 0.9, Description = "A repeated behavior." }],
            Claims = [new Claim { Text = "Habit compounding.", Confidence = 0.8 }],
            Relationships = [],
        });
        var resolution = await ResolveAsync(bookId);
        var graph = CreateBuilder().BuildConceptGraph(bookId, resolution);

        // Same default JsonSerializer settings JsonDocumentConverter uses.
        var json = JsonSerializer.Serialize(graph);
        Assert.Contains("\"nodes\"", json);
        Assert.Contains("\"edges\"", json);
        Assert.Contains("\"metadata\"", json);

        var deserialized = JsonSerializer.Deserialize<KnowledgeGraph>(json);
        Assert.NotNull(deserialized);
        Assert.Equal(graph.Nodes!.Count, deserialized.Nodes!.Count);
        Assert.Equal(graph.Edges!.Count, deserialized.Edges!.Count);
        Assert.Equal(graph.Metadata, deserialized.Metadata);
        for (var i = 0; i < graph.Nodes!.Count; i++)
        {
            Assert.Equal(graph.Nodes[i].Id, deserialized.Nodes![i].Id);
            Assert.Equal(graph.Nodes[i].Type, deserialized.Nodes![i].Type);
            Assert.Equal(graph.Nodes[i].Properties, deserialized.Nodes![i].Properties);
            Assert.Equal(graph.Nodes[i].SourceReferences, deserialized.Nodes![i].SourceReferences);
        }
        for (var i = 0; i < graph.Edges!.Count; i++)
        {
            Assert.Equal(graph.Edges[i].Id, deserialized.Edges![i].Id);
            Assert.Equal(graph.Edges[i].Source, deserialized.Edges![i].Source);
            Assert.Equal(graph.Edges[i].Target, deserialized.Edges![i].Target);
            Assert.Equal(graph.Edges[i].Type, deserialized.Edges![i].Type);
            Assert.Equal(graph.Edges[i].Weight, deserialized.Edges![i].Weight);
            Assert.Equal(graph.Edges[i].Confidence, deserialized.Edges![i].Confidence);
            Assert.Equal(graph.Edges[i].SourceReferences, deserialized.Edges![i].SourceReferences);
        }

        // The persisted document type round-trips through the same shape (GraphData is the graph itself).
        var document = new GraphData { Nodes = graph.Nodes, Edges = graph.Edges, Metadata = graph.Metadata };
        var documentJson = JsonSerializer.Serialize(document);
        var reloaded = JsonSerializer.Deserialize<GraphData>(documentJson);
        Assert.Equal(document.Nodes!.Count, reloaded!.Nodes!.Count);
        Assert.Equal(document.Edges!.Count, reloaded.Edges!.Count);
        Assert.Equal(documentJson, JsonSerializer.Serialize(reloaded)); // stable re-serialization → stable GraphHash.
    }

    // ---------- persistence ----------

    [Fact]
    public async Task BuildGraphsAsync_PersistsThreeGraphDocuments_WithCountsAndHashes_IntrospectableWithoutUi()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Habit", Confidence = 0.9 }],
            Claims = [new Claim { Text = "Habits compound.", Confidence = 0.8 }],
        });

        var service = new KnowledgeGraphService(CreateDatabaseService(), CreateResolver(), CreateBuilder());
        var summary = await service.BuildGraphsAsync(bookId);

        // Structural, Concept and Theme — one GraphDocuments row each, in build order.
        Assert.Equal(
            new[] { GraphType.Structural, GraphType.Concept, GraphType.Theme },
            summary.Graphs.Select(g => g.GraphType).ToArray());

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_dbPath));
        var run = await context.PipelineRuns.SingleAsync(r => r.Id == summary.PipelineRunId);
        Assert.Equal(bookId, run.BookId);
        Assert.Equal(PipelineStatus.Completed, run.Status);
        Assert.Equal(PipelineStage.KnowledgeGraphConstruction, run.LastCompletedStage);

        var documents = await context.GraphDocuments.AsNoTracking()
            .Where(d => d.PipelineRunId == summary.PipelineRunId)
            .ToListAsync();
        Assert.Equal(3, documents.Count);

        foreach (var (info, document) in summary.Graphs.Zip(documents.OrderBy(d => d.GraphType)))
        {
            Assert.Equal(info.GraphType, document.GraphType);
            Assert.Equal(info.NodeCount, document.NodeCount);
            Assert.Equal(info.EdgeCount, document.EdgeCount);
            Assert.NotNull(document.Graph); // typed nodes/edges — inspectable without any UI.
            Assert.Equal((int)info.NodeCount, document.Graph!.Nodes!.Count);
            Assert.Equal((int)info.EdgeCount, document.Graph.Edges!.Count);

            // The stored hash is the SHA-256 of the exact serialized document that is stored.
            var storedJson = JsonSerializer.Serialize(document.Graph);
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storedJson))).ToLowerInvariant();
            Assert.Equal(expectedHash, document.GraphHash);
            Assert.Equal(storedJson, JsonSerializer.Serialize(document.Graph)); // stable across re-serialization.
        }

        // The concept graph survives the database round-trip with its canonical concept node.
        var conceptDocument = Assert.Single(documents, d => d.GraphType == GraphType.Concept);
        var resolvedAgain = await ResolveAsync(bookId);
        var habit = Assert.Single(resolvedAgain.Concepts.Where(c => c.Name == "Habit"));
        Assert.Contains(conceptDocument.Graph!.Nodes!, n => n.Id == habit.Id && n.Type == GraphNodeType.Concept);
        var chunkRefs = chunkIds.Select(c => c.ToString()).ToList();
        Assert.All(conceptDocument.Graph!.Nodes!, n => Assert.All(n.SourceReferences!, r => Assert.Contains(r, chunkRefs)));
    }

    [Fact]
    public async Task BuildGraphsAsync_RepeatedRuns_ProduceIdenticalGraphHashes()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Concepts = [new Concept { Name = "Habit", Confidence = 0.9 }],
        });

        var service = new KnowledgeGraphService(CreateDatabaseService(), CreateResolver(), CreateBuilder());
        var first = await service.BuildGraphsAsync(bookId);
        var second = await service.BuildGraphsAsync(bookId);

        Assert.Equal(first.Graphs.Select(g => g.GraphHash), second.Graphs.Select(g => g.GraphHash));
        Assert.Equal(first.Graphs.Select(g => g.NodeCount), second.Graphs.Select(g => g.NodeCount));
        Assert.Equal(first.Graphs.Select(g => g.EdgeCount), second.Graphs.Select(g => g.EdgeCount));
    }

    [Fact]
    public async Task BuildGraphsAsync_WithoutBook_Throws()
    {
        await InitializeAsync();
        var service = new KnowledgeGraphService(CreateDatabaseService(), CreateResolver(), CreateBuilder());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.BuildGraphsAsync(Guid.NewGuid()));
    }

    // ---------- DI registration ----------

    [Fact]
    public void AddCerebraStill_RegistersGraphConstructionServices()
    {
        var services = new ServiceCollection().AddCerebraStill();
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IEmbeddingSimilarity>());
        Assert.NotNull(provider.GetRequiredService<IConceptResolutionService>());
        Assert.NotNull(provider.GetRequiredService<IGraphBuilder>());
        Assert.NotNull(provider.GetRequiredService<IKnowledgeGraphService>());
    }
}