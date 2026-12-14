---
type: project
status: current
tags:
- project
aliases: []
---

# Project

## Overview

## Goals

## Architecture

## Technologies

## Current Status
Foundation complete (issue "Establish CerebraStill Foundation & Persistence"):

* Domain models, EF Core/SQLite persistence layer, initial migration, and persistence services are implemented and covered by tests — see [[persistence]].
* The application opens and migrates its workspace database at startup.

PDF import complete (issue "PDF Import & Document Text Extraction"):

* Documents (PDF, Word .docx, OpenDocument .odt) can be imported, hashed, parsed page-by-page, normalized, and stored as `Book` + `BookPages` rows; re-importing an already-imported file is served from cache — see [[Features/Document Import]].
Semantic chunking complete (issue "Implement Semantic Chunking"):

* Normalized page text can be turned into deterministic semantic chunks with page traceability via `IChunkingService`; since the MVP UI issue it is registered in DI and invoked (with chunk persistence) by the pipeline orchestrator — see [[Features/Semantic Chunking]] and [[Features/MVP Avalonia UI]].
Local LLM infrastructure complete (issue "Implement Local LLM Infrastructure"):

* The application can talk to LM Studio or any OpenAI-compatible local server through the provider-agnostic `ILLMService`: chat completion, structured JSON output, SSE streaming, cancellation, timeout, and metadata-only diagnostics — see [[Components/Local LLM Service]].
* Knowledge extraction now runs on top of it: `IKnowledgeExtractionService` sends each chunk's extraction prompt through `ILLMService` structured output.

Knowledge extraction complete (issue "Implement LLM Knowledge Extraction"):

* Chunks can be turned into typed, versioned, resumable `ChunkKnowledge` rows — one validated `KnowledgeFragment` per chunk, committed individually so a failed run continues where it stopped — see [[Features/Knowledge Extraction]].
* Not yet implemented: OCR (pipeline orchestration and the UI arrived later — see the MVP Avalonia UI section below).

Concept resolution and knowledge graph construction complete (issue "Implement Concept Resolution & Knowledge Graph Construction"):

* Persisted `ChunkKnowledge` fragments can be turned into canonical concepts and validated Structural, Concept and Theme graphs by `IKnowledgeGraphService` — fully deterministic (stable SHA-256 ids, no LLM), persisted as `GraphDocument` rows with content hashes — see [[Features/Concept Resolution and Knowledge Graph]].

Graph analysis and progressive distillation complete (issue "Graph Analysis & Progressive Distillation"):

* Knowledge graphs can be analyzed into deterministic per-node importance scores and distilled to an arbitrary target spoken duration by `IDistillationService` — selection + pruning only (no LLM), protected concepts and their prerequisite closure are always retained, and the original graph is never mutated — see [[Features/Graph Analysis and Progressive Distillation]]. Since the MVP UI issue these stages are wired into pipeline orchestration.


Narrative planning and output generation complete (issue "Narrative Planning & Output Generation"):

* A distilled graph can be planned into a validated narrative plan by `INarrativePlanningService` (LLM-ordered steps that may only reference existing graph nodes, built into a validated narrative graph), and `IOutputGenerationService` turns that plan plus a target duration and format into a word-budgeted script persisted append-only in `GeneratedOutputs` alongside the narrative graph — see [[Features/Narrative Planning and Output Generation]]. Since the MVP UI issue these stages are wired into pipeline orchestration.

MVP Avalonia UI complete (issue "Build the MVP Avalonia UI"):

* The full pipeline is now wired: `IPipelineOrchestrator` sequences the nine display stages on top of the existing stage services, persists `PipelineRuns`/`StageExecutions` rows, reports through `IProgress<PipelineProgress>`, and maps failures to understandable messages — see [[Features/MVP Avalonia UI]].
* The app opens on the MVP control panel: create/open a project, import a document, see book information, set an arbitrary target duration, watch per-stage progress with elapsed time, see stage-scoped errors with Retry, and copy/save/regenerate the generated Markdown output — all through MVVM with no business logic in views.
* `IChunkingService` is now registered in DI (it was deliberately left unregistered until pipeline orchestration existed).
Output duration presets and duration estimation complete (issue "Output Duration Presets and Duration Estimation"):

* The target duration selector now offers four presets (Quick Overview 2 min, Key Takeaways 5 min, Short Read 10 min, In-depth Summary 20 min) plus Custom — presets are UI convenience only and simply set the existing `TargetMinutes` handed to the unchanged pipeline.
* Completed runs display duration statistics (word count, estimated reading/speaking duration, target, actual estimated duration and their difference), computed by the new deterministic `IDurationCalculationService` from whitespace-split word counts and configurable words-per-minute settings (`LlmSettings.ReadingWordsPerMinute`/`SpeakingWordsPerMinute`, editable in the LLM settings dialog) — see [[Features/MVP Avalonia UI]] and [[Components/Local LLM Service]].
Markdown and Plain Text Export complete (issue "Markdown and Plain Text Export"):

* Generated outputs can be exported to a user-chosen file as Markdown (YAML front matter metadata) or plain text (readable metadata header) via the new stateless `IExportService`; the typed file extension decides the format (`.txt` → plain text), writes are UTF-8 without BOM, and any file failure is reported through the existing error banner instead of crashing — see [[Features/Markdown and Plain Text Export]]. Copy-to-clipboard is unchanged.
Output measurement and generation robustness hardening (post-MVP fix):

* Duration statistics and the stored output metadata now measure the generated script only — the source-reference appendix and the "What Was Left Out" section are pipeline metadata and never count toward word count, reading/speaking duration, or the export metadata; legacy rows fall back to the full text. `IDurationCalculationService` gained an `Estimate(int, double)` overload for the measured script-only count — see [[Features/MVP Avalonia UI]] and [[Features/Markdown and Plain Text Export]].
* Output generation no longer aborts on a single length-non-compliant response: word-budget and empty-content rejections are corrected and retried up to three attempts in total (`StructuredLlmRetry`, the knowledge-extraction pattern), with every rejection recorded in the run log — see [[Features/Narrative Planning and Output Generation]].
Word and OpenDocument import complete (issue: Word and OpenDocument Import):

* Word (.docx) and OpenDocument (.odt) documents import alongside PDFs through `DocxParser` (OpenXML SDK, confined to that file) and `OdtParser` (home-made, BCL-only) behind `DocumentParserRouter`; the import surface is now format-neutral (`IDocumentImportService`/`DocumentImportService`, `DocumentImportResult`, `DocumentParseException`, `DocumentImportErrorKind` + `UnsupportedFormat`). Office documents become a single logical page (no intrinsic pagination) with null figure bounds; the `BookFigures` bounds columns were already nullable — no migration. See [[Features/Document Import]] and [[Workflows/Word and OpenDocument Import Implementation Plan]].
The system is described in [[architecture]]; the knowledge representation model is defined in [[knowledge-graph]].