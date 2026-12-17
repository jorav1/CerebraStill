namespace CerebraStill.Services.Llm.Abstractions;

/// <summary>
/// Persistence for the user-editable LLM server connection (endpoint, model, sampling and
/// timeout settings), stored as JSON next to the workspace database. Load merges saved values
/// into the live settings instance; Save writes the whole instance.
/// </summary>
public interface ILlmSettingsStore
{
    /// <summary>Applies saved values onto <paramref name="target"/>. A missing or unreadable file leaves the target untouched.</summary>
    Task LoadAsync(Models.LlmSettings target, CancellationToken cancellationToken = default);

    Task SaveAsync(Models.LlmSettings settings, CancellationToken cancellationToken = default);
}