using CerebraStill.Models;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Distillation.Abstractions;
using CerebraStill.Services.Llm;

namespace CerebraStill.Services.Distillation;

/// <inheritdoc/>
public sealed class NarrativePlanningService : INarrativePlanningService
{
    private readonly ILLMService _llm;
    private readonly IPromptStore _prompts;
    private readonly IGraphBuilder _graphBuilder;
    private readonly DistillationSettings _settings;

    /// <param name="llm">Local LLM abstraction — supplies the structured narrative plan.</param>
    /// <param name="graphBuilder">Existing validator, reused so the narrative graph is checked with the same integrity rules.</param>
    /// <param name="prompts">Effective system-prompt source — user overrides apply live.</param>
    /// <param name="settings">Distillation configuration — supplies the dependency edge types used by the deterministic prerequisite-ordering validation (issue: Improve Narrative Coherence).</param>
    public NarrativePlanningService(ILLMService llm, IGraphBuilder graphBuilder, IPromptStore prompts, DistillationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(graphBuilder);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(settings);
        _llm = llm;
        _graphBuilder = graphBuilder;
        _prompts = prompts;
        _settings = settings;
    }

    /// <inheritdoc/>
    public async Task<NarrativeGraphResult> PlanAsync(DistillationGraph graph, TimeSpan targetDuration, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null, string? focusInstructions = null)
    {
        ArgumentNullException.ThrowIfNull(graph);

        // Empty distilled graph → empty narrative, no LLM call (DistillationService returns an empty result for an empty input).
        if (graph.SelectedNodes.Count == 0)
            return new NarrativeGraphResult([], new KnowledgeGraph { Nodes = [], Edges = [], Metadata = new() }, targetDuration);

        var prompt = new Prompt(
            _prompts.GetSystemPrompt(PromptKind.NarrativePlanning),
            NarrativePlanningPrompt.BuildUserPrompt(graph, targetDuration, focusInstructions),
            _prompts.GetPromptVersion(PromptKind.NarrativePlanning));

        // LLM contract exceptions (HttpRequestException, OperationCanceledException) propagate unchanged.
        // Compliance failures (invalid plan shape) are retried with the rejection reason appended to the prompt.
        var steps = await StructuredLlmRetry.RunAsync(
            async (p, ct) =>
            {
                var result = await _llm.GenerateStructuredAsync<NarrativePlan>(p, ct);
                return Validate(result, graph, _settings, log);
            },
            prompt,
            cancellationToken,
            log);
        var narrativeGraph = BuildNarrativeGraph(steps, targetDuration);
        _graphBuilder.Validate(narrativeGraph);

        return new NarrativeGraphResult(steps, narrativeGraph, targetDuration);
    }

    /// <summary>
    /// <summary>
    /// Validates the LLM's plan deterministically before it is accepted: steps must be present and non-empty,
    /// every step needs a purpose and at least one concept, and orders must be present, unique and form a
    /// coherent 1-based consecutive sequence. Invented concept ids are repaired rather than fatal — concept
    /// ids are stable hashes a local model cannot reproduce verbatim, so it invents plausible-looking ones
    /// instead; unknown references are dropped, a step left without any valid concept cannot be traced and
    /// is dropped with it, and survivors are renumbered into a coherent sequence. Only structural violations
    /// (or a plan left with nothing valid) throw, so a retry can correct them. On top of that, the
    /// graph's prerequisite edges (DistillationSettings.DependencyEdgeTypes — issue: Improve Narrative
    /// Coherence) are checked deterministically: a concept explained before its prerequisite is rejected
    /// with an actionable reason; a prerequisite the plan never covers and concepts repeated across steps
    /// are logged, not rejected.
    /// </summary>
    internal static IReadOnlyList<NarrativeStep> Validate(
        NarrativePlan? plan, DistillationGraph graph, DistillationSettings settings, IPipelineRunLogger? log = null)
    {
        if (plan?.Steps is null || plan.Steps.Count == 0)
            throw new LlmInvalidResponseException("Narrative plan contains no steps.");

        var knownIds = graph.SelectedNodes
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);

        // Node lookup for the per-step source provenance (issue: Source References in Generated Output).
        var nodesById = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        foreach (var node in graph.SelectedNodes)
            nodesById.TryAdd(node.Id, node);

        var survivors = new List<NarrativeStep>();
        var droppedReferences = 0;
        var droppedSteps = 0;
        string? exampleInventedId = null;

