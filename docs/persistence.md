---
type: architecture
status: current
tags:
- persistence
- architecture
aliases: []
---

# CEREBRASTILL PERSISTENCE

Version: 0.1.0

---

# Purpose

This document defines the persistence architecture of CerebraStill.

It acts as the contract between:

* Domain Models
* Services
* EF Core
* SQLite
* Future AI agents

Every developer and AI agent modifying the persistence layer **must** follow this specification.

---

# Implementation Status

The specification in this document is implemented and verified (foundation ticket "Establish CerebraStill Foundation & Persistence"). Durable facts about the current implementation:

* `CerebraStillDbContext` is the single EF Core model — one context, twelve entity sets. Entity configurations live alongside their entities in `src/Data/Entities/`.
* The initial migration (`InitialCreate`) creates all tables, foreign keys, indexes, and the unique `ChunkKnowledge.ChunkId` constraint. Schema changes go exclusively through EF Core migrations, per the Migrations rules below.
* Persistence services (`IDatabaseService`, `IProjectService`, `IBookService`) are registered as singletons through the `AddCerebraStill()` DI extension. No `DbContext` escapes the Services layer; `ProjectService.CreateProjectAsync` writes the project and its exactly-one settings row in one transaction.
* The database file lives in a runtime-computed workspace directory under the per-user application-data root (`.../CerebraStill/cerebrastill.db`, computed by `CerebraStillWorkspace`). The location is never hard-coded; tests and tools override it via the `DatabaseService` constructor parameter.
* Every pipeline run writes a debug log: one `.txt` file per run in `<workspace>/logs/` (created next to the database on first use), one timestamped line per entry — stage starts/resumes/completions, per-chunk extraction counters, corrective-retry rejections and truncations (with their stage context — chunk position/id for extraction, the measured word count for output generation — and the full exception chain), and failures with the stack trace flattened onto a single line. Book/chunk text, prompts, and LLM output content are never logged.
* User prompt overrides persist as `prompts.json` in the same workspace directory (next to the database): one JSON map of stage → system-prompt text, written by the prompt editor dialog ([[Features/Prompt Editing]]). A missing or corrupt file falls back to the built-in defaults.
* Foreign keys are enforced on every connection (`PRAGMA foreign_keys=ON`), configured in `CerebraStillDbContext.BuildSqliteOptions` — the single place that knows how a CerebraStill database is opened. SQLite leaves FKs off by default, so this must never be dropped.
* The "JSONB" columns are physically TEXT columns converted to and from typed documents by `JsonDocumentConverter<T>`. Serialization detail never leaves the persistence layer; the rest of the app deals only with typed objects.
* At startup the application applies pending migrations fire-and-forget before the first window appears. A migration failure is logged to trace output and does not block startup — a user-visible failure message is a known gap reserved for a follow-up ticket.
* Persistence behavior is covered by tests in `tests/CerebraStill.Tests` (database creation, migration execution, project/settings and book persistence across restart, missing-project rejection, raw FK enforcement). Each test runs against its own temporary database directory.
* The PDF import ticket added the `BookPages` table (one row per source page: 1-based `PageNumber`, normalized `Text`, `CharacterCount`; empty pages included so numbering stays gapless) via the `AddBookPages` migration, plus `IDocumentParser` (PdfPig implementation isolated in `PdfPigParser`), `TextNormalizer` (deterministic string surgery only) and `IDocumentImportService`/`DocumentImportService` (validate → SHA-256 → hash-keyed cache check → parse → normalize → one transaction for book + page rows). Import failures are returned as structured `DocumentImportResult` errors (missing, invalid, corrupted, password-protected, empty, image-only); no OCR, chunking, or LLM processing is involved.
* The semantic chunking ticket added `IChunkingService`/`ChunkingService`, a deterministic non-LLM service that produces `ChunkEntity` rows from normalized page text (see [[Features/Semantic Chunking]]). It does not write to the database itself; it is now registered in DI and invoked by `PipelineOrchestrator`, which persists the produced chunks ([[Features/MVP Avalonia UI]]); `ProjectSettings.ChunkSize`/`ChunkOverlap` are the configuration source, passed in by the caller.
* The graph construction ticket did not change the schema: `GraphData` (the typed shape of the `GraphDocument.Graph` JSON blob) was refined from an open placeholder to a `KnowledgeGraph` subclass, and `KnowledgeGraphService` persists one `PipelineRunEntity` row plus three `GraphDocumentEntity` rows (Structural/Concept/Theme) per build, with `GraphHash` = SHA-256 of the exact stored JSON string and NodeCount/EdgeCount populated — no migration was required (see [[Features/Concept Resolution and Knowledge Graph]]).
* The graph analysis & distillation ticket did not change the schema: the stage is two deterministic services (`IGraphAnalysisService`, `IDistillationService`) plus DI-registered `DistillationSettings` defaults. Its `DistillationGraph` result is JSON-serializable and converts via `ToGraphData()` to a `GraphData` document intended for the existing `GraphDocumentEntity` mechanism with `GraphType.Distillation` (no migration); end-to-end database persistence of a distilled graph has not yet been exercised (see [[Features/Graph Analysis and Progressive Distillation]]).
* The narrative planning & output generation ticket did not change the schema: `IOutputGenerationService` persists append-only following the KnowledgeGraphService pattern — a new `PipelineRunEntity` row (Completed / `PipelineStage.OutputGeneration`) owning the required `GeneratedOutputs.PipelineRunId` FK, an insert-only `GeneratedOutputEntity` (with `TargetMinutes`, now populated by the generation stage, and `WordCount` (the generated script only — the appendix sections are pipeline metadata) / `ArtifactHash` (SHA-256 of the exact stored content) as actual measured values), and a `GraphDocumentEntity` with `GraphType.Narrative` for the narrative graph. Nothing updates or deletes rows; no migration was required (see [[Features/Narrative Planning and Output Generation]]).
* The multiple saved output versions ticket extended `GeneratedOutputs` with the `AddGeneratedOutputMetadata` migration: five nullable columns (`Title`, `EstimatedReadingMinutes`, `EstimatedSpeakingMinutes`, `Model`, `PromptVersion`) populated by the generation stage; pre-migration rows keep null there and stay readable. `IOutputHistoryService`/`OutputHistoryService` (DI singleton) lists a book's outputs newest-first (content excluded from the list), opens one, and deletes exactly one `GeneratedOutputs` row — the only deletion the persistence layer supports, and it never touches `Books`, `PipelineRuns`, `StageExecutions` or `GraphDocuments`. Generation itself stays append-only; the orchestrator's narrative/output resume additionally requires a persisted output row, so deleting an output makes a same-settings rerun regenerate it instead of failing (see [[Features/Multiple Saved Output Versions]]).
* The custom focus instructions ticket extended `GeneratedOutputs` with the `AddGeneratedOutputFocusInstructions` migration: one nullable column (`FocusInstructions`) storing the normalized user focus instructions of a focused generation, so users can see how an output was produced; pre-migration rows keep null there and stay readable. The focus text also participates in the orchestrator's narrative/output stage input hashes, so a focus change re-runs those stages instead of resuming incompatible artifacts (see [[Features/Narrative Planning and Output Generation]]).
* The output-measurement and retry hardening (post-MVP fix, no schema change) changed how `GeneratedOutputs` is measured: `WordCount`, `EstimatedReadingMinutes` and `EstimatedSpeakingMinutes` now measure the generated script only — the source-reference appendix and the "What Was Left Out" section are pipeline metadata, never prose to be measured — while `ArtifactHash` still covers the exact stored content. Rows written before the change keep their artifact-wide `WordCount` and are never rewritten; the UI falls back to the full text for legacy rows without a stored count. Output generation also retries word-budget and empty-content rejections through `StructuredLlmRetry` (three attempts, the measured count appended to the prompt, rejections logged — see [[Features/Narrative Planning and Output Generation]]), and `IDurationCalculationService` gained an `Estimate(int wordCount, double targetMinutes)` overload used by the statistics panel and the export metadata.
* The figure information pipeline (issue: Figure Information Pipeline) added the `BookFigures` table — one row per content image detected on a source page (`PageNumber`, `FigureIndex`, caption text when detected, best-effort bounds, sample dimensions, `ImageHash`) — via the `AddBookFigures` migration, written inside the existing import transaction; image bytes are never stored (they are re-extracted from `Books.SourceFile` on demand). The `AddFigureDescriptions` migration later added four nullable provenance columns (`Description`, `DescriptionModel`, `DescriptionPromptVersion`, `DescribedUtc`) for the optional vision enrichment (issue: Figure Information Pipeline, phase 2), off by default via `LlmSettings.EnableFigureVision`. Captions are detected deterministically at parse time — `PdfPigParser` uses line clustering + vertical proximity + horizontal overlap, the Office parsers use the shared `CaptionRules` keyword rule plus a caption/figure style bonus on the adjacent block; a wrong caption is worse than none, so "no caption" is always a valid result. The knowledge-extraction prompt gained a `<figures>` block per chunk ([[Features/Knowledge Extraction]]), and the extraction stage input hash includes the figure-description state, so described figures re-run extraction instead of resuming stale rows.
* The Word and OpenDocument import ticket (issue: Word and OpenDocument Import) renamed the import surface to format-neutral names — `IDocumentParser`, `IDocumentImportService`/`DocumentImportService`, `DocumentImportResult`, `DocumentParseException`, and `DocumentImportErrorKind` gained `UnsupportedFormat` — and added two parsers behind `DocumentParserRouter` (extension dispatch, case-insensitive): `DocxParser` (OpenXML SDK, confined to that file) and `OdtParser` (home-made, BCL-only). Both produce a single logical page because Word/ODF have no intrinsic pagination, so `FigureRef` bounds are null for Office figures; the `BookFigures` bounds columns were already nullable, so no migration was required. Office figure dimensions come from magic bytes via `ImageProbe` (EMF/WMF/BMP/TIFF yield no vision bytes). Legacy `.doc`/`.rtf`/`.odm` fail with `UnsupportedFormat` (see [[Features/Document Import]]).

