using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Knowledge.Abstractions;

/// <summary>Outcome of one extraction run: how many chunks were extracted and how many were already done (resume rule).</summary>
/// <param name="Extracted">Chunks extracted during this run.</param>
/// <param name="Skipped">Chunks that already had a knowledge row and were not re-extracted.</param>
public sealed record KnowledgeExtractionSummary(int Extracted, int Skipped);

/// <summary>Per-chunk counter of an extraction run: how many chunks are done out of the book's total.</summary>
/// <param name="Done">Chunks that have a knowledge row — including ones a resumed run skips.</param>
/// <param name="Total">All chunks of the book.</param>
public sealed record ChunkProgress(int Done, int Total);

/// <summary>
/// The knowledge extraction stage (issue: Implement LLM Knowledge Extraction): turns persisted chunks of a book
/// into one typed, versioned <see cref="Models.ChunkKnowledgeEntity"/> row per chunk via the local LLM.
/// </summary>
public interface IKnowledgeExtractionService
{
    /// <summary>
    /// <summary>
    /// Extracts knowledge from every chunk of a book that does not have a knowledge row yet, committing each
    /// chunk individually so a failure leaves all previously extracted chunks intact and the run can resume.
    /// Chunks are processed independently; duplicate concepts across chunks are expected and never merged here.
    /// </summary>
    /// <param name="chunkProgress">Optional per-chunk counter reports — one before the loop and one after every
    /// extracted chunk; a resumed run's first report already carries its done count.</param>
    /// <exception cref="KeyNotFoundException">The book does not exist in this workspace.</exception>
    /// <exception cref="System.Net.Http.HttpRequestException">The LLM server returned a non-success HTTP status.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested or the LLM timeout elapsed.</exception>
    /// <exception cref="LlmInvalidResponseException">The model output was not valid structured knowledge for a chunk.</exception>
    Task<KnowledgeExtractionSummary> ExtractBookAsync(Guid bookId, IProgress<ChunkProgress>? chunkProgress = null, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null);
}