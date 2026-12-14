---
type: feature
status: current
tags:
- feature
- pipeline
- resume
aliases: []
---

# Complete MVP Pipeline

## Overview

The MVP pipeline integration ticket (issue "Integrate & Validate Complete MVP Pipeline") closes the gap between "working components" and an actual MVP: [[Features/MVP Avalonia UI]] already sequenced the nine display stages over the existing stage services; this ticket makes that pipeline **resumable by content hash**, gives stage rows a real **state machine**, and adds the ticket's **MVP logging event list** — without modifying a single stage service.

Naming note: the ticket asks for an `IPipelineService`. The repository's established, documented equivalent is `IPipelineOrchestrator` / `PipelineOrchestrator` (`src/Services/`) — DI registration, the view model and the tests all reference it. The name was kept; this document records the mapping instead of renaming.

## Stage State Machine

`PipelineStatus` gained one member: `Pending = 4` (appended — values are persisted as plain integers, so no migration). `PipelineStatusTransitions.Transition(from, to)` is the single guard; it throws `InvalidOperationException` on anything outside the legal table:

```text
Pending → Running          (stage begins)
Pending → Completed        (documented resume shortcut)
Running → Completed        (stage finished)
Running → Failed           (stage failed)
Running → Cancelled        (run cancelled)
```

Every stage row is created `Pending` at the moment its stage begins, then moves through the guard to `Running`, then to `Completed`/`Failed`/`Cancelled`. Resumed stages walk the same `Pending → Running → Completed` path with `"resumed": true` in their `Metrics` JSON document (`StageMetricsDocument.Resumed` — an evolving blob key, no migration). Rows are still created lazily (a row appears when its stage begins), which preserves the existing cancellation semantics: a run cancelled before any stage produces no stage rows beyond the one that was executing.

## Hash-Based Resume

`StageExecutionEntity.InputHash` (a column that already existed, previously never written) is now populated by the orchestrator for every stage row; the sibling `OutputHash` column remains unused. Before a stage runs, the orchestrator computes its **input hash** — SHA-256 hex, lowercase, the repo's hash convention — from the stage's complete input identity:

| Stage | Input identity |
| --- | --- |
| Import & Parse | `Books.FileHash` + parsed page count |
| Semantic Chunking | FileHash + project `ChunkSize` + `ChunkOverlap` + page count |
| Knowledge Extraction | ordered chunk `TextHash` values + `KnowledgeExtractionService.ExtractionVersion` + `KnowledgeExtractionPrompt.PromptVersion` (the ticket's "Knowledge Extraction Input Hash") |
| Concept Resolution / Graph Construction | the extraction input hash, tagged per stage — the tag is what disambiguates the two rows that share the persisted `KnowledgeGraphConstruction` value |
| Graph Analysis | the loaded concept graph's `GraphHash` |
| Distillation | concept `GraphHash` + target duration + every `DistillationSettings` value that affects selection |
| Narrative Planning | the chained distillation hash (the distilled graph is a deterministic function of it) + `NarrativePlanningPrompt.PromptVersion` + the focus instructions, when non-empty |
| Output Generation | the chained narrative hash + `OutputType` + `OutputGenerationPrompt.PromptVersion` + the focus instructions, when non-empty |
Focus instructions (issue: Custom Focus Instructions) participate only in the two tail-stage hashes: a focus change re-runs Narrative Planning and Output Generation while every upstream stage — including Knowledge Extraction — resumes as before, and empty or whitespace-only focus hashes byte-identically to no focus at all (see [[Features/Narrative Planning and Output Generation]]).

A stage **resumes** when the most recent `StageExecutionEntity` of the same book has `Status = Completed`, the same persisted stage value, and the same `InputHash`. On a match the stage body is skipped, the row still walks the state machine, `Metrics` records `resumed: true`, and the UI still receives start + completion progress reports (overall 0 → 100). Because Concept Resolution and Graph Construction share a persisted stage value, the hash comparison — not the stage value alone — is part of the match. Stage rows exist only on orchestrated runs, so the auxiliary `PipelineRuns` rows created by `KnowledgeGraphService`/`OutputGenerationService` can never be matched.

Hashes are computed **after the artifacts they describe exist**: the extraction hash runs after Semantic Chunking (chunks are created by it), the tail hashes run after Graph Construction (the concept graph is created by it). A first run therefore persists real hashes on every row, and a second run with identical inputs resumes all nine stages.

### Narrative + Output pair rule

The narrative plan is persisted only by `OutputGenerationService` (as a `GraphType.Narrative` graph document) and cannot be reconstructed independently. Narrative Planning and Output Generation therefore resume as **one unit**: the pair is skipped only when the Output Generation input hash matches a previous Completed row **and a persisted output row still exists for the book** (`HasPersistedOutputAsync` — the resume-after-delete guard; without it a same-settings rerun after an output deletion would "resume" and then fail to rehydrate), in which case the book's most recent `GeneratedOutputEntity` is rehydrated into the returned `GeneratedOutput` (joined through its run row's `BookId`). When the output was deleted, the tail stages re-run and append a fresh row ([[Features/Multiple Saved Output Versions]]). A failed final output re-runs only the two tail stages — never extraction.

