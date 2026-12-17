using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Common;
using CerebraStill.Services.Figures.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Llm;

namespace CerebraStill.Services.Figures;

/// <summary>
/// Implements <see cref="IFigureDescriptionService"/> (issue: Figure Information Pipeline, phase 2).
/// One LLM call per eligible figure, committed individually so described figures survive any later
/// failure and a resumed run skips them. Image bytes come from <see cref="IDocumentParser.ExtractFigureImage"/>
/// — the parser stays the only PdfPig boundary.
/// </summary>
public sealed class FigureDescriptionService : IFigureDescriptionService
{
    /// <summary>A caption shorter than this carries no information for extraction; the figure is still described.</summary>
    internal const int MinCaptionWords = 4;

    /// <summary>Figures smaller than this (in samples) are decoration — icons, rules, bullets — not content.</summary>
    internal const int MinImageSamples = 64;

    /// <summary>Cap per book per pass: a vision pass is slow; pathological books must not stall a run.</summary>
    internal const int MaxFiguresPerPass = 50;

    private readonly IDatabaseService _database;
    private readonly ILLMService _llm;
    private readonly IDocumentParser _parser;
    private readonly IPromptStore _prompts;
    private readonly LlmSettings _settings;

    public FigureDescriptionService(IDatabaseService database, ILLMService llm, IDocumentParser parser, IPromptStore prompts, LlmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(settings);
        _database = database;
        _llm = llm;
        _parser = parser;
        _prompts = prompts;
        _settings = settings;
    }

    /// <inheritdoc/>
    public async Task<FigureDescriptionSummary> DescribeBookAsync(Guid bookId, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null)
    {
        if (!_settings.EnableFigureVision)
            return new FigureDescriptionSummary(0, 0); // the toggle lives on the settings singleton; checked first so a disabled run pays nothing.

        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));
        var book = await context.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookId, cancellationToken);
        if (book is null)
            throw new KeyNotFoundException($"Book {bookId} was not found.");

        if (!File.Exists(book.SourceFile))
        {
            // The pixels live only in the source PDF; without it there is nothing to describe.
            log?.Log($"Figure descriptions skipped: source file no longer exists at {book.SourceFile}.");
            return new FigureDescriptionSummary(0, 0);
        }

        var pending = await context.BookFigures
            .Where(f => f.BookId == bookId && f.Description == null)
            .OrderBy(f => f.PageNumber)
            .ThenBy(f => f.FigureIndex)
            .Take(MaxFiguresPerPass)
            .ToListAsync(cancellationToken);

        var described = 0;
        var skipped = 0;
        var promptVersion = _prompts.GetPromptVersion(PromptKind.FigureDescription);

        foreach (var figure in pending)
        {
            if (!IsEligible(figure))
            {
                skipped++;
                continue;
            }

            FigureImage? image = null;
            try
            {
                image = _parser.ExtractFigureImage(book.SourceFile, figure.PageNumber, figure.FigureIndex, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A damaged or unreadable image skips this figure only.
                log?.Log($"Figure description skipped (page {figure.PageNumber}, figure {figure.FigureIndex}): {ex.Message}");
                skipped++;
                continue;
            }

            if (image is null)
            {
                // No decodable image (image mask, exotic filter): skipped without noise.
                skipped++;
                continue;
            }

            var prompt = new Prompt(
                _prompts.GetSystemPrompt(PromptKind.FigureDescription),
                FigureDescriptionPrompt.BuildUserPrompt(figure.PageNumber),
                promptVersion)
            {
                Images = [new PromptImage(image.MimeType, image.Data)],
            };

            FigureDescription? description = null;
            try
            {
                description = await StructuredLlmRetry.RunAsync(
                    async (retryPrompt, token) =>
                    {
                        var result = await _llm.GenerateStructuredAsync<FigureDescription>(retryPrompt, token);
                        Validate(result);
                        return result;
                    },
                    prompt,
                    cancellationToken,
                    log,
                    $"figure description for page {figure.PageNumber}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One figure's failure never aborts the run; the description stays null and the pass continues.
                log?.Log($"Figure description failed (page {figure.PageNumber}, figure {figure.FigureIndex}): {ex.Message}");
                skipped++;
                continue;
            }

            figure.Description = description.Description.Trim();
            figure.DescriptionModel = _settings.Model;
            figure.DescriptionPromptVersion = promptVersion;
            figure.DescribedUtc = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken); // per-figure commit: a resumed run skips it next time.
            described++;
        }

        return new FigureDescriptionSummary(described, skipped);
    }

    /// <summary>A figure is described only when its caption carries no information and its pixels are big enough to matter.</summary>
    private static bool IsEligible(BookFigureEntity figure) =>
        (string.IsNullOrWhiteSpace(figure.CaptionText) || TextStatistics.CountWords(figure.CaptionText) < MinCaptionWords) &&
        figure.WidthInSamples >= MinImageSamples &&
        figure.HeightInSamples >= MinImageSamples;

    private static void Validate(FigureDescription? description)
    {
        if (description is null || string.IsNullOrWhiteSpace(description.Description))
            throw new LlmInvalidResponseException("Figure description is missing a non-empty description.");
        if (description.Confidence is < 0 or > 1)
            throw new LlmInvalidResponseException($"Figure description confidence {description.Confidence} is outside 0..1.");
    }
}