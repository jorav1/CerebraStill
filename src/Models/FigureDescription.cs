namespace CerebraStill.Models;

/// <summary>
/// A vision-model description of a figure that has no usable caption (issue: Figure Information Pipeline,
/// phase 2). Persisted per figure in BookFigures; feeds the knowledge-extraction <figures> block.
/// </summary>
/// <param name="Description">What the figure shows, in prose.</param>
/// <param name="VisibleText">Text legible inside the figure, when any; otherwise null.</param>
/// <param name="Confidence">The model's self-assessed confidence, 0..1.</param>
public sealed record FigureDescription(string Description, string? VisibleText, double Confidence);

/// <summary>
/// Displayable bytes of a single PDF figure (issue: Figure Information Pipeline, phase 2), produced by
/// <see cref="Services.IDocumentParser.ExtractFigureImage"/>. The bytes are transient — never stored.
/// </summary>
/// <param name="MimeType">IANA media type used in the data: URL, e.g. image/png.</param>
/// <param name="Data">The encoded image bytes.</param>
public sealed record FigureImage(string MimeType, byte[] Data);