        foreach (var (index, step) in plan.Steps.Index())
        {
            if (string.IsNullOrWhiteSpace(step.Purpose))
                throw new LlmInvalidResponseException($"Narrative step {index} is missing its purpose.");
            if (step.ConceptIds is null || step.ConceptIds.Count == 0)
                throw new LlmInvalidResponseException($"Narrative step {index} references no concepts.");

            // Unknown ids are dropped, not fatal: they are the model inventing hashes it cannot copy from
            // the prompt, and the rest of the plan is usually fine.
            var conceptIds = step.ConceptIds.Where(knownIds.Contains).ToList();
            var requiredContext = step.RequiredContext is null
                ? null
                : step.RequiredContext.Where(knownIds.Contains).ToList();
            var dropped = (step.ConceptIds.Count - conceptIds.Count)
                        + ((step.RequiredContext?.Count ?? 0) - (requiredContext?.Count ?? 0));
            if (dropped > 0)
                exampleInventedId ??= step.ConceptIds.Concat(step.RequiredContext ?? []).First(id => !knownIds.Contains(id));
            droppedReferences += dropped;

            if (conceptIds.Count == 0)
            {
                droppedSteps++;
                continue; // an untraceable step cannot enter the narrative graph — SourceReferences must be non-empty
            }

            survivors.Add(new NarrativeStep
            {
                Order = step.Order, // renumbered once the final drop count is known
                ConceptIds = conceptIds,
                Purpose = step.Purpose,
                KeyPoints = step.KeyPoints,
                RequiredContext = requiredContext,
                Sources = BuildStepSources(conceptIds, nodesById),
            });
        }

        if (survivors.Count == 0)
            throw new LlmInvalidResponseException(
                "Every narrative step references invented concept ids — no traceable steps remain.");

        if (droppedReferences > 0 || droppedSteps > 0)
            log?.Log($"Narrative plan repaired: dropped {droppedReferences} invented concept-id reference(s)" +
                     (exampleInventedId is null ? "" : $" (e.g. '{exampleInventedId}')") +
                     (droppedSteps > 0 ? $" and {droppedSteps} step(s) with no valid concepts" : "") + ".");

        // Orders must be unique and form a coherent 1-based consecutive sequence (logical progression is inspectable).
        var orders = plan.Steps.Select(s => s.Order).ToList();
        if (orders.Distinct().Count() != orders.Count)
            throw new LlmInvalidResponseException("Narrative plan has duplicate step orders.");
        var expected = Enumerable.Range(1, orders.Count).ToList();
        if (!orders.OrderBy(o => o).SequenceEqual(expected))
            throw new LlmInvalidResponseException("Narrative plan step orders must be a unique 1-based consecutive sequence.");

