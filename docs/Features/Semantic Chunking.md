---
type: feature
status: current
tags:
- feature
- chunking
aliases: []
---

# Semantic Chunking

## Overview

Semantic chunking is the third stage of the CerebraStill pipeline ([[architecture]]): it turns normalized document text — the one-per-page text rows produced by [[Features/Document Import]] — into semantic `ChunkEntity` rows suitable for later LLM processing. It is deterministic and non-LLM: no summarization, no concept extraction.

`IChunkingService.Chunk(bookId, normalizedPageTexts, chunkSize, chunkOverlap)` returns chunks in document order with gapless zero-based `ChunkIndex`, full source-page traceability, and a deterministic SHA-256 `TextHash`. Identical input plus identical settings always produce identical chunks (all content fields; only the random `ChunkEntity.Id` differs).

Settings arrive as parameters — the caller supplies `ProjectSettingsEntity.ChunkSize` and `ChunkOverlap` (defaults 512/64, see [[persistence]]); nothing is hard-coded in the service, which stays pure (no database, no LLM, no randomness in content).

## Workflow

1. **Validate** — `chunkSize < 1` or negative `chunkOverlap` throws `ArgumentOutOfRangeException`.
2. **Build pieces** — every non-empty page is split into line pieces; document-wide character offsets are assigned over non-empty pages joined with `'\n'`. A line that fits the chunk size becomes one piece; an oversized line is cut at sentence boundaries (`. ! ?`), and a sentence that still does not fit is cut at word boundaries. All tiles are exact substrings, so pieces rejoin to reproduce the source byte-for-byte.
3. **Pack** — pieces are packed into chunks targeting `chunkSize` tokens (word-count approximation, the repo's existing convention).
4. **Overlap** — the trailing whole-line pieces of a finished chunk are carried into the next chunk, capped at `chunkSize - 1` tokens.
5. **Finalize** — each chunk gets `StartPage`/`EndPage` from its actual source pieces, document-wide `CharacterStart`/`CharacterEnd`, `TokenCount`, `Text`, lowercase-hex SHA-256 `TextHash`, and conservatively detected heading metadata.

## Components

- **`IChunkingService` / `ChunkingService`** (`src/Services/`) — the whole stage; pure, sealed, unit-tested in `tests/CerebraStill.Tests/ChunkingTests.cs`.
- **`ChunkEntity` / `ChunkMetadataDocument`** — persistence shape defined in [[persistence]].

## Design Decisions

- **Line/sentence granularity, not paragraph granularity.** The architecture sketch envisions Document → Page → Paragraph → Section → Chunk, but `TextNormalizer` strips blank lines, so true paragraph boundaries are unrecoverable downstream of normalization. The chunker works on line and sentence boundaries instead; the exact-tiling split guarantees no content is lost or duplicated.
- **Overlap is whole-line only, with three guards.** Overlap never cuts a mid-sentence fragment, never duplicates the entire previous chunk, and is dropped from the front when it would push the next chunk over `chunkSize`. This satisfies "context preservation without duplicating entire sections."
- **Conservative heading detection.** A heading-like line is short (≤80 chars), starts uppercase, and ends without sentence punctuation or a comma. The detected heading is recorded as `Section` + `Heading` on the chunk that starts with it and on subsequent chunks (carry-forward). Plain prose yields null metadata; `Chapter`/`Language` stay null because no detectable signal exists. This trades recall for the "never invent structure" rule — a short unpunctuated prose line can be mistaken for a heading.
- **`pageRange` metadata key is intentionally omitted.** [[persistence]] lists only chapter/section/heading/language for chunk metadata, and page traceability is carried by `StartPage`/`EndPage`.
- **Repo conventions reused.** Gapless 1-based page numbering and word-count `TokenCount` match `DocumentImportService`/`BookPages`; lowercase-hex SHA-256 `TextHash` matches the file-hashing convention; `Id` keeps the entity's random Guid default.
- **Settings by parameter, not direct entity read.** Parameter-passing keeps the service pure and testable; its caller (`PipelineOrchestrator`) reads the values from `ProjectSettingsEntity` and passes them in.

## Limitations

- Wired into the pipeline by `PipelineOrchestrator` (see [[Features/MVP Avalonia UI]]): registered in DI, invoked with the project's chunk settings, and the produced chunks are persisted by the orchestrator.
- `TokenCount` uses the word-count approximation; no real tokenizer is used or tested against.
- No end-to-end integration with a real PDF has been performed (out of scope for this ticket).

## Related

- [[architecture]] — pipeline stage and determinism principle
- [[persistence]] — `Chunks` table, `ProjectSettings`, metadata contract
- [[Features/Document Import]] — upstream normalized page text
- [[project]] — project status
- [[Features/MVP Avalonia UI]] — pipeline orchestration that invokes and persists this stage