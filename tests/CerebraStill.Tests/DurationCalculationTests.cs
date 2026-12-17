using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Output;

namespace CerebraStill.Tests;

/// <summary>
/// Duration calculation tests (issue: Output Duration Presets and Duration Estimation).
/// The service is pure calculation over a live LlmSettings instance — no database, no LLM, no temp files.
/// </summary>
public sealed class DurationCalculationTests
{
    private static DurationCalculationService CreateService(LlmSettings? settings = null) =>
        new(settings ?? new LlmSettings());

    /// <summary>n words of filler text.</summary>
    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    // ---------- word counts ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n\r ")]
    public void CountWords_EmptyOrNullText_IsZero(string? text)
    {
        Assert.Equal(0, CreateService().CountWords(text));
    }

    [Fact]
    public void CountWords_SingleWord_IsOne()
    {
        Assert.Equal(1, CreateService().CountWords("word"));
    }

    [Fact]
    public void CountWords_ExtraWhitespace_IsCountedOncePerWord()
    {
        // Same whitespace-split technique as OutputGenerationService.CountWords: runs of whitespace count once.
        Assert.Equal(3, CreateService().CountWords("  one   two\t\n three  "));
    }

    [Fact]
    public void CountWords_MultiParagraph_Text_CountsAllWords()
    {
        var text = "first paragraph has four words\n\nsecond paragraph has four words too";
        Assert.Equal(11, CreateService().CountWords(text));
    }

    // ---------- reading and speaking durations ----------

    [Theory]
    [InlineData(0, 0.0, 0.0)]
    [InlineData(100, 0.5, 100.0 / 130.0)]
    [InlineData(200, 1.0, 200.0 / 130.0)]
    [InlineData(400, 2.0, 400.0 / 130.0)]
    [InlineData(1234, 1234.0 / 200.0, 1234.0 / 130.0)]
    public void Estimate_DefaultWordsPerMinute_ComputesReadingAndSpeakingDurations(int wordCount, double expectedReading, double expectedSpeaking)
    {
        var estimate = CreateService().Estimate(Words(wordCount), targetMinutes: 5);

        Assert.Equal(wordCount, estimate.WordCount);
        Assert.Equal(expectedReading, estimate.EstimatedReadingMinutes, precision: 10);
        Assert.Equal(expectedSpeaking, estimate.EstimatedSpeakingMinutes, precision: 10);
    }

    [Fact]
    public void Estimate_CustomWordsPerMinute_UsesConfiguredValues()
    {
        var settings = new LlmSettings { ReadingWordsPerMinute = 100, SpeakingWordsPerMinute = 50 };
        var estimate = CreateService(settings).Estimate(Words(100), targetMinutes: 1);

        Assert.Equal(1.0, estimate.EstimatedReadingMinutes, precision: 10);
        Assert.Equal(2.0, estimate.EstimatedSpeakingMinutes, precision: 10);
    }

    [Fact]
    public void Estimate_LiveSettingsChange_UpdatesSubsequentEstimates()
    {
        // The service reads the singleton at call time — changing the settings updates the next estimate.
        var settings = new LlmSettings();
        var service = CreateService(settings);

        var before = service.Estimate(Words(200), targetMinutes: 1);
        settings.ReadingWordsPerMinute = 400;
        var after = service.Estimate(Words(200), targetMinutes: 1);

        Assert.Equal(1.0, before.EstimatedReadingMinutes, precision: 10);
        Assert.Equal(0.5, after.EstimatedReadingMinutes, precision: 10);
    }

    [Fact]
    public void Estimate_TargetAndDifference_AreReportedAsPassedAndComputed()
    {
        var estimate = CreateService().Estimate(Words(260), targetMinutes: 2);

        Assert.Equal(2, estimate.TargetMinutes);
        // Speaking estimate: 260 / 130 = 2.0 min; difference = actual − target.
        Assert.Equal(2.0, estimate.ActualEstimatedMinutes, precision: 10);
        Assert.Equal(0.0, estimate.DifferenceMinutes, precision: 10);

        var over = CreateService().Estimate(Words(390), targetMinutes: 2);
        Assert.Equal(3.0, over.ActualEstimatedMinutes, precision: 10);
        Assert.Equal(1.0, over.DifferenceMinutes, precision: 10);
    }

