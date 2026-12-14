namespace CerebraStill.Models;

/// <summary>
/// Configuration for the local LLM connection (issue: Implement Local LLM Infrastructure).
/// These are DI-registered defaults. Every value is user-editable at runtime: the settings dialog
/// mutates this singleton and ILlmSettingsStore persists it to the workspace settings file
/// (llm-settings.json), reloaded on the next start.
/// </summary>
public sealed class LlmSettings
{
    /// <summary>Base URL of an OpenAI-compatible server, e.g. LM Studio's default. No trailing slash required.</summary>
    public string Endpoint { get; set; } = "http://localhost:1234/v1";

    /// <summary>Bearer token sent as an Authorization header. Local servers usually ignore it; null/empty means no header.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Model identifier the server should use (e.g. an LM Studio loaded model name).</summary>
    public string Model { get; set; } = "local-model";

    /// <summary>Sampling temperature. Default matches ProjectSettingsEntity.Temperature (0.2) for deterministic extraction later.</summary>
    public double Temperature { get; set; } = 0.2;

    /// <summary>Maximum completion tokens requested per call.</summary>
    public int MaxTokens { get; set; } = 2048;

    /// <summary>Per-request timeout applied to every call; surfaced as OperationCanceledException.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Words per minute used to estimate the reading duration of generated output (issue: Output Duration Presets and
    /// Duration Estimation). Display estimation only — never feeds the pipeline's spoken-word budget
    /// (DistillationSettings.WordsPerMinute). Must stay positive; the settings store keeps this default for invalid values.
    /// </summary>
    public double ReadingWordsPerMinute { get; set; } = 200;

    /// <summary>
    /// Words per minute used to estimate the speaking duration of generated output (issue: Output Duration Presets and
    /// Duration Estimation). Display estimation only — see <see cref="ReadingWordsPerMinute"/>.
    /// </summary>
    public double SpeakingWordsPerMinute { get; set; } = 130;

    /// <summary>
    /// Enables the optional figure-vision enrichment (issue: Figure Information Pipeline, phase 2):
    /// caption-less figures are described by the local model before knowledge extraction. Off by
    /// default — every text-only run keeps its exact wire format and prompt behaviour.
    /// </summary>
    public bool EnableFigureVision { get; set; }
}