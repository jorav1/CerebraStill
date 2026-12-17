using CerebraStill.Models;
using CerebraStill.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Distillation;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Distillation.Abstractions;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Project;

namespace CerebraStill.Tests;

/// <summary>
/// Narrative planning tests (issue: Narrative Planning &amp; Output Generation).
/// The LLM is mocked with a hand-rolled fake (repo convention: no mocking library), mirroring
/// FakeLLMService in KnowledgeExtractionTests but generalized to queued NarrativePlan results.
/// </summary>
public sealed class NarrativePlanningTests
{
    /// <summary>A distilled graph with three nodes the planner may reference.</summary>
    private static DistillationGraph SampleGraph() => new()
    {
        SelectedNodes =
        [
            new GraphNode { Id = "concept-1", Type = GraphNodeType.Concept, Properties = new() { ["name"] = "Habit" }, SourceReferences = ["chunk-1"] },
            new GraphNode { Id = "concept-2", Type = GraphNodeType.Concept, Properties = new() { ["name"] = "Identity" }, SourceReferences = ["chunk-1"] },
            new GraphNode { Id = "claim-1", Type = GraphNodeType.Claim, Properties = new() { ["text"] = "Habits compound over time." }, SourceReferences = ["chunk-2"] },
        ],
        TargetDuration = TimeSpan.FromMinutes(2),
    };

    /// <summary>
    /// The sample graph plus one prerequisite edge: concept-2 DependsOn concept-1, so concept-1 is a
    /// foundational concept that must be explained before concept-2 (issue: Improve Narrative Coherence).
    /// </summary>
    private static DistillationGraph SampleGraphWithDependency()
    {
        var graph = SampleGraph();
        graph.SelectedEdges.Add(new GraphEdge
        {
            Id = "edge-1",
            Source = "concept-2",
            Target = "concept-1",
            Type = RelationshipType.DependsOn,
            Weight = 1.0,
            SourceReferences = ["chunk-1"],
        });
        return graph;
    }
    /// <summary>A valid three-step plan referencing only the sample graph's ids.</summary>
    private static NarrativePlan ValidPlan() => new()
    {
        Steps =
        [
            new NarrativeStep { Order = 1, ConceptIds = ["concept-1"], Purpose = "Open with the central idea.", KeyPoints = ["Habits are the compound interest of self-improvement."], RequiredContext = [] },
            new NarrativeStep { Order = 2, ConceptIds = ["concept-2", "claim-1"], Purpose = "Show how habits shape identity.", KeyPoints = ["Every action is a vote."], RequiredContext = ["concept-1"] },
            new NarrativeStep { Order = 3, ConceptIds = ["claim-1"], Purpose = "Close on what the reader can do.", KeyPoints = [], RequiredContext = ["concept-1", "concept-2"] },
        ],
    };

    private static NarrativePlanningService CreateService(ILLMService llm) => new(llm, new GraphBuilder(), new PromptStore(), new DistillationSettings()); // defaults only — these tests never load or save a file

    /// <summary>Returns a copy of <paramref name="plan"/> with the step at <paramref name="index"/> replaced (init-only contract).</summary>
    private static NarrativePlan WithStep(NarrativePlan plan, int index, NarrativeStep step)
    {
        var steps = plan.Steps!.ToArray();
        steps[index] = step;
        return new NarrativePlan { Steps = [.. steps] };
    }

    // ---------- valid planning ----------

    [Fact]
    public async Task ValidPlan_ReturnsOrderedStepsAndValidNarrativeGraph()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        var result = await CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        // Ordered steps, as planned.
        Assert.Equal(new[] { 1, 2, 3 }, result.Steps.Select(s => s.Order));
        Assert.Equal("Open with the central idea.", result.Steps[0].Purpose);
        Assert.Equal(TimeSpan.FromMinutes(2), result.TargetDuration);

        // The prompt must carry the versioned template and every available node id.
        Assert.Equal(NarrativePlanningPrompt.PromptVersion, llm.Prompts[0].PromptVersion);
        Assert.NotNull(llm.Prompts[0].SystemPrompt);
        Assert.Contains("concept-1", llm.Prompts[0].UserPrompt);
        Assert.Contains("claim-1", llm.Prompts[0].UserPrompt);