    [Fact]
    public void Estimate_MeasuredWordCount_MatchesTheTextOverload()
    {
        // The word-count overload measures exactly what the text overload measures — callers that
        // persist a script-only count (output generation excludes the metadata sections) get the
        // same durations without carrying the metadata text.
        var service = CreateService();
        var fromText = service.Estimate(Words(260), targetMinutes: 2);
        var fromCount = service.Estimate(260, targetMinutes: 2);

        Assert.Equal(fromText.WordCount, fromCount.WordCount);
        Assert.Equal(fromText.EstimatedReadingMinutes, fromCount.EstimatedReadingMinutes, precision: 10);
        Assert.Equal(fromText.EstimatedSpeakingMinutes, fromCount.EstimatedSpeakingMinutes, precision: 10);
        Assert.Equal(fromText.ActualEstimatedMinutes, fromCount.ActualEstimatedMinutes, precision: 10);
        Assert.Equal(fromText.DifferenceMinutes, fromCount.DifferenceMinutes, precision: 10);
    }

    [Fact]
    public void Estimate_ZeroWordCount_YieldsZeroDurations()
    {
        var estimate = CreateService().Estimate(0, targetMinutes: 10);

        Assert.Equal(0, estimate.WordCount);
        Assert.Equal(0, estimate.EstimatedReadingMinutes);
        Assert.Equal(0, estimate.EstimatedSpeakingMinutes);
        Assert.Equal(-10.0, estimate.DifferenceMinutes, precision: 10);
    }

    // ---------- zero and very short outputs ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("     ")]
    public void Estimate_EmptyContent_YieldsZeroDurationsWithoutNaN(string? content)
    {
        var estimate = CreateService().Estimate(content, targetMinutes: 10);

        Assert.Equal(0, estimate.WordCount);
        Assert.Equal(0, estimate.EstimatedReadingMinutes);
        Assert.Equal(0, estimate.EstimatedSpeakingMinutes);
        Assert.Equal(0, estimate.ActualEstimatedMinutes);
        Assert.Equal(-10, estimate.DifferenceMinutes);
        Assert.False(double.IsNaN(estimate.EstimatedReadingMinutes));
        Assert.False(double.IsNaN(estimate.EstimatedSpeakingMinutes));
    }

    [Fact]
    public void Estimate_VeryShortContent_ProducesSmallPositiveDurationsWithoutNaN()
    {
        var estimate = CreateService().Estimate("word", targetMinutes: 2);

        Assert.Equal(1, estimate.WordCount);
        Assert.Equal(1.0 / 200.0, estimate.EstimatedReadingMinutes, precision: 10);
        Assert.Equal(1.0 / 130.0, estimate.EstimatedSpeakingMinutes, precision: 10);
        Assert.False(double.IsNaN(estimate.DifferenceMinutes));
        Assert.False(double.IsInfinity(estimate.ActualEstimatedMinutes));
    }

    // ---------- custom duration validation ----------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-0.5)]
    public void Estimate_NonPositiveTargetDuration_Throws(double targetMinutes)
    {
        var service = CreateService();
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => service.Estimate(Words(10), targetMinutes));
        Assert.Equal("targetMinutes", ex.ParamName);
    }

    [Fact]
    public void Estimate_ArbitraryPositiveCustomDuration_IsAcceptedUnclamped()
    {
        // Custom durations are not restricted to the presets — 3.7 min passes through unchanged.
        var estimate = CreateService().Estimate(Words(10), targetMinutes: 3.7);
        Assert.Equal(3.7, estimate.TargetMinutes);
    }
}