# ARCHITECTURE.md

Version: 0.1.0

---

# CerebraStill Architecture

## Purpose

CerebraStill is an offline-first desktop application that transforms long-form written content into progressively distilled knowledge.

CerebraStill is **not** a document summarizer.

It is a deterministic knowledge processing pipeline that reconstructs concise, coherent narratives from structured knowledge extracted from source material.

Every architectural decision should reinforce this philosophy.

---

# Vision

Traditional summarizers perform:

```text
Book
    ↓
LLM
    ↓
Summary
```

CerebraStill performs:

```text
Book
    ↓
Parsing
    ↓
Semantic Chunking
    ↓
Knowledge Extraction
    ↓
Knowledge Graph
    ↓
Progressive Distillation
    ↓
Narrative Planning
    ↓
Output Generation
```

The generated script is the final product of a series of explicit, inspectable transformations—not a direct LLM response.

---

# Core Principles

## Offline First

The application must function without Internet connectivity.

Local LLMs are the primary deployment target.

Cloud providers should be optional.

---

## Deterministic

Wherever practical, deterministic algorithms should be preferred over LLM reasoning.

Examples:

* Graph construction
* Graph traversal
* Duplicate detection
* Ranking
* Scoring
* Dependency analysis

should all be implemented in code.

---

## AI-Assisted, Not AI-Driven

Artificial Intelligence is responsible for semantic understanding.

Software is responsible for logic.

The LLM identifies meaning.

The application decides what to do with that meaning.

---

## Modular

Every subsystem has one responsibility.

Subsystems communicate through well-defined contracts.

Dependencies flow in one direction only.

---

## Inspectable

Every intermediate artifact should be available for inspection.

Users should be able to inspect:

* Parsed document
* Semantic chunks
* Knowledge extraction
* Concept graph
* Theme graph
* Distillation graph
* Narrative graph
* Final script

Nothing should be hidden behind opaque processing.

---

## Extensible

The architecture must support future expansion without redesign.

Future inputs:

* EPUB
* DOCX
* Markdown
* HTML
* Websites

Future outputs:

* Study guides
* Flashcards
* Podcasts
* Presentations
* Interactive learning material

---

# Architectural Layers

```text
Presentation

↓

Application

↓

Domain

↓

Infrastructure
```

Dependencies always point downward.

Never upward.

---

# Presentation Layer

Responsible for:

* Avalonia UI
* User interaction
* Progress
* Visualization
* Commands
* Dialogs

The UI must never contain business logic.

Code-behind should remain minimal.

---

# Application Layer

Coordinates workflows.

Responsibilities:

* Pipeline orchestration
* Progress reporting
* Cancellation
* Logging
* Validation
* Error recovery

The Application layer does not understand document-format internals or graph algorithms.

---

# Domain Layer

Represents business concepts.

Examples:

* Book
* Chapter
* Chunk
* Concept
* Relationship
* Theme
* Knowledge Graph
* Narrative

The Domain layer contains no persistence or UI code.

---

# Infrastructure Layer

Responsible for technical implementation.

Examples:

* SQLite
* EF Core
* Document parsing (PDF, Word, OpenDocument)
* Local LLM communication
* Embeddings
* File I/O
* Serialization

Infrastructure must remain replaceable.

---

# Folder Structure

```text
CerebraStill/

├── src/
│   ├── Models/
│   ├── ViewModels/
│   ├── Views/
│   ├── Services/
│   │   ├── Common/            # shared static helpers (Hashing, TextStatistics)
│   │   ├── Llm/               # LLM client, settings, JSON repair, retries
│   │   ├── Parsing/           # PDF/DOCX/ODT parsers, import, text normalization
│   │   ├── Chunking/
│   │   ├── Knowledge/         # extraction, concept resolution, graph build/analysis
│   │   ├── Distillation/      # distillation + narrative planning
│   │   ├── Output/            # generation, history, duration statistics
│   │   ├── Export/
│   │   ├── Figures/           # figure description
│   │   ├── Project/           # book, project, prompt store, database
│   │   ├── Pipeline/          # orchestrator + run logging
│   │   └── <Area>/Abstractions/  # one subfolder per area holding that area's interfaces
│   └── Data/
│
├── docs/
│
├── .obsidian/
│
└── .pi/
    └── agent/
        └── skills/
```

The folder structure intentionally remains simple during early development.

Additional layers may be introduced only when justified.

---

# Processing Pipeline

```text
Import Document
    ↓
Parse Document
    ↓
Normalize Text
    ↓
Semantic Chunking
    ↓
Knowledge Extraction
    ↓
Concept Resolution
    ↓
Knowledge Graph Construction
    ↓
Graph Analysis
    ↓
Progressive Distillation
    ↓
Narrative Planning
    ↓
Output Generation
```

Each stage has:

* Defined inputs
* Defined outputs
* Logging
* Progress reporting
* Cancellation support

Stages should not modify previous outputs.

---

# Pipeline Responsibilities

## Import

Reads source documents.

Produces a Book model.

---

## Parse

Extracts structured text.

Produces paragraphs and sections.

No AI.

---

## Normalize

Removes formatting artifacts.

Normalizes whitespace.

