using CerebraStill.Data;
using CerebraStill.Data.Entities;
using CerebraStill.Models;
using Microsoft.EntityFrameworkCore;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Llm;

namespace CerebraStill.Services.Knowledge;

/// <inheritdoc/>
public sealed class KnowledgeExtractionService : IKnowledgeExtractionService
{
    /// <summary>The extraction schema/prompt revision written into every new ChunkKnowledge row. Bump together with <see cref="KnowledgeExtractionPrompt.PromptVersion"/>.</summary>
    public const int ExtractionVersion = 2;

    private readonly IDatabaseService _database;
    private readonly ILLMService _llm;
    private readonly IPromptStore _prompts;

    public KnowledgeExtractionService(IDatabaseService database, ILLMService llm, IPromptStore prompts)
    {
        _database = database;
        _llm = llm;
        _prompts = prompts;
    }

    /// <summary>
    /// Chunks are processed independently and each knowledge row is committed on its own — never one big
    /// transaction. That per-chunk commit is what makes a failed run resumable: chunks before the failure
    /// stay completed and the next run skips them.
    /// </summary>
    public async Task<KnowledgeExtractionSummary> ExtractBookAsync(Guid bookId, IProgress<ChunkProgress>? chunkProgress = null, CancellationToken cancellationToken = default, IPipelineRunLogger? log = null)
    {
        using var context = new CerebraStillDbContext(CerebraStillDbContext.BuildSqliteOptions(_database.DatabasePath));

        // The knowledge rows point at chunks by a real FK — the book (and therefore its chunks) must exist (BookService precedent).
        if (!await context.Books.AsNoTracking().AnyAsync(b => b.Id == bookId, cancellationToken))
            throw new KeyNotFoundException($"Book {bookId} does not exist in this workspace.");

        var chunks = await context.Chunks.AsNoTracking()
            .Where(c => c.BookId == bookId)
            .OrderBy(c => c.ChunkIndex)
            .ToListAsync(cancellationToken);
        // Figures detected at import time (issue: Figure Information Pipeline): a chunk whose page range
        // covers a figure's page extracts with that figure's caption in its prompt.
        var figures = await context.BookFigures.AsNoTracking()
            .Where(f => f.BookId == bookId)
            .OrderBy(f => f.PageNumber).ThenBy(f => f.FigureIndex)
            .ToListAsync(cancellationToken);

        // Resume rule: a chunk is skipped only when its knowledge row was produced by the CURRENT effective
        // prompt revision. Rows written before the PromptVersion column existed (null) count as the built-in
        // default revision; rows from any other revision (e.g. an earlier user edit) are re-extracted in
        // place, so editing a prompt reaches already-extracted chunks instead of being silently skipped.
        var chunkIds = chunks.Select(c => c.Id).ToList();
        var currentPromptVersion = _prompts.GetPromptVersion(PromptKind.KnowledgeExtraction);
        var rows = await context.ChunkKnowledge // tracked — stale rows are updated in place
            .Where(k => chunkIds.Contains(k.ChunkId))
            .ToListAsync(cancellationToken);

        var alreadyDone = rows
            .Where(r => r.PromptVersion == currentPromptVersion || (r.PromptVersion is null && currentPromptVersion == KnowledgeExtractionPrompt.PromptVersion))
            .Select(r => r.ChunkId)
            .ToHashSet();
        var staleByChunk = rows
            .Where(r => !alreadyDone.Contains(r.ChunkId))
            .ToDictionary(r => r.ChunkId);

        var skipped = 0;
        var extracted = 0;
        var total = chunks.Count;
        chunkProgress?.Report(new ChunkProgress(alreadyDone.Count, total)); // initial state — a resumed run starts non-zero

        foreach (var chunk in chunks)
        {
            if (alreadyDone.Contains(chunk.Id))
            {
                skipped++;
                continue;
            }

            var prompt = new Prompt(
                _prompts.GetSystemPrompt(PromptKind.KnowledgeExtraction),
                KnowledgeExtractionPrompt.BuildUserPrompt(chunk.Text, BuildFigureBlock(figures, chunk)),
                _prompts.GetPromptVersion(PromptKind.KnowledgeExtraction));

            // Rejection log lines name the exact chunk, so a problem can be reproduced from the log.
            var chunkContext = $"chunk {chunk.ChunkIndex + 1}/{total}, id {chunk.Id}";

            // LLM contract exceptions (HttpRequestException, OperationCanceledException) propagate unchanged —
            // the failed chunk simply gets no row. Compliance failures (unparseable JSON, missing/invalid fields)
            // are retried with the rejection reason appended to the prompt; truncation is not retried.
            var fragment = await StructuredLlmRetry.RunAsync(
                async (p, ct) =>
                {
                    var result = await _llm.GenerateStructuredAsync<KnowledgeFragment>(p, ct);
                    Validate(result);
                    return result;
                },
                prompt,
                cancellationToken,
                log,
                chunkContext);

            if (staleByChunk.TryGetValue(chunk.Id, out var staleRow))
            {
                // Re-extract in place: the row exists but was produced by a different prompt revision.
                staleRow.ExtractionVersion = ExtractionVersion;
                staleRow.PromptVersion = currentPromptVersion;
                staleRow.Knowledge = fragment;
                staleRow.Confidence = MeanConfidence(fragment);
                staleRow.CreatedUtc = DateTime.UtcNow;
            }
            else
            {
                context.ChunkKnowledge.Add(new ChunkKnowledgeEntity
                {
                    ChunkId = chunk.Id,
                    ExtractionVersion = ExtractionVersion,
                    PromptVersion = currentPromptVersion,
                    Knowledge = fragment,
                    Confidence = MeanConfidence(fragment),
                    CreatedUtc = DateTime.UtcNow,
                });
            }
            await context.SaveChangesAsync(cancellationToken); // per-chunk commit — the resumability contract.
            extracted++;
            chunkProgress?.Report(new ChunkProgress(alreadyDone.Count + extracted, total));
        }

        return new KnowledgeExtractionSummary(extracted, skipped);
    }

