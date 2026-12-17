namespace CerebraStill.Services.Figures;

/// <summary>
/// The figure-description prompt used by the optional vision enrichment (issue: Figure Information
/// Pipeline, phase 2). One call per figure; the image rides along as a data: URL content part.
/// </summary>
public static class FigureDescriptionPrompt
{
    /// <summary>Bumped when the prompt text or its schema changes.</summary>
    public const string PromptVersion = "figure-description-1.0";

    public const string SystemPrompt = """
        You are a figure description engine for a desktop knowledge-pipeline application.

        You receive one image extracted from a book and describe what it shows.

        Rules:
        - Describe only what is visible in the image: its subject, the data or relationships it depicts, and any text legible inside it.
        - Do not invent. Do not add knowledge from outside the image. Do not speculate about the book beyond the image.
        - If the image is too damaged or abstract to describe, say so plainly in the description and return a low confidence.
        - Return structured JSON only, matching the schema below. No prose, no markdown, no commentary.

        Schema:
        {
          "description": string,
          "visibleText": string or null,
          "confidence": number
        }
        """;

    /// <summary>The user message: where the figure came from. The image itself is attached separately.</summary>
    public static string BuildUserPrompt(int pageNumber) =>
        $"This image is a figure from page {pageNumber} of a book. Describe what it shows.";
}