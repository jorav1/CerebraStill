using CerebraStill.Data.Entities;

namespace CerebraStill.Services.Chunking.Abstractions;

/// <summary>
/// Semantic chunking (issue: Semantic Chunking): deterministic, non-LLM transformation of normalized document
/// pages into semantic chunks with source-page traceability. No LLM, no summarization, no concept extraction.
/// </summary>
public interface IChunkingService
{
    /// <summary>
    /// Chunks normalized page text (as produced by <see cref="TextNormalizer"/>) into deterministic chunks.
    /// Identical input plus identical settings always produce identical chunks (all content fields; only the
    /// random <see cref="ChunkEntity.Id"/> differs).
    /// </summary>
    /// <param name="bookId">FK assigned to every produced chunk.</param>
    /// <param name="normalizedPageTexts">
    /// One entry per page in source order; page numbers are 1-based and gapless, i.e. index + 1.
    /// Empty/whitespace-only pages are skipped but keep their numbering so traceability survives.
    /// </param>
    /// <param name="chunkSize">Target maximum tokens per chunk (word-count approximation). Supplied by the caller from ProjectSettingsEntity.ChunkSize — never hard-coded here. Must be at least 1.</param>
    /// <param name="chunkOverlap">Tokens of trailing context carried into the next chunk, capped so a chunk can never exceed <paramref name="chunkSize"/>. Supplied by the caller from ProjectSettingsEntity.ChunkOverlap. Must not be negative.</param>
    /// <returns>Chunks in document order with gapless zero-based <see cref="ChunkEntity.ChunkIndex"/>.</returns>
    IReadOnlyList<ChunkEntity> Chunk(Guid bookId, IReadOnlyList<string> normalizedPageTexts, int chunkSize, int chunkOverlap);
}