---
type: feature
status: current
tags:
- feature
- knowledge-extraction
- llm
aliases: []
---

# Knowledge Extraction

## Overview

Knowledge extraction is the fourth stage of the CerebraStill pipeline ([[architecture]]) and the first LLM-powered one: it turns each persisted semantic chunk ([[Features/Semantic Chunking]]) into a `KnowledgeFragment` — the raw, per-chunk semantic observation defined in [[knowledge-graph]]. It extracts knowledge; it never summarizes.

`IKnowledgeExtractionService.ExtractBookAsync(bookId)` processes a book's chunks independently and writes exactly one `ChunkKnowledge` row per chunk ([[persistence]]): a strongly typed, versioned, self-contained JSON document traceable to its chunk through the `ChunkId` foreign key. Chunks are committed one at a time, so a failure on chunk 500 leaves chunks 1–499 completed and the next run resumes from 500.

Concepts are **not** merged across chunks here — "Habit", "Habits", and "Habit formation" stay separate raw observations. Concept resolution and graph construction now consume these fragments ([[Features/Concept Resolution and Knowledge Graph]]); distillation is a later ticket.

## Workflow

1. **Load** — the book's chunks in `ChunkIndex` order plus the chunk ids that already have a knowledge row. Unknown book → `KeyNotFoundException`.
2. **Resume check** — a chunk is skipped only when its `ChunkKnowledge` row was produced by the *current effective prompt revision* (user prompt edits re-extract stale rows in place — see [[Features/Prompt Editing]]). Rows written before the `PromptVersion` column existed count as the built-in default.
3. **Extract** — for each remaining chunk, a versioned prompt (the effective system prompt and revision from the prompt store — [[Features/Prompt Editing]]) is sent through `ILLMService.GenerateStructuredAsync<KnowledgeFragment>` in JSON mode. The system prompt mandates: no summarizing, no invented facts, no external knowledge, extraction only from the chunk, preserved uncertainty, structured JSON only, confidence values (0–1), and grounded source references. When the chunk's pages contain figures, a `<figures>` block lists them in the user prompt: caption text when one was detected at import ([[Features/Document Import]]), a vision-model description when enrichment ran, or an explicit "no caption — the image's content is unknown" note. The model is told never to invent figure content.
4. **Validate** — every present item must carry its required fields, every confidence must be present and within [0, 1], and every relationship type must be one of the thirteen canonical edge types from [[knowledge-graph]] (parsed case-insensitively; an unknown type — e.g. a model-invented edge type — normalizes to the canonical catch-all `RelatedTo` instead of failing the chunk). Null/empty lists are valid. Violations throw `LlmInvalidResponseException`; the chunk gets no row and previously committed chunks stay intact. Compliance violations are retried up to three attempts in total (`StructuredLlmRetry`), each retry appending the rejection reason to the user prompt so the model can correct itself — one bad response must not abort a whole book run. Truncated responses are excluded from the retry, since the same token cap would truncate again. Each rejection — and each truncation — is recorded in the per-run log ([[persistence]]) with the chunk position and id and the full exception chain, so a run that appears stalled stays diagnosable.
5. **Persist** — the fragment is stored as `ChunkKnowledgeEntity { ChunkId, ExtractionVersion = 1, Knowledge, Confidence }`, where `Confidence` is the mean of all item confidences (null for an empty fragment). Each row is saved immediately — no run-wide transaction.

## Components

- **`IKnowledgeExtractionService` / `KnowledgeExtractionService`** (`src/Services/`) — the stage; DI-registered singleton following the `BookService` pattern (own `DbContext` per unit of work).
- **`KnowledgeExtractionPrompt`** (`src/Services/`) — the versioned prompt template and its rules.
- **Figure context** (issue: Figure Information Pipeline) — `BuildFigureBlock` appends the `<figures>` block from the `BookFigures` rows whose pages fall inside the chunk's page range; optional vision descriptions come from `IFigureDescriptionService`/`FigureDescriptionService` (off by default, `LlmSettings.EnableFigureVision`), which describes caption-less figures one at a time with corrective retries and per-figure commits.
- **`KnowledgeFragment` and item models** (`src/Models/KnowledgeModels.cs`) — `Concept`, `Claim`, `Definition`, `Example`, `Relationship` (with the `RelationshipType` enum), `Theme`, `Entity`, `Question`.
- **`ChunkKnowledgeEntity`** — persistence shape defined in [[persistence]]; the JSON column maps through `JsonDocumentConverter<KnowledgeFragment>`.

## Limitations

- Not wired into the pipeline: nothing persists chunks yet (the chunking ticket deferred that), so an end-to-end run outside tests finds zero chunks. Pipeline orchestration is a later ticket.
- No re-extraction on prompt-version change: a chunk with any existing row is skipped; a future ticket may compare `ExtractionVersion`.
- No distillation — deliberately out of scope (concept resolution and graph construction landed in a later ticket, consuming these fragments).
- Extraction reproducibility depends on the LLM server; given the same input/model/settings the stored row is deterministic only to the extent the model is.

## Related

- [[knowledge-graph]] — Knowledge Fragments, edge types, extraction philosophy
- [[persistence]] — `ChunkKnowledge` contract
- [[Features/Semantic Chunking]] — upstream chunks
- [[Components/Local LLM Service]] — `ILLMService` structured output
- [[project]] — project status
- [[Features/Concept Resolution and Knowledge Graph]] — downstream consumer of the extracted fragments