    /// <summary>
    /// The <figures> block for a chunk (issue: Figure Information Pipeline): every figure whose page falls
    /// inside the chunk's page range, in page order. Null when the chunk covers no figure's page — the
    /// prompt then stays exactly as it was before figures existed.
    /// </summary>
    internal static string? BuildFigureBlock(List<BookFigureEntity> figures, ChunkEntity chunk)
    {
        if (chunk.StartPage is not int start || chunk.EndPage is not int end) return null;

        var onPages = figures.Where(f => f.PageNumber >= start && f.PageNumber <= end).ToList();
        if (onPages.Count == 0) return null;

        var lines = onPages.Select(f =>
            $"Figure {f.FigureIndex + 1} (page {f.PageNumber}): " +
            (!string.IsNullOrWhiteSpace(f.CaptionText)
                ? $"\"{f.CaptionText}\""
                : !string.IsNullOrWhiteSpace(f.Description)
                    ? $"description: \"{f.Description}\""
                    : "no caption — an image is present, its content is unknown."));

        return "<figures>\n" + string.Join("\n", lines) + "\n</figures>";
    }
    /// <summary>
    /// Validates a fragment against the issue's contract: every present item has its required fields,
    /// every confidence is present and within [0, 1], and every relationship type is a defined enum member.
    /// Null/empty lists are valid — a chunk may legitimately contain nothing of a kind.
    /// </summary>
    internal static void Validate(KnowledgeFragment fragment)
    {
        if (fragment.Concepts != null)
            foreach (var (index, item) in fragment.Concepts.Index())
            {
                RequireText(item.Name, $"concepts[{index}].name");
                RequireConfidence(item.Confidence, $"concepts[{index}].confidence");
            }

        if (fragment.Claims != null)
            foreach (var (index, item) in fragment.Claims.Index())
            {
                RequireText(item.Text, $"claims[{index}].text");
                RequireConfidence(item.Confidence, $"claims[{index}].confidence");
            }

        if (fragment.Definitions != null)
            foreach (var (index, item) in fragment.Definitions.Index())
            {
                RequireText(item.Term, $"definitions[{index}].term");
                RequireText(item.Text, $"definitions[{index}].text");
                RequireConfidence(item.Confidence, $"definitions[{index}].confidence");
            }

        if (fragment.Examples != null)
            foreach (var (index, item) in fragment.Examples.Index())
            {
                RequireText(item.Text, $"examples[{index}].text");
                RequireConfidence(item.Confidence, $"examples[{index}].confidence");
            }

        if (fragment.Relationships != null)
            foreach (var (index, item) in fragment.Relationships.Index())
            {
                RequireText(item.Source, $"relationships[{index}].source");
                RequireText(item.Target, $"relationships[{index}].target");
                RequireText(item.Evidence, $"relationships[{index}].evidence");
                if (!Enum.IsDefined(item.Type))
                    throw new LlmInvalidResponseException($"relationships[{index}].type '{item.Type}' is not a defined relationship type.");
                RequireConfidence(item.Confidence, $"relationships[{index}].confidence");
            }

        if (fragment.Themes != null)
            foreach (var (index, item) in fragment.Themes.Index())
            {
                RequireText(item.Name, $"themes[{index}].name");
                RequireConfidence(item.Confidence, $"themes[{index}].confidence");
            }

        if (fragment.Entities != null)
            foreach (var (index, item) in fragment.Entities.Index())
            {
                RequireText(item.Name, $"entities[{index}].name");
                RequireConfidence(item.Confidence, $"entities[{index}].confidence");
            }

        if (fragment.Questions != null)
            foreach (var (index, item) in fragment.Questions.Index())
            {
                RequireText(item.Text, $"questions[{index}].text");
                RequireConfidence(item.Confidence, $"questions[{index}].confidence");
            }
    }

    private static void RequireText(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new LlmInvalidResponseException($"Extraction is missing required field '{field}'.");
    }

    private static void RequireConfidence(double? value, string field)
    {
        if (value is null || value < 0 || value > 1)
            throw new LlmInvalidResponseException($"Extraction field '{field}' must be a confidence between 0 and 1 (got '{value?.ToString() ?? "missing"}').");
    }

    /// <summary>Mean confidence across every extracted item; null when the fragment contains no items at all.</summary>
    private static double? MeanConfidence(KnowledgeFragment fragment)
    {
        var confidences = new List<double>();
        void Add<T>(IEnumerable<T>? items, Func<T, double?> pick)
        {
            if (items == null) return;
            foreach (var item in items)
                if (pick(item) is double value)
                    confidences.Add(value);
        }

        Add(fragment.Concepts, c => c.Confidence);
        Add(fragment.Claims, c => c.Confidence);
        Add(fragment.Definitions, d => d.Confidence);
        Add(fragment.Examples, e => e.Confidence);
        Add(fragment.Relationships, r => r.Confidence);
        Add(fragment.Themes, t => t.Confidence);
        Add(fragment.Entities, e => e.Confidence);
        Add(fragment.Questions, q => q.Confidence);

        return confidences.Count == 0 ? null : confidences.Average();
    }
}