### What is deliberately not skipped

Graph Analysis and Distillation are deterministic and cheap (no LLM, no persistence of their own), but their in-memory results feed the stages below them. They may resume only when the stages consuming those results also resume; otherwise their bodies re-run so the in-memory chain (`conceptGraph → distilled → narrative`) stays intact.

## Error Recovery

- A failed LLM request is retryable: the next run resumes every stage whose hash still matches and re-runs only the failed tail.
- A failed chunk extraction does not invalidate successfully processed chunks: `KnowledgeExtractionService`'s per-chunk skip and per-chunk commit remain the partial-failure layer underneath the stage-level hash resume.
- A failed final output does not require re-extracting the book: extraction resumes on its hash; only narrative planning and output generation re-run.
- Changing `ProjectSettings.ChunkSize`/`ChunkOverlap` changes the chunking hash, which re-chunks (new chunks are appended; historical chunks and their `ChunkKnowledge` rows are never touched — append-only persistence) and invalidates the extraction hash and everything chained from it.

## Cancellation

Cancellation works through every stage (the token reaches PDF-adjacent verification, chunking, LLM extraction, graph processing and narrative generation). A cancelled run persists `Cancelled` on the run and on the executing stage row without corrupting previously persisted artifacts; bookkeeping writes (hash lookups, stage/run saves, output rehydration) run on `CancellationToken.None` — the established pattern — so a cancelled run still records its outcome.

## MVP Logging

The orchestrator logs through the repository's established `Debug.WriteLine`/trace pattern (`Log` helper, prefix `CerebraStill pipeline:`). No logging framework was introduced; LLM request statistics (model, duration, tokens, outcome) remain logged by `OpenAICompatibleLLMService.LogDiagnostics`. Logged events:

```text
Pipeline started            (book id, target minutes)
Stage started               (stage name)
Stage completed             (stage name, duration in ms; "(resumed)" marker when applicable)
Stage failed                (stage name + exception type/message only)
Stage resumed               (stage name)
Items processed             (chunk count; extracted/skipped counts; node/edge counts; output word count)
Pipeline completed          (book id, final status, total duration)
```

Book/chunk text, page text, LLM prompts and LLM output content are never logged; the run-level failure log keeps the technical exception for the developer, while the UI only ever sees the mapped friendly message.

## Performance

LLM extraction remains per-chunk and incremental (`KnowledgeExtractionService`); the orchestrator never constructs one prompt for a whole book. The 100–200 page / 50k–100k word target is a manual smoke-run concern (no large fixture in the repo); the incremental design and hash-based resume are what make it usable at that size.

## Validation Evidence

`tests/CerebraStill.Tests/PipelineOrchestratorTests.cs` (hand-rolled fake LLM with call counters and type-keyed reply queues, real stage services):

- Happy path, cancellation and LLM-failure mapping: unchanged from the UI ticket, still green.
- `SecondRun_IdenticalInputs_ReuseEveryStage_ZeroLlmCalls`: second run completes with zero LLM calls, returns the identical persisted output (same row rehydrated), nine Completed stage rows all marked resumed.
- `PartialExtractionFailure_SecondRun_ExtractsOnlyTheMissingChunks`: first run fails mid-extraction; second run's structured-call budget is exactly (chunks − 1) + 1 narrative plan — the completed chunk is never re-extracted.
- `FinalOutputFailure_Rerun_PerformsZeroExtractionCalls`: failing the completion call and re-running performs one structured call (narrative only) and zero extraction calls.
- `ChunkSettingsChange_InvalidatesChunkingAndExtractionHashes`: changing chunk settings re-chunks (new chunks appended), re-runs extraction, and the affected rows carry different input hashes and no resumed marker.
- Transition-guard theories: the allowed table passes; `Completed → Running`, `Failed → Completed` and other illegal transitions throw.

Full suite: `dotnet test tests/CerebraStill.Tests/CerebraStill.Tests.csproj` — 160 passing (144 pre-existing + 16 new).

## Components

- **`PipelineOrchestrator`** (`src/Services/`) — hash computation, resume lookup (`FindResumableStageAsync`), output rehydration (`LoadLatestOutputAsync`), state-machine transitions, MVP logging.
- **`PipelineStatusTransitions`** (`src/Models/PipelineStatus.cs`) — the transition guard; `Pending = 4` appended to `PipelineStatus`.
- **`StageMetricsDocument`** (`src/Models/`) — `resumed` key for resumed stages (JSON blob, no migration).
- Stage services, `MainWindowViewModel`, DI registration and the persistence schema: deliberately unchanged.

## Related

- [[Features/MVP Avalonia UI]] — the nine-stage sequencing this ticket makes resumable
- [[persistence]] — StageExecutions/PipelineRuns contracts; Caching section updated for InputHash/OutputHash
- [[Features/Knowledge Extraction]] — the per-chunk resume layer underneath the stage-level hash resume
- [[Features/Narrative Planning and Output Generation]] — the tail pair that resumes as one unit