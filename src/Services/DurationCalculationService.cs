using CerebraStill.Models;

namespace CerebraStill.Services;

/// <inheritdoc/>
public sealed class DurationCalculationService : IDurationCalculationService
{
    private readonly LlmSettings _settings;

    /// <param name="settings">Live DI-registered settings — supplies the words-per-minute estimation values.</param>
    public DurationCalculationService(LlmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <inheritdoc/>
    public int CountWords(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <inheritdoc/>
    public DurationEstimate Estimate(string? content, double targetMinutes) =>
        Estimate(CountWords(content), targetMinutes);

    /// <inheritdoc/>
    public DurationEstimate Estimate(int wordCount, double targetMinutes)
    {
        if (targetMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetMinutes), "Target duration must be positive.");

        // Zero or negative counts must yield plain zeros — no division, no NaN. The WPM values are
        // guaranteed positive by their defaults and the settings store's load guard.
        var readingMinutes = wordCount <= 0 ? 0 : wordCount / _settings.ReadingWordsPerMinute;
        var speakingMinutes = wordCount <= 0 ? 0 : wordCount / _settings.SpeakingWordsPerMinute;

        return new DurationEstimate(
            WordCount: wordCount,
            EstimatedReadingMinutes: readingMinutes,
            EstimatedSpeakingMinutes: speakingMinutes,
            TargetMinutes: targetMinutes,
            ActualEstimatedMinutes: speakingMinutes,
            DifferenceMinutes: speakingMinutes - targetMinutes);
    }
}