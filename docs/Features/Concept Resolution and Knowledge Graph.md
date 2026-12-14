---
type: feature
status: current
tags:
- feature
- concept-resolution
- knowledge-graph
aliases: []
---

# Concept Resolution and Knowledge Graph

## Overview

Concept resolution and knowledge graph construction are the deterministic stages that turn the raw per-chunk `KnowledgeFragment`s ([[Features/Knowledge Extraction]]) into canonical concepts and inspectable knowledge graphs ([[knowledge-graph]]). No LLM is involved anywhere in this stage — the LLM's role ends at extraction.

`IKnowledgeGraphService.BuildGraphsAsync(bookId)` orchestrates the whole stage for one book: load the book's chunks and their `ChunkKnowledge` rows, run concept resolution, build the Structural, Concept and Theme graphs, validate each graph, and persist all three as `GraphDocument` rows ([[persistence]]). Every identifier derives from a stable SHA-256 hash (`StableId`), so the same book data always produces the same concept ids, the same graph ids, and the same `GraphHash`.

## Workflow

1. **Load** — the book (unknown book → `KeyNotFoundException`) and its chunks in `ChunkIndex` order; chunk order is the deterministic processing order everything downstream inherits.
2. **Concept resolution** (`IConceptResolutionService`) — merges duplicate raw concept observations into `CanonicalConcept`s through progressively stronger steps:
   * **Normalize** — trim, collapse whitespace, case-fold, strip punctuation. Deliberately *not* `TextNormalizer`, whose normalization is page-text specific.
   * **Exact match** — observations grouped by their normalized key.
   * **Alias match** — a minimal built-in deterministic seed map (AI → Artificial Intelligence, ML → Machine Learning). The repository has no alias data source, so this explicit map is the deterministic alias data; it is extended deliberately, never LLM-derived.
   * **Optional embedding similarity** — via `IEmbeddingSimilarity` (merge threshold 0.92). The default registration is a no-op stub that never merges, so embeddings are never mandatory.
   
   The canonical surface form is chosen by a deterministic tie-break: most frequent → longest → first seen (this is what makes "AI" resolve to "Artificial Intelligence"). Confidence is the mean of merged observations; `SourceChunks` records chunk order. Fragment relationships are resolved to canonical concept ids through the same lookup; relationships with unresolvable or self endpoints are dropped and counted (`UnresolvedRelationships`, `SelfRelationships`) so the graph builder's strict validation can never fire on resolver output.
3. **Graph construction** (`IGraphBuilder`) — builds three graphs from canonical concepts and fragments, each validated before returning:
   * **Concept graph** — Concept nodes plus Claim/Definition/Example/Entity/Question item nodes; typed edges from resolved relationships, `Defines` for definitions whose term resolves, and `References` via whole-token containment of concept names/aliases in item text.
   * **Structural graph** — Book + Chunk nodes with `Contains`/`Precedes` edges in `ChunkIndex` order.
   * **Theme graph** — deduplicated Theme nodes with `Contains` edges to co-occurring concepts and `RelatedTo` between co-occurring themes.
   
   Validation rejects duplicate node/edge ids, undefined node/edge types, dangling edge references, self-references, and missing source references. Disconnected graphs are allowed.
4. **Persist** — one `PipelineRunEntity` row per build (Status = Completed, `LastCompletedStage` = KnowledgeGraphConstruction — a deliberate choice because `GraphDocument.PipelineRunId` is a required FK; pipeline orchestration may supersede this) plus three `GraphDocumentEntity` rows, each carrying NodeCount, EdgeCount and `GraphHash` — the SHA-256 of the exact JSON string that is stored, computed with the same serializer settings as the EF `JsonDocumentConverter`.

## Components

- **`IKnowledgeGraphService` / `KnowledgeGraphService`** (`src/Services/`) — stage orchestration: resolve → build → validate → persist. DI-registered singleton.
- **`IConceptResolutionService` / `ConceptResolutionService`** (`src/Services/`) — fragment concepts → `CanonicalConcept`s and resolved relationships.
- **`IGraphBuilder` / `GraphBuilder`** (`src/Services/`) — deterministic graph construction and validation.
- **`IEmbeddingSimilarity`** (`src/Services/`) — optional similarity signal; `NoOpEmbeddingSimilarity` is the default DI registration.
- **`CanonicalConcept`** (`src/Models/`) — merged concept: Id (stable hash of the normalized canonical name), Name, Aliases, Description, Confidence, OccurrenceCount, SourceChunks.
- **`GraphModels.cs`** (`src/Models/`) — `GraphNode`, `GraphEdge`, `KnowledgeGraph` ({nodes, edges, metadata}), `GraphNodeType` enum, `StableId` (deterministic id helper). Edge types reuse the existing `RelationshipType` enum from extraction — there is no second edge-type enum.
- **`GraphData`** (`src/Models/`) — the persisted document shape; refined from an open `JsonElement` placeholder to a `KnowledgeGraph` subclass. The EF column type is unchanged, so no migration was needed.

## Design Decisions

- **Determinism over flexibility**: every id (concept, node, edge) is a SHA-256-derived hash of stable inputs, and processing order is chunk order. Repeated builds over the same data produce identical `GraphHash`es — this is tested and is the basis for graph caching/comparison.
- **`GraphData : KnowledgeGraph`**: the persisted JSON document shape is exactly the graph shape; `GraphData` exists only so the EF converter keeps naming the storage contract. Graph nodes/edges are never split across relational tables ([[persistence]] rule).
- **Alias data is code, not inference**: with no alias source in the repository, the built-in seed map is the only alias knowledge. Adding aliases is a deliberate code change, keeping resolution auditable and deterministic.
- **Normalization is stage-local**: concept-name normalization is separate from `TextNormalizer` because the two serve different text classes; changing the resolver's normalization changes graph ids and hashes.

## Limitations

- Wired into the pipeline by `PipelineOrchestrator` for its display stage (see [[Features/MVP Avalonia UI]]); there is still no UI to inspect graphs — inspectability is via the persisted `GraphDocument` rows.
- Chapter/Section/Paragraph structural node types are defined but unused: the repository has no chapter/section storage yet, so the structural graph is Book + Chunk only.
- The embedding merge step is inert by default (no-op stub); a real embedding implementation must replace the registration without making embeddings mandatory.
- `References` edge matching is whole-token containment on normalized text (no substring noise, but also no stemming — plural forms do not match singular concept names).
- Theme graph lookup gap (known, accepted): `BuildThemeGraph` resolves fragment concepts without applying alias resolution, so a concept whose raw surface form is itself an alias (e.g. "AI") can lose its theme→concept `Contains` edge, unlike the Concept graph path which handles aliases. The graph remains valid either way.
- Performance is unprofiled on large books; `References` matching is O(items × concept surfaces × tokens), acceptable for MVP.

## Related

- [[knowledge-graph]] — graph shapes, node/edge types, validation rules, resolution philosophy
- [[persistence]] — `GraphDocument` contract, `GraphHash`, JSONB rules
- [[Features/Knowledge Extraction]] — upstream `ChunkKnowledge` fragments
- [[architecture]] — pipeline stages and the deterministic-first principle
- [[project]] — current implementation status