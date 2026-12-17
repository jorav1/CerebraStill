namespace CerebraStill.Services.Project.Abstractions;

/// <summary>The LLM prompt kinds: the three pipeline stages plus figure description (issue: Figure Information Pipeline, phase 2).</summary>
public enum PromptKind
{
    KnowledgeExtraction,
    NarrativePlanning,
    OutputGeneration,
    FigureDescription, // optional vision enrichment prompt (issue: Figure Information Pipeline, phase 2)
}

/// <summary>
/// The effective system prompts sent to the LLM: a user override when one is saved, otherwise the
/// built-in default from the prompt template classes. Overrides persist as JSON in the workspace
/// (prompts.json, next to the database) and apply live — the DI singleton is mutated on save, so the
/// next pipeline run picks edits up without a restart.
/// </summary>
public interface IPromptStore
{
    /// <summary>The system prompt that will actually be sent for this stage (override or default).</summary>
    string GetSystemPrompt(PromptKind kind);

    /// <summary>The built-in default system prompt for this stage.</summary>
    string GetDefaultSystemPrompt(PromptKind kind);

    /// <summary>
    /// Prompt revision written into Prompt records, narrative metadata and ChunkKnowledge rows: the
    /// template version, or that version plus a user-edit marker when an override is in effect — so
    /// artifacts stay traceable to the prompt that produced them.
    /// </summary>
    string GetPromptVersion(PromptKind kind);

    /// <summary>True when a user override (not the default) is in effect for this stage.</summary>
    bool IsOverridden(PromptKind kind);

    /// <summary>Loads saved overrides from the workspace file. Missing or corrupt file → no overrides (defaults).</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the full override set and persists it. A null or whitespace value resets that stage
    /// to its built-in default (nothing is stored for it).
    /// </summary>
    Task SaveOverridesAsync(IReadOnlyDictionary<PromptKind, string?> overrides, CancellationToken cancellationToken = default);
}