Related: [[architecture]], [[project]]

---

# Philosophy

CerebraStill is **not** a traditional CRUD application.

It is a knowledge-processing pipeline.

```text
Book

↓

Chunks

↓

Knowledge

↓

Knowledge Graph

↓

Distillation

↓

Narrative

↓

Output
```

Every stage produces artifacts.

Persistence exists to:

* recover from failures
* inspect intermediate results
* benchmark models
* compare runs
* cache expensive computations
* enable future incremental processing

The database should never become a dumping ground for arbitrary data.

---

# Persistence Principles

## 1. Strongly typed where possible

Projects

Books

Runs

Chunks

Settings

must always be represented as relational tables.

---

## 2. JSONB for evolving structures

Knowledge extraction

Knowledge graphs

Metrics

are stored as JSONB.

These structures evolve frequently and should not require database migrations.

---

## 3. Immutable pipeline artifacts

Pipeline results should never be modified in place.

Each processing run creates new artifacts.

Historical runs must remain reproducible.

---

## 4. Original source is immutable

Imported documents (PDF, DOCX, ODT) are never modified.

Their SHA-256 hash uniquely identifies them.

---

## 5. Pipeline history is permanent

Every execution is recorded.

Never overwrite previous runs.

---

# Storage Technologies

SQLite

