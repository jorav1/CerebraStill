using CerebraStill.Services.Pipeline.Abstractions;

namespace CerebraStill.Services.Figures.Abstractions;

/// <summary>
/// Optional vision enrichment for the knowledge-extraction stage (issue: Figure Information Pipeline,
/// phase 2): describes the book's caption-less figures with the local vision model and persists the
/// descriptions per figure, so a failure never aborts a run and a resumed run skips described figures.
/// </summary>
public interface IFigureDescriptionService
{
    /// <summary>
    /// Describes the eligible figures of one book. Never throws for a single figure's failure — such a
    /// figure is skipped and logged. Returns counts for the run log.
    /// </summary>
    Task<FigureDescriptionSummary> DescribeBookAsync(Guid bookId, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null);
}

/// <summary>Outcome of a figure-description pass.</summary>
/// <param name="Described">Figures newly described and committed this pass.</param>
/// <param name="Skipped">Figures skipped: captioned, too small, unsupported image, or failed after retries.</param>
public sealed record FigureDescriptionSummary(int Described, int Skipped);