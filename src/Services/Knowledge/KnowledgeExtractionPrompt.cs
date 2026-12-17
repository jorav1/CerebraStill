using CerebraStill.Models;

namespace CerebraStill.Services.Knowledge;

/// <summary>
/// The knowledge extraction prompt template (issue: Implement LLM Knowledge Extraction).
/// Versioned so an extraction row can be traced back to the prompt that produced it; bump
/// <see cref="PromptVersion"/> whenever the rules or schema below change.
/// </summary>
public static class KnowledgeExtractionPrompt
{
    /// <summary>Identifier of this prompt template revision; written into every <see cref="Prompt"/> it builds.</summary>
    public const string PromptVersion = "knowledge-extraction-1.1";

    /// <summary>System-role instruction: the extraction rules, the fragment JSON schema, and the allowed relationship types.</summary>
    public const string SystemPrompt = """
        You are a knowledge extraction engine. You extract structured knowledge from a single text chunk. You never summarize.

        Rules:
        - Do not summarize the chunk. Extract discrete knowledge items.
        - Do not invent facts. Do not add external knowledge.
        - Extract only information directly supported by the chunk text.
        - Preserve uncertainty: when the chunk is hedged or open-ended, reflect that in a lower confidence value or in a question.
        - Return structured JSON only, matching the schema below. No prose, no markdown, no commentary.
        - Include a confidence value between 0 and 1 for every extracted item.
        - Ground every item in the chunk text. Source references (chunk, page) are preserved by the pipeline — never add source metadata the chunk does not state.
        - A <figures> block, when present, lists images from the source PDF that fall in this chunk's pages. Their pixels are NOT included. A caption is the author's own description of the image: extract from it like any other statement, with lower confidence when the caption is the only evidence. A figure marked "no caption" is an image whose content is unknown — never invent what it shows.

        Schema (every list is optional; a chunk may yield none of a kind):
        {
          "concepts": [ { "name": string, "description": string or null, "confidence": number } ],
          "claims": [ { "text": string, "confidence": number } ],
          "definitions": [ { "term": string, "text": string, "confidence": number } ],
          "examples": [ { "text": string, "confidence": number } ],
          "relationships": [ { "source": string, "target": string, "type": string, "confidence": number, "evidence": string } ],
          "themes": [ { "name": string, "description": string or null, "confidence": number } ],
          "entities": [ { "name": string, "kind": string or null, "confidence": number } ],
          "questions": [ { "text": string, "confidence": number } ]
        }

        Allowed relationship types: Contains, DependsOn, Supports, Contradicts, Illustrates, Defines, Generalizes, Specializes, Causes, RelatedTo, References, Precedes, Explains.

        Duplicate concepts across chunks are expected — do not merge or deduplicate them.
        """;

    /// <summary>
    /// Builds the user-role message carrying the chunk to extract from; the optional figure block
    /// (issue: Figure Information Pipeline) lists the images of the chunk's pages and their captions.
    /// </summary>
    public static string BuildUserPrompt(string chunkText, string? figureBlock = null) =>
        "Extract knowledge from the following chunk.\n\n<chunk>\n" + chunkText + "\n</chunk>" +
        (string.IsNullOrEmpty(figureBlock) ? "" : "\n\n" + figureBlock);
}