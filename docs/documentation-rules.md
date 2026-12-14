# Documentation Rules

This vault is the project's long-term knowledge base.

Its purpose is to explain **why**, not only *what*.

---

# General Principles

Always:

* Explain *why*, not only *what*.
* Prefer updating existing notes over creating duplicates.
* Keep documents focused on a single topic.
* Link related concepts.
* Keep documentation synchronized with the codebase.

Avoid:

* Copying large code snippets.
* Duplicating information.
* Large "everything" documents.
* Describing implementation details obvious from the code.

---

# Folder Structure

Place notes only in existing folders.

Typical folders:


"Architecture",
"Features",
"Components",
"Workflows",
"Decisions",
"Memory",
"UI",
"Assets",
"Archive",

---# Naming

Use human-readable names.

Good:

* Workflow Service
* Project Loading
* Git Integration

Avoid using class names unless the document specifically describes that class.

---# Internal Links

Always use Obsidian wiki links. Always check that all .md files are listed in Index.md

Correct:

```text
[[Architecture/Workflow Service]]
[[Components/Git Service]]
[[Patterns/MVVM]]
```

Never use Markdown links or filesystem paths.

Every page should contain several meaningful links to related pages.

---# Frontmatter

Every page begins with YAML.

```yaml
---
type: architecture
status: current
tags:
- architecture
aliases: []
---
```

Common types:

* architecture
* component
* feature
* workflow
* decision
* pattern
* apiEntity
* domain
* memory

---# Standard Structure

Use appropriate headings depending on the document.

Architecture:

* Purpose
* Responsibilities
* Dependencies
* Important Classes
* Limitations
* Related

Component:

* Purpose
* Responsibilities
* Dependencies
* Public Interfaces
* Related

Feature:

* Overview
* Workflow
* Components
* Limitations
* Related

Decision:

* Context
* Problem
* Decision
* Consequences
* Related

Memory:

* Summary
* Context
* Resolution
* Lessons Learned
* Related

---# Relationships

Treat the vault as a knowledge graph.

Every note should connect to related:

* Architecture
* Components
* Features
* Decisions
* Workflows
* Memory

Avoid orphan pages.

---# AI Responsibilities

When code changes:

* Update affected documentation.
* Record important architectural decisions.
* Document significant lessons learned.
* Add links between related pages.
* Prefer modifying existing notes over creating new ones.

Documentation is considered complete when another developer can understand the concept without reading the implementation first.