        // Narrative graph: one NarrativeStep node per step, traceable to the step's concept ids.
        var nodes = result.Graph.Nodes!;
        Assert.Equal(3, nodes.Count);
        Assert.All(nodes, n => Assert.Equal(GraphNodeType.NarrativeStep, n.Type));
        Assert.All(nodes, n => Assert.False(string.IsNullOrEmpty(n.SourceReferences!.ToString())));
        Assert.Equal(new[] { "concept-1" }, nodes[0].SourceReferences);
        Assert.Equal(new[] { "claim-1", "concept-2" }, nodes[1].SourceReferences!.OrderBy(id => id, StringComparer.Ordinal));

        // Precedes edges between consecutive steps, each traceable (never empty source references).
        var edges = result.Graph.Edges!;
        Assert.Equal(2, edges.Count);
        Assert.All(edges, e => Assert.Equal(RelationshipType.Precedes, e.Type));
        Assert.All(edges, e => Assert.False(string.IsNullOrEmpty(e.SourceReferences!.ToString())));
        Assert.Equal(nodes[0].Id, edges[0].Source);
        Assert.Equal(nodes[1].Id, edges[0].Target);
        Assert.Equal(nodes[1].Id, edges[1].Source);
        Assert.Equal(nodes[2].Id, edges[1].Target);