EF Core

SQLite JSONB

System.Text.Json

No external database is required.

---

# Database Overview

```text
Project
│
├── ProjectSettings
├── Books
│     │
│     ├── BookPages
│     │
│     ├── BookFigures
│     │
│     ├── Chunks
│     │      │
│     │      └── ChunkKnowledge
│     │
│     ├── PipelineRuns
│     │      │
│     │      ├── StageExecutions
│     │      │
│     │      ├── GraphDocuments
│     │      │
│     │      └── GeneratedOutputs
│     │
│     └── Embeddings (future)
```

---

# Table Specifications

---

## Projects

Represents a CerebraStill workspace.

One project may contain multiple books.

Fields

* Id
* Name
* Description
* RootDirectory
* CreatedUtc
* LastOpenedUtc
* CurrentBookId
* ActiveRunId
* Version
* IsArchived

Responsibilities

* Root object
* Project metadata
* Workspace location

Never store book content here.

---

## ProjectSettings

One row per project.

Stores user-configurable defaults.

Fields

* ProjectId
* DefaultModel
* EmbeddingModel
* Temperature
* ChunkSize
* ChunkOverlap
* DefaultOutputMinutes
* UseEmbeddings
* UseStreaming
* EnableCaching
* AutoSave
* OutputDirectory

