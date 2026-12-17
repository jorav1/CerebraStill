namespace CerebraStill.Services.Output.Abstractions;

/// <summary>
/// Duration statistics for a generated output (issue: Output Duration Presets and Duration Estimation).
/// Every value is derived deterministically from the whitespace-split word count and the configured
/// words-per-minute values — never from an LLM estimate.
/// </summary>
/// <param name="WordCount">Whitespace-split word count of the content; 0 for null/empty/whitespace-only text.</param>
/// <param name="EstimatedReadingMinutes">WordCount ÷ reading words-per-minute; 0 when there are no words.</param>
/// <param name="EstimatedSpeakingMinutes">WordCount ÷ speaking words-per-minute; 0 when there are no words.</param>
/// <param name="TargetMinutes">The positive target duration (minutes) that was passed to the pipeline.</param>
/// <param name="ActualEstimatedMinutes">The speaking-based estimate — the target is a spoken duration, so this is the comparable "actual" value.</param>
/// <param name="DifferenceMinutes">ActualEstimatedMinutes − TargetMinutes; positive means the output runs longer than the target.</param>
public sealed record DurationEstimate(
    int WordCount,
    double EstimatedReadingMinutes,
    double EstimatedSpeakingMinutes,
    double TargetMinutes,
    double ActualEstimatedMinutes,
    double DifferenceMinutes);

/// <summary>
/// Deterministic duration-calculation service (issue: Output Duration Presets and Duration Estimation).
/// Pure calculation over the live <see cref="LlmSettings"/> singleton: changing the configured
/// words-per-minute values changes subsequent estimates without any restart.
/// </summary>
public interface IDurationCalculationService
{
    /// <summary>
    /// Whitespace-split word count — the same technique as <c>OutputGenerationService.CountWords</c>.
    /// Null, empty and whitespace-only text yields 0.
    /// </summary>
    /// <param name="text">Text to count; may be null.</param>
    int CountWords(string? text);

    /// <summary>
    /// Estimates the duration statistics for generated content. Empty or very short content yields
    /// zero durations — never NaN and never an exception.
    /// </summary>
    /// <param name="content">The final generated text; null/empty/whitespace-only is valid.</param>
    /// <param name="targetMinutes">The positive target duration (in minutes) handed to the pipeline. Values are not clamped or coerced.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="targetMinutes"/> is not positive.</exception>
    DurationEstimate Estimate(string? content, double targetMinutes);

    /// <summary>
    /// Estimates the duration statistics from an already measured whitespace-split word count — the
    /// script-only count persisted with a generated output. Prefer this over <c>Estimate(string?, …)</c>
    /// when the text also carries deterministic pipeline metadata (the source-reference appendix and the
    /// "What Was Left Out" section): durations must describe the prose, never the metadata. A zero or
    /// negative word count yields zero durations — never NaN and never an exception.
    /// </summary>
    /// <param name="wordCount">Measured word count of the generated script; 0 or negative is valid.</param>
    /// <param name="targetMinutes">The positive target duration (in minutes) handed to the pipeline. Values are not clamped or coerced.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="targetMinutes"/> is not positive.</exception>
    DurationEstimate Estimate(int wordCount, double targetMinutes);
}