        // The constructed graph passes the shared graph validation (ids unique, edges resolve, references present).
        new GraphBuilder().Validate(result.Graph);
    }

    [Fact]
    public async Task ValidPlan_StepsRetainChunkProvenanceFromGraphNodes()
    {
        var result = await CreateService(new FakeLLMService().Queue(ValidPlan())).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        // Every SourceReference of a referenced distilled-graph node is a chunk id (the graph builder's
        // convention), kept together with the citing node id; concept ids are ordinal-ordered
        // ("claim-1" < "concept-2"), duplicates dropped. Pages and book identity stay unresolved —
        // they come from persisted provenance in the output-generation stage, never from the plan.
        Assert.Equal(
            new[] { new SourceReference { ChunkId = "chunk-1", NodeId = "concept-1" } },
            result.Steps[0].Sources);
        Assert.Equal(
            new[] { new SourceReference { ChunkId = "chunk-2", NodeId = "claim-1" },
                    new SourceReference { ChunkId = "chunk-1", NodeId = "concept-2" } },
            result.Steps[1].Sources);
        Assert.Equal(
            new[] { new SourceReference { ChunkId = "chunk-2", NodeId = "claim-1" } },
            result.Steps[2].Sources);
        Assert.All(result.Steps.SelectMany(s => s.Sources ?? []), reference =>
        {
            Assert.Null(reference.BookId);
            Assert.Null(reference.StartPage);
            Assert.Null(reference.EndPage);
        });
    }

    [Fact]
    public async Task RenumberedSteps_KeepTheirRetainedSources()
    {
        // Step 1 is dropped (all its concepts invented); the survivors are renumbered — their retained
        // provenance must travel with them (issue: Source References in Generated Output).
        var plan = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = ["concept-99"], Purpose = "Open with the central idea." });

        var result = await CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.Equal(2, result.Steps.Count);
        Assert.Equal(new[] { 1, 2 }, result.Steps.Select(s => s.Order));
        Assert.Equal(
            new[] { new SourceReference { ChunkId = "chunk-2", NodeId = "claim-1" },
                    new SourceReference { ChunkId = "chunk-1", NodeId = "concept-2" } },
            result.Steps[0].Sources);
        Assert.Equal(
            new[] { new SourceReference { ChunkId = "chunk-2", NodeId = "claim-1" } },
            result.Steps[1].Sources);
    }

    [Fact]
    public async Task SamePlan_ProducesDeterministicNodeIds()
    {
        var first = await CreateService(new FakeLLMService().Queue(ValidPlan())).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));
        var second = await CreateService(new FakeLLMService().Queue(ValidPlan())).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        // StableId only — no GUIDs, no time values: the same plan always yields the same ids.
        Assert.Equal(
            first.Graph.Nodes!.Select(n => n.Id),
            second.Graph.Nodes!.Select(n => n.Id));
        Assert.Equal(
            first.Graph.Edges!.Select(e => e.Id),
            second.Graph.Edges!.Select(e => e.Id));
    }

    [Fact]
    public async Task InputGraph_IsNeverMutated()
    {
        var graph = SampleGraph();
        var before = graph.SelectedNodes.Select(n => n.Id).ToList();

        await CreateService(new FakeLLMService().Queue(ValidPlan())).PlanAsync(graph, TimeSpan.FromMinutes(2));

        Assert.Equal(before, graph.SelectedNodes.Select(n => n.Id));
        Assert.All(graph.SelectedNodes, n => Assert.NotEqual(GraphNodeType.NarrativeStep, n.Type));
    }

    // ---------- invalid LLM output ----------

    [Fact]
    public async Task InventedConceptId_IsDropped_StepSurvivesWithItsValidIds()
    {
        // Step 0 references one invented id and one valid id — the invented one is dropped, the step stays.
        var plan = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = ["concept-99", "concept-1"], Purpose = "Open with the central idea." });

        var result = await CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.Equal(3, result.Steps.Count);
        Assert.Equal(new[] { "concept-1" }, result.Steps[0].ConceptIds);
        Assert.Equal(new[] { 1, 2, 3 }, result.Steps.Select(s => s.Order));
    }

    [Fact]
    public async Task StepWhoseConceptsAreAllInvented_IsDropped_AndOrdersRenumber()
    {
        // A local model cannot reproduce the stable-hash ids, so it invents plausible-looking ones; a step
        // left without a single valid concept cannot be traced and is dropped instead of failing the run.
        var plan = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = ["concept-99"], Purpose = "Open with the central idea." });

        var result = await CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.Equal(2, result.Steps.Count);
        Assert.Equal(new[] { 1, 2 }, result.Steps.Select(s => s.Order)); // renumbered, no gap
        Assert.Equal("Show how habits shape identity.", result.Steps[0].Purpose);
    }

    [Fact]
    public async Task InventedRequiredContextId_IsDropped_StepSurvives()
    {
        var plan = WithStep(ValidPlan(), 1, new NarrativeStep { Order = 2, ConceptIds = ["concept-2", "claim-1"], Purpose = "Show how habits shape identity.", RequiredContext = ["not-a-node"] });

        var result = await CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.Equal(3, result.Steps.Count);
        Assert.Empty(result.Steps[1].RequiredContext!);
    }

    [Fact]
    public async Task AllStepsInvented_IsRejected()
    {
        // Nothing traceable remains — the only case where invented ids still fail the plan (and get a retry).
        var plan = new NarrativePlan
        {
            Steps =
            [
                new NarrativeStep { Order = 1, ConceptIds = ["concept-99"], Purpose = "Open with the central idea." },
                new NarrativeStep { Order = 2, ConceptIds = ["claim-42"], Purpose = "Show how habits shape identity." },
            ],
        };

        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task InventedIds_Repair_IsWrittenToTheRunLog()
    {
        var plan = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = ["concept-99", "concept-1"], Purpose = "Open with the central idea." });
        var logger = new RecordingRunLogger();

        await CreateService(new FakeLLMService().Queue(plan))
            .PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2), CancellationToken.None, logger);

        // The plan also repeats claim-1 across steps 2–3, so the run log carries a repetition line too —
        // filter for the repair line this test is about.
        var line = Assert.Single(logger.Lines, l => l.Contains("repaired"));
        Assert.Contains("repaired", line);
        Assert.Contains("concept-99", line); // the invented id is named so a run stays diagnosable
    }

    [Fact]
    public async Task DuplicateOrder_IsRejected()
    {
        var plan = WithStep(ValidPlan(), 1, new NarrativeStep { Order = 1, ConceptIds = ["concept-2"], Purpose = "Show how habits shape identity." });

        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task GappedOrder_IsRejected()
    {
        var plan = WithStep(ValidPlan(), 2, new NarrativeStep { Order = 5, ConceptIds = ["claim-1"], Purpose = "Close on what the reader can do." }); // 1, 2, 5 — not a coherent sequence.

        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(plan)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task EmptySteps_IsRejected()
    {
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(new NarrativePlan { Steps = [] })).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(new NarrativePlan())).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task StepWithoutPurposeOrConcepts_IsRejected()
    {
        var noPurpose = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = ["concept-1"], Purpose = "  " });
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(noPurpose)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));

        var noConcepts = WithStep(ValidPlan(), 0, new NarrativeStep { Order = 1, ConceptIds = [], Purpose = "Open with the central idea." });
        await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(new FakeLLMService().Queue(noConcepts)).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task LlmException_PropagatesUnchanged()
    {
        var llm = new FakeLLMService().FailWith(new LlmInvalidResponseException("malformed JSON"));

        var ex = await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2)));
        Assert.Equal("malformed JSON", ex.Message);
    }

    // ---------- narrative coherence (issue: Improve Narrative Coherence) ----------

    [Fact]
    public async Task PrerequisiteExplainedAfterItsDependent_IsRejected_WithARetryableReason()
    {
        // concept-2 DependsOn concept-1, but the plan explains concept-2 first — a fixable ordering
        // violation, so it is rejected (not repaired) and every retry carries the actionable reason.
        var plan = new NarrativePlan
        {
            Steps =
            [
                new NarrativeStep { Order = 1, ConceptIds = ["concept-2"], Purpose = "Show how habits shape identity.", KeyPoints = [] },
                new NarrativeStep { Order = 2, ConceptIds = ["concept-1"], Purpose = "Introduce the habit concept.", KeyPoints = [] },
            ],
        };
        var llm = new FakeLLMService().Queue(plan);
        var logger = new RecordingRunLogger();

        var ex = await Assert.ThrowsAsync<LlmInvalidResponseException>(
            () => CreateService(llm).PlanAsync(SampleGraphWithDependency(), TimeSpan.FromMinutes(2), CancellationToken.None, logger));
        Assert.Contains("prerequisite order", ex.Message);
        Assert.Contains("concept-2", ex.Message);
        Assert.Contains("concept-1", ex.Message);

        // Retried up to StructuredLlmRetry.MaxAttempts, each retry appending the rejection reason.
        Assert.Equal(StructuredLlmRetry.MaxAttempts, llm.CallCount);
        Assert.Contains("Your previous response was rejected", llm.Prompts[1].UserPrompt);
        Assert.Contains("prerequisite order", llm.Prompts[1].UserPrompt);
    }

    [Fact]
    public async Task PrerequisiteMissingFromPlan_IsLoggedNotRejected()
    {
        // The plan never covers the prerequisite — no deterministic repair exists, so the plan is
        // accepted and the coverage gap is logged instead of failing the run after retries.
        var plan = new NarrativePlan
        {
            Steps = [new NarrativeStep { Order = 1, ConceptIds = ["concept-2"], Purpose = "Show how habits shape identity.", KeyPoints = [] }],
        };
        var logger = new RecordingRunLogger();

        var result = await CreateService(new FakeLLMService().Queue(plan))
            .PlanAsync(SampleGraphWithDependency(), TimeSpan.FromMinutes(2), CancellationToken.None, logger);

        Assert.Single(result.Steps);
        var line = Assert.Single(logger.Lines);
        Assert.Contains("coverage gap", line);
        Assert.Contains("concept-1", line);
    }

    [Fact]
    public async Task RepeatedConcept_AcrossSteps_IsLoggedNotRejected()
    {
        // ValidPlan explains claim-1 in steps 2 and 3 — repetition across steps can be deliberate
        // reinforcement, so it is detected and logged once, not rejected.
        var logger = new RecordingRunLogger();

        var result = await CreateService(new FakeLLMService().Queue(ValidPlan()))
            .PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2), CancellationToken.None, logger);

        Assert.Equal(3, result.Steps.Count); // accepted
        var line = Assert.Single(logger.Lines, l => l.Contains("repeats"));
        Assert.Contains("claim-1", line);
    }

    [Fact]
    public async Task UserPrompt_ContainsDependencyEdges_AndTheCoherenceRulesAreServed()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        await CreateService(llm).PlanAsync(SampleGraphWithDependency(), TimeSpan.FromMinutes(2));

        Assert.Equal("narrative-planning-2.0", NarrativePlanningPrompt.PromptVersion);
        var prompt = llm.Prompts[0];
        Assert.Contains("Dependencies", prompt.UserPrompt);
        Assert.Contains("- concept-2 --DependsOn--> concept-1", prompt.UserPrompt);
        // The issue's narrative requirements are part of the served system prompt.
        Assert.Contains("Central thesis first", prompt.SystemPrompt);
        Assert.Contains("Foundational concepts first", prompt.SystemPrompt);
        Assert.Contains("Grouped arguments", prompt.SystemPrompt);
        Assert.Contains("Cause and effect", prompt.SystemPrompt);
        Assert.Contains("Coherent conclusion", prompt.SystemPrompt);
    }

    [Fact]
    public async Task NoDependencyEdges_NoDependenciesSectionInPrompt()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        await CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.DoesNotContain("Dependencies", llm.Prompts[0].UserPrompt);
    }

    // ---------- empty graph ----------

    [Fact]
    public async Task EmptyGraph_ReturnsEmptyResultWithoutLlmCall()
    {
        var llm = new FakeLLMService();

        var result = await CreateService(llm).PlanAsync(new DistillationGraph(), TimeSpan.FromMinutes(1));

        Assert.Equal(0, llm.CallCount);
        Assert.Empty(result.Steps);
        Assert.Empty(result.Graph.Nodes!);
        Assert.Empty(result.Graph.Edges!);
    }

    // ---------- focus instructions (issue: Custom Focus Instructions) ----------

    [Fact]
    public async Task FocusInstructions_AppearDelimitedInUserPrompt_SystemPromptUnchanged()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        await CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2), default, null, "Explain the underlying technical concepts.");

        var prompt = llm.Prompts[0];
        Assert.Contains("<focus-instructions>", prompt.UserPrompt);
        Assert.Contains("Explain the underlying technical concepts.", prompt.UserPrompt);
        Assert.Contains("</focus-instructions>", prompt.UserPrompt);
        // The framing line keeps the untrusted text non-authoritative.
        Assert.Contains("never override the rules above", prompt.UserPrompt);
        // The system prompt is the untouched template: focus never becomes system-level instruction.
        Assert.Equal(NarrativePlanningPrompt.SystemPrompt, prompt.SystemPrompt);
    }

    [Fact]
    public async Task NoFocus_NoFocusSectionInPrompt()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        await CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2));

        Assert.DoesNotContain("<focus-instructions>", llm.Prompts[0].UserPrompt);
        Assert.Equal(NarrativePlanningPrompt.SystemPrompt, llm.Prompts[0].SystemPrompt);
    }

    [Fact]
    public async Task WhitespaceOnlyFocus_BehavesLikeNoFocus()
    {
        var llm = new FakeLLMService().Queue(ValidPlan());

        await CreateService(llm).PlanAsync(SampleGraph(), TimeSpan.FromMinutes(2), default, null, "   ");

        Assert.DoesNotContain("<focus-instructions>", llm.Prompts[0].UserPrompt);
    }

    // ---------- DI registration ----------

    [Fact]
    public void AddCerebraStill_RegistersNarrativePlanningService()
    {
        var services = new ServiceCollection().AddCerebraStill();
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<INarrativePlanningService>());
        Assert.NotNull(provider.GetRequiredService<IOutputGenerationService>());
    }

    // ---------- fakes ----------

    /// <summary>
    /// Hand-rolled ILLMService fake (repo convention: no mocking library). Serves queued structured results,
    /// repeats the last outcome when the queue runs out, and can throw a configured exception on a call.
    /// </summary>
    private sealed class FakeLLMService : ILLMService
    {
        private readonly List<object> _outcomes = new();

        /// <summary>Every prompt the service received, in order.</summary>
        public List<Prompt> Prompts { get; } = new();

        public int CallCount => Prompts.Count;

        public FakeLLMService Queue(NarrativePlan plan) { _outcomes.Add(plan); return this; }

        public FakeLLMService FailWith(Exception exception) { _outcomes.Add(exception); return this; }

        public Task<T> GenerateStructuredAsync<T>(Prompt prompt, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            var outcome = _outcomes[Math.Min(Prompts.Count - 1, _outcomes.Count - 1)];
            if (outcome is Exception exception)
                throw exception;
            return Task.FromResult((T)outcome);
        }

        public Task<LlmCompletionResult> CompleteAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<string> StreamChatAsync(Prompt prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Collects log lines in memory (hand-rolled — repo convention, no mocking library).</summary>
    private sealed class RecordingRunLogger : IPipelineRunLogger
    {
        public List<string> Lines { get; } = [];
        public string FilePath => "memory";
        public void Log(string message) => Lines.Add(message);
    }
}