This table should remain small.

---

## Books

Represents one imported document.

Fields

* Id
* ProjectId
* Title
* Subtitle
* Author
* Publisher
* Language
* ISBN
* SourceFile
* FileHash
* PageCount
* WordCount
* ImportedUtc
* Status
* Notes

FileHash is the canonical identity.

Never use filename for cache validation.

---

## Chunks

Represents semantic chunks.

Fields

* Id
* BookId
* ChunkIndex
* StartPage
* EndPage
* CharacterStart
* CharacterEnd
* TokenCount
* Text
* TextHash
* EmbeddingHash
* Metadata (JSONB)

Metadata may contain

* chapter
* section
* heading
* language

---

## ChunkKnowledge

One knowledge extraction per chunk.

Fields

* Id
* ChunkId
* ExtractionVersion
* PromptVersion
* Knowledge (JSONB)
* Confidence
* CreatedUtc

Knowledge JSON should contain

* concepts
* claims
* definitions
* examples
* relationships
* themes
* entities

* questions
No relational normalization is required.

The document should remain self-contained.

The source chunk is not embedded in the JSON: traceability is carried by the row's `ChunkId` foreign key (see [[Features/Knowledge Extraction]]).
---

## PipelineRuns

Represents one complete execution.

Fields

* Id
* BookId
* Model
* PromptVersion
* StartedUtc
* FinishedUtc
* DurationMs
* Status
* LastCompletedStage
* Cancelled
* Error

Every execution creates a new row.

Runs are immutable after completion.

---

## StageExecutions

Represents one stage of one run.

Fields

* Id
* PipelineRunId
* Stage
* Status
* StartedUtc
* FinishedUtc
* DurationMs
* InputHash
* OutputHash
* Error
* Metrics (JSONB)

Metrics may contain

* tokens
* concepts
* relationships
* nodes
* edges
* execution statistics
* resumed (set on stage rows skipped via hash-based resume)

---

## GraphDocuments

Stores every graph produced by the pipeline.

Fields

* Id
* PipelineRunId
* GraphType
* Version
* NodeCount
* EdgeCount
* GraphHash
* Graph (JSONB)
* CreatedUtc

GraphType

* Structural
* Concept
* Theme
* Distillation
* Narrative

Graph JSON should contain the complete graph.

Do not split graphs across multiple relational tables.

---

## GeneratedOutputs

Represents user-facing outputs.

Fields

* Id
* PipelineRunId
* OutputType
* Title
* TargetMinutes
* WordCount
* EstimatedReadingMinutes
* EstimatedSpeakingMinutes
* ArtifactHash
* Model
* PromptVersion
* FocusInstructions
* Content
* CreatedUtc

Title, the two duration estimates, Model and PromptVersion are nullable and populated at generation time (issue: Multiple Saved Output Versions); FocusInstructions is a nullable column added by the `AddGeneratedOutputFocusInstructions` migration and stores the user's focus instructions of a focused run (issue: Custom Focus Instructions); rows created before either migration carry null there.

