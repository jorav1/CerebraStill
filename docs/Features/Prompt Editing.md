---
type: feature
status: current
tags:
- feature
- prompts
- llm
aliases: []
---

# Prompt Editing

## Overview

The three LLM-powered pipeline stages — knowledge extraction ([[Features/Knowledge Extraction]]), narrative planning and output generation ([[Features/Narrative Planning and Output Generation]]) — each send a built-in system prompt that encodes the extraction rules, JSON schema, and style guidance. Prompt editing lets the user replace those system prompts without touching the code: a **Prompts** button in the main window header opens a dialog with one tab per stage, an editable copy of the effective system prompt, a reset-to-default button, and an "edited" marker on tabs whose text differs from the built-in default.

Only the **system prompts** are editable. The user-role messages are data-driven templates built from pipeline artifacts (the chunk text, the distilled node list, the narrative plan + word budget); their structure is part of the stage contract and stays fixed.

## Why overrides, not edits to the template classes

The built-in prompts remain the source of truth defaults, shipped with the app. User text lives separately as JSON overrides in `<workspace>/prompts.json` ([[persistence]] — next to the database), so an app update can improve the defaults without silently discarding user edits, and a missing or corrupt override file can never break startup (defaults apply, failure is logged).

`IPromptStore`/`PromptStore` is a DI singleton loaded at startup (fire-and-forget, like the LLM server settings). Saving mutates the live singleton, so the next pipeline run picks edits up without a restart. A stage whose text equals the built-in default — or is blank — is treated as "not overridden" and nothing is persisted for it.

## Why edits must invalidate the pipeline resume

The pipeline resumes a stage only when the stage's input hash matches a previous completed row ([[Features/Complete MVP Pipeline]]). Those hashes originally embedded only the static `PromptVersion` constants, so a user edit would have changed nothing: every affected stage would resume and the edit would be silently ignored. Two mechanisms make edits real:

1. **Stage hashes embed the effective prompt text.** The extraction, narrative-planning and output-generation hashes now include the system prompt that will actually be sent. Editing a prompt changes those stages' identity, so they re-run. Downstream stages chain off artifact *content* hashes, so they re-run only when the new prompt actually produces different knowledge — an edit that changes nothing expensive is not re-paid for.
2. **Extraction rows track their prompt revision.** `ChunkKnowledge` rows carry the effective prompt version (the template version, plus a `-user-edit` marker when an override is in effect). A chunk is skipped only when its row matches the current revision; rows from any other revision — including pre-feature rows with a null version, which count as the built-in default — are **re-extracted in place** (the unique `ChunkId` index forbids duplicates). Without this, already-extracted chunks would skip the new prompt entirely.

The version string written into rows, `Prompt` records and narrative metadata keeps every artifact traceable to the prompt revision that produced it.

## Workflow

1. The user opens **Prompts**, edits one or more tabs, and saves (Cancel discards — the dialog edits copies, the same pattern as the LLM server settings dialog).
2. `PromptsViewModel` maps each tab's text to an override; the store replaces the full override set and persists `prompts.json`.
3. The next pipeline run computes stage hashes with the new texts: affected stages re-run, extraction re-extracts rows from stale revisions in place, and the per-run log ([[persistence]]) records what happened.

## Boundaries

- No versioning or history of user edits — the file holds the current override set only.
- No per-project prompts; overrides are workspace-wide, like the LLM server settings.
- The user-prompt templates are deliberately not editable (see above).