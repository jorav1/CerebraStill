---
type: feature
status: current
tags:
- feature
- ui
- pipeline
aliases: []
---

# MVP Avalonia UI

## Overview

The MVP control panel (issue "Build the MVP Avalonia UI") is the minimal Avalonia interface needed to operate and test the entire pipeline: create/open a project, import a document (PDF, Word .docx, OpenDocument .odt), see book information, set an arbitrary target duration, run the full nine-stage pipeline with per-stage status and progress, see understandable errors with Retry, and view/copy/save/regenerate the generated output. It is intentionally a control panel, not the final CerebraStill interface.

The UI is pure MVVM: views contain no business logic, and the view model talks exclusively to service interfaces. Pipeline runs use `IProgress<PipelineProgress>` and `CancellationToken`; file dialogs and the clipboard go through the window's `TopLevel`, which App injects into the view model so the view itself stays logic-free.

## Pipeline Orchestration

`IPipelineOrchestrator` / `PipelineOrchestrator` (`src/Services/`) sequences the nine user-facing display stages on top of the existing stage services — none of which were modified:

1. **Import & Parse** — verifies the book and its `BookPages` rows exist (the document itself was imported earlier via `IDocumentImportService`).
2. **Semantic Chunking** — chunks the normalized page text with `IChunkingService` using the project's `ChunkSize`/`ChunkOverlap`; resumed by content hash when the book's chunks already exist ([[Features/Complete MVP Pipeline]]).
3. **Knowledge Extraction** — `IKnowledgeExtractionService.ExtractBookAsync` (resumes per chunk).
4. **Concept Resolution** — `IConceptResolutionService.ResolveBookAsync`, run for stage display; the result is intentionally discarded because graph construction re-resolves deterministically (duplicate deterministic work, no LLM).
5. **Graph Construction** — `IKnowledgeGraphService.BuildGraphsAsync`.
6. **Graph Analysis** — loads the persisted Concept graph (`GraphDocuments`, `GraphType.Concept`, latest run for the book) and calls `IGraphAnalysisService.Analyze`.
7. **Distillation** — `IDistillationService.Distill` to `TimeSpan.FromMinutes(targetMinutes)` — any positive duration, deliberately not restricted to 1–2 minutes.
8. **Narrative Planning** — `INarrativePlanningService.PlanAsync`.
9. **Output Generation** — `IOutputGenerationService.GenerateAsync` with `OutputType.Markdown`.
`RunAsync` additionally accepts an optional focus instruction string (issue: Custom Focus Instructions): it is normalized and length-validated (500 characters, rejected before any run row is created), injected into the two tail-stage user prompts only, hashed into the tail stages only, and persisted with the output — see [[Features/Narrative Planning and Output Generation]].

Persistence: one `PipelineRunEntity` plus one `StageExecutionEntity` per display stage (started/finished/duration/status/error), updated as stages proceed. The display stages are modelled by `PipelineDisplayStage`/`PipelineDisplayStages` because the persisted `PipelineStage` enum is frozen: "Concept Resolution" shares `KnowledgeGraphConstruction` with "Graph Construction". `IKnowledgeGraphService` and `IOutputGenerationService` still create their own additional `PipelineRuns` rows (documented existing behavior) — the orchestrated run is the one carrying stage rows.

Errors are mapped to understandable messages in the orchestrator (`LlmInvalidResponseException` → "LLM returned invalid structured output.", `HttpRequestException` → unreachable local LLM server, graph validation summaries, missing-file language, cancellation). Full technical detail stays on the failing `StageExecutions.Error` column and in logs — raw stack traces never reach the UI. User cancellation marks run and stage `Cancelled`; an LLM request timeout also surfaces as `OperationCanceledException`, but the run token is uncancelled, so it is recorded as `Failed` with a timeout message.

## UI

