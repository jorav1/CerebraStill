namespace CerebraStill.Models;

/// <summary>
/// User-facing output format (persistence.md, GeneratedOutputs examples).
/// Future binary formats should store file paths in the row instead of gaining members here.
/// </summary>
public enum OutputType
{
    Markdown = 0,
    PlainText = 1,
    Html = 2,
    StudyGuide = 3,
}
