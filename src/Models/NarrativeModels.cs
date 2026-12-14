using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// One step of a narrative plan (issue: Narrative Planning &amp; Output Generation): the LLM's ordered
/// explanation unit. Every referenced id must be an existing node id of the distilled graph — the planner
/// never invents concepts. JSON-serializable: this is the LLM's structured-output contract.
/// </summary>
public sealed class NarrativeStep
{
    /// <summary>Position of this step in the narrative sequence (1-based, unique across the plan).</summary>
    [JsonPropertyName("order")]
    public int Order { get; init; }

    /// <summary>Ids of the distilled-graph nodes this step explains. Must never be empty and must never reference invented ids.</summary>
    [JsonPropertyName("conceptIds")]
    public List<string>? ConceptIds { get; init; }

    /// <summary>What this step achieves in the narrative (its teaching goal).</summary>
    [JsonPropertyName("purpose")]
    public string? Purpose { get; init; }

    /// <summary>The specific ideas this step must convey, drawn from the referenced nodes.</summary>
    [JsonPropertyName("keyPoints")]
    public List<string>? KeyPoints { get; init; }

    /// <summary>Ids of nodes the reader must understand before this step makes sense (prerequisite context).</summary>
    [JsonPropertyName("requiredContext")]
    public List<string>? RequiredContext { get; init; }

    /// <summary>
    /// Pipeline-internal source provenance retained by narrative planning (issue: Source References in
    /// Generated Output): one entry per supporting chunk, each citing the distilled-graph node that
    /// referenced it. Never part of the LLM's JSON contract ([JsonIgnore]) — the model is never asked
    /// for page numbers; the output-generation stage resolves the page ranges from the persisted Chunks
    /// provenance. Null when the step's concepts carry no chunk provenance.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<SourceReference>? Sources { get; init; }
}

/// <summary>
/// The LLM's structured reply for narrative planning: the ordered step list. Target duration is supplied
/// by the caller, not the model — the plan only fixes the explanation order.
/// </summary>
public sealed class NarrativePlan
{
    [JsonPropertyName("steps")]
    public List<NarrativeStep>? Steps { get; init; }
}

/// <summary>
/// Result of the narrative planning stage: the validated, order-sorted steps plus the narrative graph
/// they were built into. The graph carries one <see cref="GraphNodeType.NarrativeStep"/> node per step
/// (SourceReferences = the step's concept ids) and Precedes edges between consecutive steps.
/// </summary>
/// <param name="Steps">The plan's steps, sorted by <see cref="NarrativeStep.Order"/>.</param>
/// <param name="Graph">The constructed narrative graph (already passed <see cref="IGraphBuilder.Validate"/> via the service).</param>
/// <param name="TargetDuration">The spoken duration this plan targets.</param>
public sealed record NarrativeGraphResult(IReadOnlyList<NarrativeStep> Steps, KnowledgeGraph Graph, TimeSpan TargetDuration);

/// <summary>
/// Result of the output generation stage (issue: Narrative Planning &amp; Output Generation): the generated
/// text plus the metrics persisted alongside it in the GeneratedOutputs row. Append-only — a new generation
/// always produces a new instance and a new row; historical results are never overwritten.
/// </summary>
/// <param name="OutputId">Id of the persisted GeneratedOutputs row.</param>
/// <param name="PipelineRunId">Id of the PipelineRuns row created for this generation.</param>
/// <param name="Content">The generated script text.</param>
/// <param name="OutputType">Markdown or PlainText (the MVP formats).</param>
/// <param name="TargetMinutes">The requested spoken duration in minutes (rounded to whole minutes for storage).</param>
/// <param name="WordCount">Whitespace-split word count of the generated script — the deterministic source-reference appendix and "What Was Left Out" section are excluded (pipeline metadata, not prose). Never an estimate.</param>
/// <param name="ArtifactHash">SHA-256 hex digest (lowercase) of the exact content stored.</param>
public sealed record GeneratedOutput(
    Guid OutputId,
    Guid PipelineRunId,
    string Content,
    OutputType OutputType,
    int TargetMinutes,
    int WordCount,
    string ArtifactHash);