`MainWindow` renders the wireframe layout ([[UI/cerebrastill-wireframe]] / issue ASCII sketch): header with the current project, sidebar with the project list (Open by folder first — it creates and names the project automatically and is remembered as the project's RootDirectory, which the Import Document picker starts inside; Create by name remains for folder-less projects), the book list of the current project, and a main pane with the Import Document button (PDF, Word .docx, OpenDocument .odt), Book Information (Title, Author, Pages, Words, Chunks, File, Hash), target duration selector (presets + Custom, see Duration Presets and Statistics below), an optional focus instructions text box ("What should this distillation focus on?", issue: Custom Focus Instructions — see [[Features/Narrative Planning and Output Generation]]), Start/Cancel, the nine-stage status list (Pending ○ / Running ● / Completed ✓ / Failed ✗ / Cancelled ⊘), overall progress bar, an error panel with Retry, the generated output with Copy/Save/Open in Window/Regenerate (the reading window shows the output in a larger read-only view and exports from there — see [[Features/Markdown and Plain Text Export]]), the duration statistics panel of a completed run, and a Saved Outputs history list for the selected book (each version can be opened or deleted; opening one fills a Generation metadata panel and the section reports its empty, generating, load-failure and deleted states — see [[Features/Multiple Saved Output Versions]]). A status bar shows the current stage, progress and elapsed time. Basic light/dark follows the existing FluentTheme; graph visualization and themes beyond that are out of MVP scope; LLM server settings and prompt editing live in their own dialogs ([[Features/Prompt Editing]], [[Components/Local LLM Service]]); the LLM settings dialog also carries the optional figure-vision toggle ("Describe figures without captions", off by default — issue: Figure Information Pipeline, phase 2).

Stage list items are `StageStatusItem` — plain `ObservableObject`s, deliberately not `ViewModelBase`, so the `ViewLocator` is never asked for a stage view; an `ItemsControl` `DataTemplate` renders them.

## Duration Presets and Statistics

The target duration selector offers four presets — Quick Overview (2 min), Key Takeaways (5 min), Short Read (10 min), In-depth Summary (20 min) — plus a Custom entry. **Presets are pure UI convenience, not different pipeline implementations**: selecting one simply sets the existing `TargetMinutes` value that flows unchanged into the pipeline. Selection is one-directional: a preset overwrites the target text box, and hand-typing a value that matches no preset switches the selector to Custom (the text box remains the Custom input; retyping a preset value does not switch back).

After a successful run, a statistics panel shows word count, estimated reading duration, estimated speaking duration, target duration, actual estimated duration and their difference. These are computed by `IDurationCalculationService` (`src/Services/`, DI singleton) from the output's script-only word count — the word count persisted with the generated output, which excludes the deterministic source-reference and "What Was Left Out" sections (pipeline metadata, never prose to be measured; a fresh run uses the value from generation, an opened saved output its stored one, and legacy rows without a stored count fall back to the full text) — divided by configurable words-per-minute values (`LlmSettings.ReadingWordsPerMinute` default 200, `SpeakingWordsPerMinute` default 130, editable in the LLM settings dialog and persisted through `LlmSettingsStore`; see [[Components/Local LLM Service]]). The LLM is never asked to estimate duration.

Design decisions worth knowing before changing this area:

- "Actual estimated duration" is the speaking-based estimate, because the target is a spoken duration; difference = actual − target (positive = runs longer than target).
- The displayed target duration is the value actually handed to the pipeline (the text box double), not the whole-minute value persisted on the output row — this avoids confusing mismatches.
- One rounding rule for every displayed duration: one decimal place, away from zero, invariant culture.
- Empty, null or whitespace-only output yields plain zero durations — never NaN, never an exception.
- Statistics are cleared when a run starts; opening a saved output computes them from its stored script-only word count and its stored whole-minute target (legacy rows fall back to the current text-box value) — see [[Features/Multiple Saved Output Versions]]. Changing the WPM settings affects subsequent estimates but does not recompute the currently displayed panel until the next run or until a saved output is reopened.
## Components

- **`IPipelineOrchestrator` / `PipelineOrchestrator`** (`src/Services/`) — the run sequencer; unit-tested in `tests/CerebraStill.Tests/PipelineOrchestratorTests.cs` (happy path, cancellation, LLM failure) with a hand-rolled fake LLM and real stage services.
- **`PipelineDisplayStage` / `PipelineDisplayStages` / `PipelineFailedException`** (`src/Services/IPipelineOrchestrator.cs`) — display-stage model, persistence mapping, user-facing failure carrier.
- **`PipelineProgress`** (`src/Models/`) — the `IProgress<T>` payload: stage index, name, overall progress, friendly message.
- **`MainWindowViewModel`** (`src/ViewModels/`) — all control-panel state and commands; delegates to `IProjectService`, `IBookService`, `IDocumentImportService`, `IPipelineOrchestrator`.
- **`IDurationCalculationService` / `DurationCalculationService`** (`src/Services/`) — deterministic duration statistics for a completed run (word count, reading/speaking estimates, target, actual, difference); pure calculation over the live `LlmSettings` singleton, no LLM involvement. An `Estimate(int wordCount, double targetMinutes)` overload takes an already measured script-only word count — what the statistics panel and the export metadata use, so the pipeline metadata sections never inflate the durations. Unit-tested in `tests/CerebraStill.Tests/DurationCalculationTests.cs`.
- **`IExportService` / `ExportService`** (`src/Services/`) — file export behind the Save button and the reading window's Export button: straight into the selected project's folder when one is set (collision-safe naming), save dialog otherwise; Markdown with YAML front matter or plain text with a readable metadata header, written UTF-8 (no BOM); formatting is pure and I/O-free, decoupled from the UI. See [[Features/Markdown and Plain Text Export]].
- **`OutputWindow` / `OutputWindowViewModel`** (`src/Views/`, `src/ViewModels/`) — the dedicated reading window opened by "Open in Window": a read-only text surface with Export… and Close buttons; Export delegates to the main view model's export so both windows share one behavior.
- **`StageStatusItem` / `UiStageStatus`** (`src/ViewModels/`) — the nine stage rows; Pending lives in the UI item because the persisted `PipelineStatus` enum is frozen.
- **`MainWindow`** (`src/Views/`) — the wireframe layout; bindings only.
- **DI** — `AddCerebraStill()` now registers `IChunkingService` (deliberately unregistered until orchestration existed) and `IPipelineOrchestrator`; `App.axaml.cs` builds one shared `ServiceProvider`, initializes the database through it, and constructs the view model from it.
- **Persistence additions** — `IProjectService.GetAllProjectsAsync`, `IBookService.GetBooksByProjectAsync`/`GetBookByIdAsync`/`GetChunkCountAsync` for the sidebar and book information panel.
## Related

- [[architecture]] — pipeline stages, presentation-layer MVVM rule, error-recovery principles the orchestrator follows
- [[project]] — project status history
- [[persistence]] — `PipelineRuns`/`StageExecutions`/`Chunks` persistence contracts
- [[Features/Document Import]] — upstream book import the control panel triggers
- [[Features/Semantic Chunking]] — first pipeline stage wired by the orchestrator
- [[Features/Narrative Planning and Output Generation]] — final stages wired by the orchestrator
- [[Features/Markdown and Plain Text Export]] — file export behind the Save button (Markdown / plain text with metadata)
- [[Features/Multiple Saved Output Versions]] — the Saved Outputs history list and per-version open/delete in the control panel
- [[Components/Local LLM Service]] — `LlmSettings` words-per-minute values that feed the duration estimation