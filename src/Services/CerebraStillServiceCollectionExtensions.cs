using CerebraStill.Models;
using Microsoft.Extensions.DependencyInjection;
using CerebraStill.Services.Knowledge.Abstractions;
using CerebraStill.Services.Chunking.Abstractions;
using CerebraStill.Services.Parsing.Abstractions;
using CerebraStill.Services.Export.Abstractions;
using CerebraStill.Services.Llm.Abstractions;
using CerebraStill.Services.Output.Abstractions;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Figures.Abstractions;
using CerebraStill.Services.Distillation.Abstractions;
using CerebraStill.Services.Pipeline.Abstractions;
using CerebraStill.Services.Pipeline;
using CerebraStill.Services.Parsing;
using CerebraStill.Services.Distillation;
using CerebraStill.Services.Chunking;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Project;
using CerebraStill.Services.Llm;
using CerebraStill.Services.Output;
using CerebraStill.Services.Figures;
using CerebraStill.Services.Export;

namespace CerebraStill.Services;

/// <summary>Composition root for the persistence layer. Everything here is a singleton: the workspace path and its services live exactly once per app.</summary>
public static class CerebraStillServiceCollectionExtensions
{
    /// <param name="services">Target collection (usually owned by App).</param>
    public static IServiceCollection AddCerebraStill(this IServiceCollection services) => services
        .AddSingleton<IDatabaseService, DatabaseService>() // parameterless activation → the runtime-computed workspace path.
        .AddSingleton<IProjectService, ProjectService>()
        .AddSingleton<IBookService, BookService>()
        // One parser per format, dispatched by file extension (issue: Word and OpenDocument Import). PdfPig stays
        // confined to PdfPigParser; the OpenXML SDK stays confined to DocxParser; OdtParser is BCL-only.
        .AddSingleton<PdfPigParser>()
        .AddSingleton<DocxParser>()
        .AddSingleton<OdtParser>()
        .AddSingleton<IDocumentParser>(sp => new DocumentParserRouter(
            sp.GetRequiredService<PdfPigParser>(),
            sp.GetRequiredService<DocxParser>(),
            sp.GetRequiredService<OdtParser>()))
        .AddSingleton<IDocumentImportService, DocumentImportService>()
        // Semantic chunking stage (issue: Build the MVP Avalonia UI) — the service shipped with the Semantic
        // Chunking ticket but was deliberately left unregistered until pipeline orchestration existed.
        .AddSingleton<IChunkingService, ChunkingService>()
        // Local LLM infrastructure (issue: Implement Local LLM Infrastructure). LlmSettings carries DI-registered
        // defaults; the settings store persists/reloads the user-editable endpoint + API key around it.
        .AddSingleton(new LlmSettings())
        .AddSingleton<ILlmSettingsStore, LlmSettingsStore>()
        .AddHttpClient() // IHttpClientFactory for OpenAICompatibleLLMService; Microsoft.Extensions.Http was already referenced.
        .AddSingleton<ILLMService, OpenAICompatibleLLMService>()
        // Knowledge extraction stage (issue: Implement LLM Knowledge Extraction) — one typed ChunkKnowledge row per chunk.
        .AddSingleton<IKnowledgeExtractionService, KnowledgeExtractionService>()
        // Figure vision enrichment (issue: Figure Information Pipeline, phase 2) — optional, off by default;
        // describes caption-less figures with the local vision model before knowledge extraction.
        .AddSingleton<IFigureDescriptionService, FigureDescriptionService>()
        // Concept resolution & knowledge graph construction (issue: Implement Concept Resolution & Knowledge Graph
        // Construction) — fully deterministic stage, no LLM. The embedding stub is registered as the no-op
        // default; resolution works end-to-end without a real embedding implementation.
        .AddSingleton<IEmbeddingSimilarity, NoOpEmbeddingSimilarity>()
        .AddSingleton<IConceptResolutionService, ConceptResolutionService>()
        .AddSingleton<IGraphBuilder, GraphBuilder>()
        .AddSingleton<IKnowledgeGraphService, KnowledgeGraphService>()
        // Graph analysis & progressive distillation (issue: Graph Analysis & Progressive Distillation) —
        // fully deterministic scoring/selection stage, no LLM. DistillationSettings carries DI-registered
        // defaults; a future settings UI can re-register it without touching the services.
        .AddSingleton(new DistillationSettings())
        .AddSingleton<IGraphAnalysisService, GraphAnalysisService>()
        .AddSingleton<IDistillationService, DistillationService>()
        // Narrative planning & output generation (issue: Narrative Planning & Output Generation) — the second
        // LLM stage and the final stage. Both reuse ILLMService and persist append-only (GeneratedOutputs,
        // GraphDocuments with GraphType.Narrative); DistillationSettings supplies the spoken-word budget.
        .AddSingleton<INarrativePlanningService, NarrativePlanningService>()
        .AddSingleton<IOutputGenerationService, OutputGenerationService>()
        // Duration estimation display (issue: Output Duration Presets and Duration Estimation) — deterministic,
        // settings-driven word-count/reading/speaking estimates. Display only; never feeds the pipeline word budget.
        .AddSingleton<IDurationCalculationService, DurationCalculationService>()
        // Saved-output history (issue: Multiple Saved Output Versions) — read/delete access to the
        // GeneratedOutputs rows; generation itself stays append-only in IOutputGenerationService.
        .AddSingleton<IOutputHistoryService, OutputHistoryService>()
        // Markdown / plain-text file export (issue: Markdown and Plain Text Export) — pure formatting +
        // UTF-8 file writing; stateless, no DI dependencies.
        .AddSingleton<IExportService, ExportService>()
        // Per-run debug logs — one .txt per pipeline run in the workspace logs folder next to the database.
        .AddSingleton<IPipelineRunLogStore, PipelineRunLogStore>()
        // Editable LLM prompts — user system-prompt overrides persist next to the database and apply live.
        .AddSingleton<IPromptStore, PromptStore>()
        // Pipeline orchestration (issue: Build the MVP Avalonia UI) — sequences the nine display stages on top
        // of the existing stage services, persists PipelineRuns/StageExecutions, and reports via IProgress<T>.
        .AddSingleton<IPipelineOrchestrator, PipelineOrchestrator>();
}
