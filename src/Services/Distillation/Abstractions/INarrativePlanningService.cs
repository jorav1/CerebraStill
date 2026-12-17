using CerebraStill.Models;
using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Distillation.Abstractions;

/// <summary>
/// The narrative planning stage (issue: Narrative Planning &amp; Output Generation; docs/architecture.md:
/// Narrative Planning): the second LLM stage. Turns a <see cref="DistillationGraph"/> into a validated,
/// ordered narrative plan whose every referenced concept id exists in the distilled graph — the LLM
/// never invents concepts. The plan is then built into a deterministic narrative graph
/// (NarrativeStep nodes + Precedes edges) and checked with <see cref="IGraphBuilder.Validate"/>.
/// </summary>
public interface INarrativePlanningService
{
    /// <summary>
    /// Plans the narrative for a distilled graph: asks the LLM for an ordered step plan, validates it
    /// (no invented ids, unique consecutive orders, non-empty steps), and builds the narrative graph.
    /// An empty distilled graph yields an empty result without an LLM call.
    /// The input graph is never mutated.
    /// </summary>
    /// <param name="focusInstructions">Optional untrusted user guidance that refines the plan's emphasis only.
    /// It never overrides the system rules and never authorizes concepts that are not in <paramref name="graph"/>;
    /// null or whitespace-only behaves exactly like no focus at all.</param>
    /// <exception cref="ArgumentNullException"><paramref name="graph"/> is null.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">The LLM server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested or the LLM timeout elapsed.</exception>
    /// <exception cref="LlmInvalidResponseException">The model output was not a valid narrative plan (invented ids, duplicate or gapped orders, empty steps, missing purposes).</exception>
    /// <exception cref="GraphValidationException">The constructed narrative graph failed graph validation (should not happen for valid plans).</exception>
    Task<NarrativeGraphResult> PlanAsync(DistillationGraph graph, TimeSpan targetDuration, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null, string? focusInstructions = null);
}