---
type: feature
status: current
tags:
- feature
- graph-analysis
- distillation
aliases: []
---

# Graph Analysis and Progressive Distillation

## Overview

Graph analysis and progressive distillation are the deterministic core-algorithm stage of CerebraStill ([[knowledge-graph]]): they analyze a knowledge graph and select the smallest subgraph that satisfies a requested spoken duration. No LLM is involved — distillation is selection + pruning, not rewriting, in line with the architecture's deterministic-first principle ([[architecture]]). The input graph is never mutated; removed knowledge is excluded from the active graph, not destroyed ([[persistence]]).

Two services implement the stage, both DI-registered singletons:

- `IGraphAnalysisService` / `GraphAnalysisService` — computes per-node metrics.
- `IDistillationService` / `DistillationService` — scores, selects, prunes and validates the distilled subgraph.

Every tunable lives in `DistillationSettings` (DI-registered defaults mirroring the `LlmSettings` pattern), so no magic constants appear in service code and a future settings UI can re-register the defaults without touching the services.

## Workflow

1. **Analyze** (`GraphAnalysisService.Analyze`) — deterministic per-node metrics:
   * **Degree / degree centrality** — undirected degree (every incident edge counts once per endpoint), normalized by node count − 1.
   * **Connected components** — undirected view; component ids assigned in stable id order.
   * **PageRank** — configurable damping (default 0.85) and a fixed iteration count (default 100; determinism requires a fixed count, not convergence); nodes and links iterated in ordinal id order; dead-end rank redistributed uniformly; scores normalized to sum 1.
   * **Dependency depth** — longest chain of dependency edges below a node (leaves are 0), computed by topological peeling over the configured dependency edge types (default `DependsOn`); nodes in or downstream of dependency cycles get a deterministic fallback depth of 0.
   * **Source frequency** — count of the node's `SourceReferences`.
   * **Theme membership** — count of `Contains` edges whose source is a `Theme` node.

   Edges with unknown endpoints are skipped rather than crashing; an empty graph returns an empty result.
2. **Score** — importance = weighted sum of the five signals, each divided by the graph's maximum so the configurable weights stay comparable across scales (a zero-maximum signal contributes 0). Weights: centrality, relationship (degree), source frequency, theme, dependency — all from `DistillationSettings`.
3. **Select** — the duration model is `TargetWords = TargetMinutes × WordsPerMinute` (default 120 wpm, a conservative rate for understandable non-native-speaker narration). Each node's spoken word count is estimated from its `Properties` text, with a configurable fallback (`DefaultWordsPerNode`, default 10) when properties carry no text. Protected node types (default `Definition` and `Concept`) are force-retained first and consume the budget; then the highest-scoring nodes are selected while they fit (ties broken by ordinal id). Any target duration works — there are no special cases for short outputs.
4. **Preserve dependencies** — the transitive closure of dependency-edge prerequisites of every selected node is force-added even when this exceeds the word budget: dependency preservation overrides importance ranking ([[knowledge-graph]]).
5. **Prune and validate** — edges survive only when both endpoints are selected; original node/edge objects and ids are reused. The resulting subgraph is re-validated with the existing `IGraphBuilder.Validate`, so a distilled graph is as valid as a constructed one.
6. **Return** — a `DistillationGraph`: SelectedNodes, SelectedEdges, ImportanceScores (all analyzed nodes — coverage needs them), RemovedNodes, ExcludedNodes (structured references to the removed nodes — id, node type, importance score, estimated words; same ids and ordinal order as RemovedNodes, never node copies), CoverageMetrics (retained ÷ total importance; 0 when total is 0), TargetDuration, EstimatedWordCount.

## Components

- **`IGraphAnalysisService` / `GraphAnalysisService`** (`src/Services/`) — deterministic per-node metrics (`NodeAnalysis`, `GraphAnalysisResult`).
- **`IDistillationService` / `DistillationService`** (`src/Services/`) — scoring, budget selection, dependency closure, pruning; reuses `IGraphBuilder` for validation.
- **`DistillationSettings`** (`src/Models/DistillationModels.cs`) — every tunable: signal weights, `WordsPerMinute`, PageRank damping/iterations, `DefaultWordsPerNode`, `ProtectedNodeTypes`, `DependencyEdgeTypes`.
- **`DistillationGraph` / `CoverageMetrics`** (`src/Models/DistillationModels.cs`) — JSON-serializable stage result; `DistillationGraph.ToGraphData()` maps the selected subgraph plus scores/coverage (as metadata strings, ordinal key order) to a `GraphData` document for persistence through the existing `GraphDocumentEntity` mechanism with `GraphType.Distillation` — no migration required ([[persistence]]).
- **DI registration** — `CerebraStillServiceCollectionExtensions` registers `DistillationSettings` (instance), `IGraphAnalysisService` and `IDistillationService` as singletons.

## Design Decisions

- **Selection + pruning, never rewriting**: the stage must not ask an LLM what to remove. "Merging" is limited to edge pruning and protected retention; duplicate merging already happens upstream in `GraphBuilder`.
- **Determinism is engineered**: ordinal-sorted ids for every iteration, fixed PageRank iteration count, deterministic cycle fallback, ordinal tie-breaks. Tests assert identical serialized output across runs and a byte-identical input graph before/after distillation.
- **Signals normalized by graph maximum** rather than fixed ranges, keeping the configurable weights comparable; a signal whose maximum is 0 contributes 0.
- **Prerequisite closure may exceed the budget by design** — dependency preservation is a hard constraint, not a ranking preference.
- **Word-count estimation is approximate**: it counts words across all `GraphNode.Properties` values (including short metadata), with the configurable fallback for text-less nodes.

## Limitations

- Betweenness centrality and community detection are not implemented (a `shortcut:` comment in `GraphAnalysisService` marks the upgrade path); the issue did not require them.
- The greedy skip-on-overflow selection is not strictly monotonic in budget for heterogeneous node sizes: a small budget can skip a high-scoring large node and fill with small ones. The acceptance guarantee (1 minute selects fewer nodes than 10 minutes) holds for comparable node sizes; a knapsack/DP pass would restore strict monotonicity if ever required.
- Dependency cycles resolve to fallback depth 0 rather than a meaningful depth.
- PageRank performance (fixed iterations × edges) is unprofiled on very large dense graphs; fine at book scale.
- Wired into the pipeline by `PipelineOrchestrator` (see [[Features/MVP Avalonia UI]]); end-to-end database persistence of a distilled graph has still not been exercised (the `ToGraphData()` → `Validate` path is unit-tested).

## Related

- [[knowledge-graph]] — graph model, distillation graph concept, dependency preservation rule
- [[Features/Concept Resolution and Knowledge Graph]] — upstream graph construction and validation
- [[Features/Narrative Planning and Output Generation]] — downstream consumer of `ExcludedNodes` (the "What Was Left Out" omission section)
- [[persistence]] — `GraphDocument` contract, `GraphType.Distillation`, JSONB rules
- [[architecture]] — pipeline stages, deterministic-first principle
- [[project]] — current implementation status