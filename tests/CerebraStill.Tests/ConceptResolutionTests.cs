using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Project;

namespace CerebraStill.Tests;

/// <summary>
/// Concept resolution tests (issue: Implement Concept Resolution &amp; Knowledge Graph Construction).
/// Deterministic and database-backed: fragments are seeded directly as ChunkKnowledge rows
/// (KnowledgeExtractionTests pattern — one temp directory per test, deleted afterwards).
/// </summary>
public sealed class ConceptResolutionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public ConceptResolutionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-concept-resolution-tests-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>Seeds Project → Book → one Chunk + ChunkKnowledge row per fragment (chunk order = fragment order).</summary>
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

    private ConceptResolutionService CreateService(IEmbeddingSimilarity? embeddings = null) =>
        new(CreateDatabaseService(), embeddings ?? new NoOpEmbeddingSimilarity());

    private static KnowledgeFragment WithConcepts(params (string Name, double? Confidence, string? Description)[] concepts) => new()
    {
        Concepts = concepts.Select(c => new Concept { Name = c.Name, Confidence = c.Confidence, Description = c.Description }).ToList(),
    };

    // ---------- duplicate concepts and normalization ----------

    [Fact]
    public async Task DuplicateConcepts_AcrossChunks_MergeIntoOneCanonicalConcept()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(
            WithConcepts(("Habit", 0.9, "A repeated behavior.")),
            WithConcepts(("Habit", 0.7, null)),
            WithConcepts(("habit", 0.8, null)));

        var result = await CreateService().ResolveBookAsync(bookId);

        var concept = Assert.Single(result.Concepts);
        Assert.Equal("Habit", concept.Name); // most frequent surface form wins.
        Assert.Equal(3, concept.OccurrenceCount);
        Assert.Equal(new[] { "habit" }, concept.Aliases);
        Assert.Equal("A repeated behavior.", concept.Description); // first non-empty description.
        Assert.Equal(0.8, concept.Confidence!.Value, 3); // mean of 0.9, 0.7, 0.8.
        Assert.Equal(chunkIds, concept.SourceChunks); // chunk order, deduplicated.
        Assert.Equal(StableId.For("concept", "HABIT"), concept.Id); // stable hash of the normalized name.
    }

    [Fact]
    public async Task Normalization_CaseWhitespacePunctuation_MergesEquivalentNames()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(
            WithConcepts(("Well–Being", null, null)),  // en dash
            WithConcepts(("well  being", null, null)), // double space, lower case
            WithConcepts(("WELL-BEING", null, null)),  // hyphen, upper case
            WithConcepts(("Habit", null, null)));      // a genuinely different concept stays separate

        var result = await CreateService().ResolveBookAsync(bookId);

        Assert.Equal(2, result.Concepts.Count);
        var merged = Assert.Single(result.Concepts.Where(c => c.OccurrenceCount == 3));
        Assert.Equal(3, merged.OccurrenceCount);
        Assert.Equal(1, result.Concepts.First(c => c.Name == "Habit").OccurrenceCount); // stays separate, seen once.
    }

    // ---------- alias matching (step 3) ----------

    [Fact]
    public async Task AliasResolution_Ai_ResolvesToArtificialIntelligence()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(
            WithConcepts(("AI", 0.9, null)),
            WithConcepts(("Artificial Intelligence", 0.8, null)),
            WithConcepts(("artificial intelligence", 0.7, null)));

        var result = await CreateService().ResolveBookAsync(bookId);

        var concept = Assert.Single(result.Concepts);
        // Tie-break: equal frequency → longest surface form → first seen. "AI" is shortest, so the
        // full name (seen before its lower-case variant) becomes canonical.
        Assert.Equal("Artificial Intelligence", concept.Name);
        Assert.Equal(new[] { "AI", "artificial intelligence" }, concept.Aliases);
        Assert.Equal(3, concept.OccurrenceCount);
        Assert.Equal(chunkIds, concept.SourceChunks);
        Assert.Equal(StableId.For("concept", "ARTIFICIAL INTELLIGENCE"), concept.Id);
    }

    // ---------- optional embedding similarity (step 4) ----------

    [Fact]
    public async Task EmbeddingSimilarity_AtOrAboveThreshold_MergesDistinctConcepts()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(
            WithConcepts(("Routine", null, null)),
            WithConcepts(("Habit", null, null)));

        // A real embedding stub: the two normalized keys are considered identical.
        var embeddings = new FakeEmbeddingSimilarity(("HABIT", "ROUTINE"));
        var result = await CreateService(embeddings).ResolveBookAsync(bookId);

        var concept = Assert.Single(result.Concepts);
        Assert.Equal("Routine", concept.Name); // first-seen key anchors the merge; longest surface wins.
        Assert.Equal(new[] { "Habit" }, concept.Aliases);
        Assert.Equal(2, concept.OccurrenceCount);
    }

    [Fact]
    public async Task NoOpEmbeddingSimilarity_NeverMerges()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(
            WithConcepts(("Routine", null, null)),
            WithConcepts(("Habit", null, null)));

        var result = await CreateService().ResolveBookAsync(bookId); // default no-op stub.

        Assert.Equal(2, result.Concepts.Count);
    }

    // ---------- relationship resolution (step 5) ----------

    [Fact]
    public async Task Relationships_ResolveToCanonicalIds_AndUnresolvableOnesAreDropped()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(new KnowledgeFragment
        {
            Concepts =
            [
                new Concept { Name = "Habit", Confidence = 0.9 },
                new Concept { Name = "Identity", Confidence = 0.9 },
            ],
            Relationships =
            [
                new Relationship { Source = "habit", Target = "IDENTITY", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "e" },
                new Relationship { Source = "Unicorn", Target = "Habit", Type = RelationshipType.Causes, Confidence = 0.5, Evidence = "e" }, // unknown endpoint
                new Relationship { Source = "Habit", Target = "habit", Type = RelationshipType.RelatedTo, Confidence = 0.5, Evidence = "e" }, // same concept after resolution
            ],
        });

        var result = await CreateService().ResolveBookAsync(bookId);

        var habit = Assert.Single(result.Concepts.Where(c => c.Name == "Habit"));
        var identity = Assert.Single(result.Concepts.Where(c => c.Name == "Identity"));

        var relationship = Assert.Single(result.Relationships);
        Assert.Equal(habit.Id, relationship.SourceConceptId); // endpoint casing normalized.
        Assert.Equal(identity.Id, relationship.TargetConceptId);
        Assert.Equal(RelationshipType.Supports, relationship.Type);
        Assert.Equal(0.7, relationship.Confidence);
        Assert.Equal(chunkIds[0], Assert.Single(relationship.SourceChunks));
        Assert.Equal(1, result.UnresolvedRelationships);
        Assert.Equal(1, result.SelfRelationships);
    }

    [Fact]
    public async Task DuplicateRelationships_AcrossChunks_MergeWithUnionOfSourceChunks()
    {
        await InitializeAsync();
        var (bookId, chunkIds) = await SeedBookWithFragmentsAsync(
            new KnowledgeFragment
            {
                Concepts = [new Concept { Name = "Habit", Confidence = 0.9 }, new Concept { Name = "Identity", Confidence = 0.9 }],
                Relationships = [new Relationship { Source = "Habit", Target = "Identity", Type = RelationshipType.Supports, Confidence = 0.7, Evidence = "e" }],
            },
            new KnowledgeFragment
            {
                Concepts = [new Concept { Name = "habit", Confidence = 0.9 }, new Concept { Name = "identity", Confidence = 0.9 }],
                Relationships = [new Relationship { Source = "habit", Target = "identity", Type = RelationshipType.Supports, Confidence = 0.6, Evidence = "e" }],
            });

        var result = await CreateService().ResolveBookAsync(bookId);

        var relationship = Assert.Single(result.Relationships);
        Assert.Equal(chunkIds, relationship.SourceChunks); // both chunks, in order.
        Assert.Equal(0.7, relationship.Confidence); // first occurrence wins, deterministically.
    }

    // ---------- determinism and error handling ----------

    [Fact]
    public async Task RepeatedRuns_ProduceIdenticalConceptIds()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(
            WithConcepts(("AI", 0.9, null)),
            WithConcepts(("Artificial Intelligence", 0.8, null)),
            WithConcepts(("Habit", 0.7, null)));

        var first = await CreateService().ResolveBookAsync(bookId);
        var second = await CreateService().ResolveBookAsync(bookId);

        Assert.Equal(first.Concepts.Select(c => c.Id), second.Concepts.Select(c => c.Id));
        Assert.Equal(first.Concepts.Select(c => c.Name), second.Concepts.Select(c => c.Name));
        Assert.Equal(first.Relationships, second.Relationships);
    }

    [Fact]
    public async Task ResolveBook_WithoutBook_Throws()
    {
        await InitializeAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => CreateService().ResolveBookAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task BookWithoutKnowledge_ReducesToEmptyResult()
    {
        await InitializeAsync();
        var (bookId, _) = await SeedBookWithFragmentsAsync(); // no chunks, no fragments.

        var result = await CreateService().ResolveBookAsync(bookId);

        Assert.Empty(result.Concepts);
        Assert.Empty(result.Relationships);
        Assert.Empty(result.Fragments);
        Assert.Equal(0, result.UnresolvedRelationships);
        Assert.Equal(0, result.SelfRelationships);
    }

    /// <summary>Hand-rolled IEmbeddingSimilarity fake (repo convention: no mocking library) that only merges the given key pair.</summary>
    private sealed class FakeEmbeddingSimilarity : IEmbeddingSimilarity
    {
        private readonly (string First, string Second) _pair;

        public FakeEmbeddingSimilarity((string First, string Second) pair) => _pair = pair;

        public double Similarity(string a, string b) =>
            (a == _pair.First && b == _pair.Second) || (a == _pair.Second && b == _pair.First) ? 1.0 : 0.0;
    }
}