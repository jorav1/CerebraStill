---
type: feature
status: current
tags:
- feature
- output-history
- persistence
aliases: []
---

# Multiple Saved Output Versions

## Overview

Users can generate and retain several distillations of the same book — a 2-minute overview next to a 10-minute read, and so on. Every generation appends a new `GeneratedOutputs` row (the append-only design of [[Features/Narrative Planning and Output Generation]]); nothing is overwritten. The control panel ([[Features/MVP Avalonia UI]]) gains a **Saved Outputs** list for the selected book: each entry shows its title, duration and creation date, and can be opened into the output pane or deleted. Opening an output also reveals a **Generation metadata** panel with its title, target duration, actual duration, word count, generation date, model and — when it was generated with focus — the focus instructions (issue: Output History and Generation Metadata UI). The section reports its state: an empty-state message when a book has no saved outputs, a "Generating output…" hint while a run is in progress, a load-failure message when the history cannot be read, and an "Output deleted." confirmation after a deletion. Deleting an output removes only its own row — the book, its pipeline runs, stage executions and graph documents all survive.

## Workflow

1. **Generate** — each pipeline run (Start Processing / Regenerate, [[Features/Complete MVP Pipeline]]) persists its output as a new row with the metadata the issue requires: unique id, owning book (through the `PipelineRunId → PipelineRuns.BookId` FK chain), auto-generated title (`"{N}-minute {format}"`), target minutes, actual word count and estimated reading/speaking minutes (stored via `IDurationCalculationService`, all measured on the generated script only — the metadata appendix sections are excluded), generation timestamp, content, and the model/prompt-version metadata (`LlmCompletionResult.Model`, the effective output-generation prompt version).
2. **View history** — selecting a book loads its outputs newest-first into the list (`IOutputHistoryService.GetForBookAsync`; the content is deliberately not projected, so listing never pulls large text). Legacy rows without a stored title fall back to a creation-date label. A book without outputs shows an empty-state message; a failing load shows a load-failure message instead of failing silently.
3. **Open** — `OpenOutputAsync` fetches the full row (`GetAsync`), loads the content into the output pane, recomputes the duration statistics from the stored content and the row's stored target (legacy rows fall back to the current TextBox value), and fills the generation-metadata panel from the stored detail (stored values; the Actual duration row prefers the stored speaking-based estimate and falls back to the value just recomputed for the statistics panel on legacy rows; missing fields render "—" and the Focus row hides when no focus was stored). The history list stays visible while an output is open, so returning to the book's outputs needs no navigation.
4. **Delete** — `DeleteOutputAsync` calls `IOutputHistoryService.DeleteAsync`, which removes exactly one `GeneratedOutputs` row, and confirms with an "Output deleted." message. If the deleted output is the one currently displayed, the pane, the Copy/Save buttons, the statistics panel and the metadata panel are cleared so no phantom content can be acted on.
5. **Generate another version** — no new command is needed: a different target duration (the 2/5/10/20-minute presets) produces a new row, and after a deletion a same-settings rerun regenerates instead of resuming (see Design Decisions).

## Design Decisions

