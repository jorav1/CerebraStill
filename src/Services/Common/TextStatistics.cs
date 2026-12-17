namespace CerebraStill.Services.Common;

/// <summary>
/// The single word-counting convention of the app: whitespace-split, runs of whitespace count once
/// (duration-estimation docs — WordCount is never an LLM estimate). Duration statistics, chunk token
/// counts, output word counts and figure caption checks all share this so counts agree everywhere.
/// </summary>
public static class TextStatistics
{
    /// <summary>Whitespace-split word count; 0 for null/empty/whitespace-only text.</summary>
    public static int CountWords(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}