Detects language.

No AI.

---

## Semantic Chunking

Splits content into semantically meaningful chunks.

Prefer semantic boundaries over fixed token counts.

Chunking should remain deterministic.

---

## Knowledge Extraction

First LLM stage.

Produces structured JSON only.

Extract:

* Concepts
* Definitions
* Claims
* Examples
* Relationships
* Themes
* Entities
* Questions

Never generate summaries at this stage.

---

## Concept Resolution

Merge duplicate concepts.

Resolve aliases.

Apply embedding similarity (optional — never mandatory; a no-op stub is the default). Implemented in [[Features/Concept Resolution and Knowledge Graph]].

No LLM.

---

## Knowledge Graph Construction

Build deterministic graph structures.

No LLM.

---

## Graph Analysis

Calculate:

* Degree / connectivity
* PageRank importance
* Dependency depth
* Source frequency and theme membership

Betweenness centrality and community detection are deferred.

No LLM.
---

## Progressive Distillation

Remove redundant knowledge while preserving:

* Meaning
* Context
* Narrative continuity

Entirely deterministic.
Implemented as selection + pruning against a spoken-word budget; see [[Features/Graph Analysis and Progressive Distillation]].

---

## Narrative Planning

Second LLM stage.

Transform distilled knowledge into an explanation order suitable for human learning.

Produces a narrative graph.
Implemented as `INarrativePlanningService`; the LLM-ordered plan is deterministically validated before acceptance. See [[Features/Narrative Planning and Output Generation]].

---

## Output Generation
Generate user-facing artifacts.
The MVP generates Markdown and Plain text; unsupported formats (e.g. HTML) are rejected before any LLM call. Implemented as `IOutputGenerationService`; see [[Features/Narrative Planning and Output Generation]].
Examples:
* Markdown
* Plain text
* HTML (future)

Future exporters may build upon the same narrative graph.
---

# Knowledge Graphs

CerebraStill intentionally uses multiple graph types.

## Structural Graph

Represents document hierarchy.

Book

→ Chapter

→ Section

→ Paragraph

---

## Concept Graph

Represents extracted knowledge.

Nodes:

* Concepts
* Definitions
* Claims
* Examples

Edges:

* DependsOn
* Supports
* Causes
* Contradicts
* Illustrates

---

## Theme Graph

Groups concepts into broader ideas.

---

## Distillation Graph

Represents compressed knowledge after pruning.

Contains importance scores.

---

## Narrative Graph

Represents explanation order.

Optimized for communication rather than analysis.

---

# Artificial Intelligence

LLMs are used only where semantic understanding is required.

Allowed:

* Concept extraction
* Relationship extraction
* Theme discovery
* Narrative planning

Forbidden:

* Graph traversal
* Graph algorithms
* Duplicate resolution
* Dependency analysis
* Ranking
* Pruning

These belong in deterministic code.

---

# Persistence

Persistence is defined in `CEREBRASTILL_PERSISTENCE.md`.

General rules:

* Stable data → relational tables.
* Evolving knowledge → JSONB.
* Generated exports → filesystem.
* Original documents → filesystem.

---

# Error Recovery

Every pipeline stage is checkpointed.

Failures should restart from the last successful stage whenever possible.

Never repeat expensive work unnecessarily.

---

# Logging

Every stage should log:

* Start
* Completion
* Duration
* Warnings
* Errors

Logs should support debugging and benchmarking.

---

# Performance

Large books should never be loaded entirely into memory unless necessary.

Prefer streaming.

Prefer asynchronous APIs.

Prefer incremental processing.

Cache expensive computations using content hashes.

---

# Dependency Injection

All services must be registered through Microsoft's dependency injection container.

Never instantiate services directly inside other services.

Depend on interfaces rather than concrete implementations.

---

# Asynchronous Programming

Long-running operations must:

* Return `Task`
* Accept `CancellationToken`
* Report progress when appropriate

Blocking UI threads is prohibited.

---

# Testing Philosophy

Business logic should be independently testable.

Graph algorithms should be deterministic.

Pipeline stages should be testable in isolation.

LLM interactions should be mockable.

---

# Extensibility

Future additions should integrate without redesigning the architecture.

Potential future modules include:

* OCR
* Translation
* Citation extraction
* Fact verification
* Graph visualization
* Audio generation
* Multi-document knowledge fusion

---

# Rules for Contributors

When implementing features:

1. Preserve the pipeline architecture.
2. Prefer deterministic algorithms over LLM reasoning.
3. Keep business logic outside the UI.
4. Communicate through interfaces.
5. Avoid unnecessary dependencies.
6. Store intermediate knowledge explicitly.
7. Build reusable services.
8. Keep components loosely coupled.
9. Optimize for maintainability over cleverness.
10. If a feature violates these principles, revisit the design before implementation.

---

# Guiding Philosophy

CerebraStill is fundamentally a **knowledge compiler**.

Source documents are transformed through deterministic stages into increasingly abstract representations of knowledge.

The objective is not simply to make books shorter.

The objective is to preserve the ideas that matter while removing everything that does not contribute to understanding.

Every subsystem, algorithm, and architectural decision should support that goal.