- **Extend, do not parallel-store**: the issue's field list maps onto five new nullable columns on the existing `GeneratedOutputs` table (`Title`, `EstimatedReadingMinutes`, `EstimatedSpeakingMinutes`, `Model`, `PromptVersion`) via one additive migration (`AddGeneratedOutputMetadata`). Nullability is what keeps pre-migration rows compatible; no default values are added.
- **No direct `BookId` column**: the book relationship stays explicit and enforced through `GeneratedOutputs.PipelineRunId → PipelineRuns.Id` and `PipelineRuns.BookId → Books.Id` (`PRAGMA foreign_keys=ON`), exactly as the issue allows ("as appropriate to the existing data model").
- **Generation stays append-only; deletion is user-initiated only**: `IOutputGenerationService` never updates or deletes. The new `IOutputHistoryService` is the only path that removes a row, and it deletes one `GeneratedOutputs` row per call — the FK is child-side, so no cascade can reach the book or the pipeline artifacts.
- **Resume-after-delete guard**: resume decisions are hash-based, and the Completed `StageExecutions` rows survive an output deletion. Without a guard, a same-settings rerun would "resume" the narrative/output pair and then throw from `LoadLatestOutputAsync`. `PipelineOrchestrator` now computes the pair's resume decision only while a persisted output row still exists for the book (`HasPersistedOutputAsync`); when the output was deleted, the tail stages re-run and produce a fresh row.
- **Title is auto-generated**: the issue lists a title field but defines no title-input UX, so the generation stage stores a deterministic `"{N}-minute {format}"` title.
- **"Settings reference" is the existing columns**: `TargetMinutes` + `OutputType` plus the new `Model`/`PromptVersion` metadata carry the configuration identity; no separate settings-JSON column was added.
- **List query tolerates orphans by construction**: the history query inner-joins `GeneratedOutputs` to `PipelineRuns`, so an output whose run row were missing (impossible under the enforced FK) would be excluded rather than crash the list.
- **Deleting the displayed output clears the pane**: the view model tracks the opened output id; a matching deletion clears `OutputText`/`HasOutput`/`HasDurationStats` and the generation-metadata panel.
- **Status feedback stays in the Saved Outputs section**: empty/load-failure/deletion messages use one dedicated `OutputHistoryMessage` property instead of the pipeline error panel (`HasError`/`ErrorMessage` + Retry), which is reserved for run failures; the generating hint binds to the existing `IsRunning` flag, so no new run state was added.

## Components

- **`GeneratedOutputEntity`** (`src/Data/Entities/GeneratedOutputEntity.cs`) — five new nullable columns; existing columns untouched.
- **`AddGeneratedOutputMetadata` migration** (`src/Data/Migrations/`) — additive nullable `AddColumn`s, mirroring `AddChunkKnowledgePromptVersion`.
- **`IOutputGenerationService` / `OutputGenerationService`** (`src/Services/`) — now stores the per-output metadata at generation time; constructor gains `IDurationCalculationService`. The `GenerateAsync` signature and the `GeneratedOutput` result record are unchanged.
- **`IOutputHistoryService` / `OutputHistoryService`** (`src/Services/`) — `GetForBookAsync` (newest first, no content), `GetAsync` (full detail or null), `DeleteAsync` (idempotent, one row only). DI singleton; opens its own `CerebraStillDbContext` per call (no DbContext escapes the Services layer). The summary/detail records live in the interface file (precedent: `DurationEstimate`).
- **`PipelineOrchestrator`** (`src/Services/`) — `HasPersistedOutputAsync` guard on the narrative/output resume decision.
- **`MainWindowViewModel` / `MainWindow.axaml`** — `OutputHistory` list, `SelectedOutput`, `OpenOutputCommand`, `DeleteOutputCommand`; the list loads on book selection and refreshes after a successful run and after a deletion. Opening an output fills the generation-metadata panel (`HasOutputMetadata` plus precomputed display strings: title, target/actual duration, word count, generation date, model, focus), and `OutputHistoryMessage` carries the empty/load-failure/deletion feedback. The view contains no logic.
- **Tests** — `tests/CerebraStill.Tests/OutputHistoryTests.cs` (multiple outputs per book, ordering, delete isolation, restart persistence, legacy-row compatibility), the metadata assertions in `OutputGenerationTests`, `DeletedOutput_SameSettingsRerun_RegeneratesInsteadOfResuming` in `PipelineOrchestratorTests`, and `tests/CerebraStill.Tests/MainWindowViewModelTests.cs` (history loading, empty state, load-failure state, open/delete navigation with metadata and legacy-row handling).

## Limitations

- Out of scope by design: automatic output comparison, advanced filtering/search over the history, cross-book output history, version branching/merging, cloud backup.
- "Generate another version" with the SAME target duration still resumes (the documented hash-based resume semantics) and re-displays the existing output; a genuinely new version comes from a different target duration or after the previous output was deleted. Forcing a duplicate row on identical settings was treated as out of scope.
- The title is auto-generated; there is no rename UI.

## Related

- [[Features/Narrative Planning and Output Generation]] — the append-only generation the history builds on
- [[Features/MVP Avalonia UI]] — the control panel that hosts the Saved Outputs list
- [[Features/Complete MVP Pipeline]] — the run that produces each version
- [[persistence]] — `GeneratedOutputs` contract and the append-only/deletion rules