        // Renumber the survivors so drops leave no gap in the sequence.
        var result = new List<NarrativeStep>(survivors.Count);
        var position = 1;
        foreach (var step in survivors.OrderBy(s => s.Order))
        {
            result.Add(step.Order == position ? step : new NarrativeStep
            {
                Order = position,
                ConceptIds = step.ConceptIds!,
                Purpose = step.Purpose!,
                KeyPoints = step.KeyPoints,
                RequiredContext = step.RequiredContext,
                Sources = step.Sources,
            });
            position++;
        }
        // Deterministic coherence checks (issue: Improve Narrative Coherence): the graph's prerequisite
        // edges must not be explained after their dependents. The dependency map is a flat lookup and the
        // check only compares step positions, so dependency cycles cannot loop or crash.
        var dependencyTargets = BuildDependencyTargets(graph, settings);
        var firstStepByConcept = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var step in result)
            foreach (var conceptId in step.ConceptIds!)
                firstStepByConcept.TryAdd(conceptId, step.Order);

        var orderingViolations = new List<string>();
        var missingPrerequisites = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var step in result)
            foreach (var conceptId in step.ConceptIds!.OrderBy(id => id, StringComparer.Ordinal))
                foreach (var target in dependencyTargets.GetValueOrDefault(conceptId, []))
                {
                    if (firstStepByConcept.TryGetValue(target, out var targetOrder) && targetOrder > step.Order)
                        orderingViolations.Add(
                            $"step {step.Order} explains '{conceptId}' before its prerequisite '{target}' (covered in step {targetOrder})");
                    else if (!firstStepByConcept.ContainsKey(target))
                        missingPrerequisites.Add(target);
                }

        if (orderingViolations.Count > 0)
            throw new LlmInvalidResponseException(
                "Narrative plan violates prerequisite order — move each foundational concept to a step at or before the step explaining its dependent: " +
                string.Join("; ", orderingViolations) + ".");

        // A prerequisite the plan never covers cannot be ordered deterministically without inventing a
        // step, and rejecting would fail the run after retries — so it stays a logged coverage gap.
        foreach (var target in missingPrerequisites)
            log?.Log($"Narrative plan coverage gap: prerequisite '{target}' is not covered by any step.");

        // Repeated concepts are detected, not rejected: repetition across steps can be deliberate
        // reinforcement. Ordinal-ordered for a deterministic log line.
        var stepsPerConcept = new Dictionary<string, int>(StringComparer.Ordinal);
        var repeatedConcepts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var step in result)
            foreach (var conceptId in step.ConceptIds!.Distinct(StringComparer.Ordinal))
            {
                stepsPerConcept[conceptId] = stepsPerConcept.GetValueOrDefault(conceptId) + 1;
                if (stepsPerConcept[conceptId] == 2)
                    repeatedConcepts.Add(conceptId);
            }
        if (repeatedConcepts.Count > 0)
            log?.Log("Narrative plan repeats concepts across steps (possibly deliberate reinforcement): " +
                     string.Join(", ", repeatedConcepts) + ".");

        return result;
    }

    /// <summary>
    /// Maps each known node id to its prerequisite targets over the settings' dependency edge types
    /// (issue: Improve Narrative Coherence; "A DependsOn B" → B is a prerequisite of A). Only edges whose
    /// endpoints are both selected nodes count, ordinal-ordered by edge id for determinism. A flat map,
    /// so dependency cycles are safe: the ordering check only compares step positions, it never
    /// traverses the map.
    /// </summary>
    private static Dictionary<string, List<string>> BuildDependencyTargets(DistillationGraph graph, DistillationSettings settings)
    {
        var knownIds = graph.SelectedNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var targets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in graph.SelectedEdges
                     .Where(e => settings.DependencyEdgeTypes.Contains(e.Type))
                     .OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            if (!knownIds.Contains(edge.Source) || !knownIds.Contains(edge.Target))
                continue;
            if (!targets.TryGetValue(edge.Source, out var list))
                targets[edge.Source] = list = [];
            if (!list.Contains(edge.Target, StringComparer.Ordinal))
                list.Add(edge.Target);
        }
        return targets;
    }

    /// <summary>
    /// Retains the chunk-level provenance behind a step's concepts (issue: Source References in
    /// Generated Output): every SourceReference of the referenced distilled-graph nodes is a chunk id
    /// (the graph builder writes chunk ids there), so the step's supporting chunks are kept together
    /// with the citing node id for the output-generation stage, which resolves the page ranges from
    /// the persisted Chunks table. Concept ids are ordinal-ordered and (node, chunk) duplicates
    /// dropped so the retained list is deterministic — planning never invents pages or references.
    /// </summary>
    private static IReadOnlyList<SourceReference>? BuildStepSources(
        IReadOnlyList<string> conceptIds, IReadOnlyDictionary<string, GraphNode> nodesById)
    {
        var sources = new List<SourceReference>();
        var seen = new HashSet<string>(StringComparer.Ordinal); // "nodeId|chunkId" pairs, ordinal-ordered.
        foreach (var conceptId in conceptIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (!nodesById.TryGetValue(conceptId, out var node))
                continue; // defensive — the caller already filtered to the graph's known ids.
            foreach (var chunkRef in node.SourceReferences ?? [])
            {
                if (seen.Add(conceptId + '|' + chunkRef))
                    sources.Add(new SourceReference { ChunkId = chunkRef, NodeId = conceptId });
            }
        }

        return sources.Count == 0 ? null : sources;
    }

    /// <summary>
    /// Builds the narrative graph deterministically: one NarrativeStep node per step (id via StableId, never a GUID;
    /// SourceReferences = the step's concept ids so traceability is mandatory per IGraphBuilder.Validate) and
    /// Precedes edges between consecutive steps. The input graph is never mutated.
    /// </summary>
    private KnowledgeGraph BuildNarrativeGraph(IReadOnlyList<NarrativeStep> steps, TimeSpan targetDuration)
    {
        var nodes = new List<GraphNode>(steps.Count);
        var edges = new List<GraphEdge>(steps.Count - 1);
        string? previousId = null;
        List<string> previousConceptIds = [];

        foreach (var step in steps)
        {
            var conceptIds = (step.ConceptIds ?? []).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var nodeId = StableId.For("narrative", $"step-{step.Order}-{string.Join('|', conceptIds)}");

            nodes.Add(new GraphNode
            {
                Id = nodeId,
                Type = GraphNodeType.NarrativeStep,
                Properties = new(StringComparer.Ordinal)
                {
                    ["order"] = step.Order.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["purpose"] = step.Purpose!,
                    ["keyPoints"] = string.Join("\n", step.KeyPoints ?? []),
                },
                SourceReferences = conceptIds,
            });

            if (previousId is not null)
            {
                // Precedes edge carries the union of both steps' concept ids as source references (never empty).
                var edgeRefs = conceptIds.Concat(previousConceptIds)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToList();
                edges.Add(new GraphEdge
                {
                    Id = StableId.For("narrative-edge", $"{previousId}->{nodeId}"),
                    Source = previousId,
                    Target = nodeId,
                    Type = RelationshipType.Precedes,
                    Weight = 1.0,
                    SourceReferences = edgeRefs,
                });
            }

            previousId = nodeId;
            previousConceptIds = conceptIds;
        }

        return new KnowledgeGraph
        {
            Nodes = nodes,
            Edges = edges,
            Metadata = new(StringComparer.Ordinal)
            {
                ["stepCount"] = steps.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["targetMinutes"] = targetDuration.TotalMinutes.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                ["promptVersion"] = _prompts.GetPromptVersion(PromptKind.NarrativePlanning),
            },
        };
    }
}