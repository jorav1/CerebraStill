using System.Text.RegularExpressions;

namespace CerebraStill.Services.Parsing;

/// <summary>
/// The caption rule shared by every parser (issue: Figure Information Pipeline): a caption line starts with one of
/// these keywords. Mid-sentence references ("…see Figure 3…") never match — the pattern is anchored to the line
/// start; each parser's proximity check does the rest of the filtering. A wrong caption is worse than none, so
/// "no caption" is always a valid outcome.
/// </summary>
internal static class CaptionRules
{
    /// <summary>Captions are truncated to this length: a "caption" that runs for paragraphs is body text, not a caption.</summary>
    internal const int MaxCaptionLength = 300;

    internal static readonly Regex CaptionPattern = new(
        @"^(figure|fig\.|chart|diagram|table|exhibit|photo|illustration)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsCaptionLine(string text) => CaptionPattern.IsMatch(text);

    internal static string Clamp(string caption) =>
        caption.Length > MaxCaptionLength ? caption[..MaxCaptionLength] : caption;
}