Examples

* Markdown
* Plain text
* HTML
* Study guide

Future binary formats should store file paths instead.

---

## Embeddings (Future)

Not required for MVP.

Fields

* Id
* ChunkId
* Model
* Dimensions
* Vector
* CreatedUtc

Vectors should be stored as binary BLOBs.

Never serialize embeddings as JSON.

---

# Relationships

Project

1 → N Books

Project

1 → 1 ProjectSettings

Book
Book

1 → N BookPages

Book

1 → N BookFigures

Book

1 → N Chunks
Book

1 → N PipelineRuns

Chunk

1 → 1 ChunkKnowledge

PipelineRun

1 → N StageExecutions

PipelineRun

1 → N GraphDocuments

PipelineRun

1 → N GeneratedOutputs

---

# JSONB Usage

JSONB should only be used for evolving structures.

Allowed

* ChunkKnowledge
* GraphDocuments
* StageExecution.Metrics

Avoid JSONB for

* Projects
* Books
* PipelineRuns
* Settings

These structures are stable.

---

# File Storage

The database does not replace the filesystem.

The following remain external files.

* Original imported documents (PDF, DOCX, ODT)
* Markdown and plain-text exports
* HTML exports
* Future DOCX exports
* Future PDF exports

---

# Transactions

Each pipeline stage should execute inside its own transaction.

Successful stage

Commit.

Failed stage

Rollback only that stage.

Previous completed stages remain valid.

---

# Migrations

EF Core migrations should only be created when:

* relational schema changes
* indexes change
* constraints change

Adding properties inside JSONB documents must **not** require migrations.

---

# Repository Pattern

Repositories should expose domain objects.

Repositories must never expose SQL.

Repositories must never expose DbContext directly.

Services should depend on interfaces.

---

# Caching

Cache validation should use hashes.

Never timestamps.

The following hashes are important.

Book

SHA-256 of imported file.

Chunk

SHA-256 of normalized text.

Graph

SHA-256 of serialized graph.

Output

SHA-256 of generated content.

Stage input identity

SHA-256 of the stage's complete input identity: source artifacts, project settings and the effective LLM prompt text (a user prompt edit changes the identity, so edited stages re-run instead of resuming — see [[Features/Prompt Editing]]). The pipeline orchestrator writes InputHash on every StageExecutions row it manages; the OutputHash column exists but is not currently written.

A stage resumes only when a previous Completed row for the same book carries the same input hash. Stage statuses include Pending: a stage row is created Pending when its stage begins, then transitions through PipelineStatusTransitions to Running, then to Completed, Failed, or Cancelled. See [[Features/Complete MVP Pipeline]].

---

# Concurrency

SQLite allows only one writer.

Long-running LLM operations must occur outside database transactions.

Database writes should be short-lived.

---

# Performance

Do not eagerly load large JSON documents.

Use projections whenever possible.

Load graph documents only when required.

Avoid loading every chunk into memory simultaneously.

Process books as streams where possible.

---

# Future Expansion

The persistence architecture intentionally supports

* multiple embedding models
* multiple graph versions
* graph comparisons
* benchmark runs
* prompt versioning
* collaborative review
* cloud synchronization

without redesigning the schema.

---

# Rules for AI Agents

When modifying the persistence layer:

1. Do not normalize knowledge graphs.
2. Do not create additional graph tables.
3. Preserve historical pipeline runs.
4. Never overwrite completed artifacts.
5. Use JSONB only for evolving documents.
6. Prefer strongly typed entities for stable data.
7. Store embeddings as binary.
8. Add indexes before optimizing queries.
9. Keep migrations backward compatible.
10. Preserve reproducibility above all else.

Following these rules ensures CerebraStill remains deterministic, maintainable, and capable of reproducing any generated output from its recorded pipeline history.

