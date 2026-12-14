---
type: feature
status: current
tags:
- feature
- export
- file-io
aliases: []
---

# Markdown and Plain Text Export

## Overview

Generated outputs can be taken outside CerebraStill: the Save button on the control panel ([[Features/MVP Avalonia UI]]) exports the current output as Markdown (`.md`) with a YAML front matter metadata block, or as plain text (`.txt`) with a readable metadata header — straight into the selected project's folder when one is set (the deterministic default; the export never overwrites an existing file), otherwise through the native save dialog. The dedicated reading window ("Open in Window") carries the same Export button, so exporting works from there too. Copy-to-clipboard is unchanged. Export formatting is deliberately kept separate from the UI — the service is pure and I/O-free except for the final write — and needs no internet or external services, per the Offline First principle ([[architecture]]).

Metadata at the top of every export: title, author (omitted when unavailable), target duration, actual word count, estimated reading duration, estimated speaking duration, and generation date.

## Workflow

1. The user clicks **Save** (or **Export…** in the reading window). **Destination**: when the selected project has a folder set, the export writes directly into it under a collision-safe name (`{Title}.md`, then `{Title} (2).md`, …) and reports the path in the status line — no dialog, because Avalonia's save dialog cannot be pre-seeded to a directory (see Design Decisions). Otherwise the native save dialog opens with a suggested filename and `DefaultExtension = "md"`.
2. **The typed file extension decides the format**: `.txt` → plain text, anything else → Markdown. There is no format dialog (see Design Decisions).
3. `MainWindowViewModel` assembles an `ExportMetadata` record from the book title/author, the target duration, and the already-injected `IDurationCalculationService` (word count, reading/speaking estimates — the same service behind the statistics panel, [[Features/MVP Avalonia UI]]), from the tracked script-only word count of the displayed output (legacy outputs without a tracked count fall back to the full text).
4. `IExportService.Format` produces the export text:
   * **Markdown** — a hand-serialized YAML front matter block (string scalars double-quoted, `"` and `\` escaped; date as `yyyy-MM-dd` invariant) followed by the generated content **verbatim**. The pipeline always produces Markdown ([[Features/Narrative Planning and Output Generation]]), so no conversion is needed and all structure (headings, lists, emphasis, source references) is preserved.
   * **Plain text** — a labeled metadata header followed by a deterministic Markdown-strip: heading/blockquote markers removed, emphasis and code markers stripped, images and links reduced to their text, standalone horizontal rules dropped, unordered bullets normalized to `- `, ordered numbers and paragraph separation kept. The strip never throws on unbalanced or malformed markers.
5. `ExportAsync` writes the result with `File.WriteAllTextAsync` as **UTF-8 without BOM** — standard .NET file APIs, no new packages.
6. Failures (invalid path, access denied, disk errors) are caught broadly around both entry points and reported through the existing error banner (`ShowError`), mirroring the established `ImportDocumentAsync` pattern — the application never crashes on an export failure. Picker cancel is a silent return; an empty local path is reported as an error.

## Design Decisions

- **Format chosen by typed extension, not a dialog**: Avalonia's `FilePickerSaveOptions` has no `FileTypeFilter` property (confirmed at compile time), so the single Save button infers the format from the extension the user types. Both export formats are reachable through one button.
- **Project folder as the export default**: `FilePickerSaveOptions` has no directory property either (confirmed by reflection against the Avalonia assembly), so a pre-seeded dialog is impossible — the project folder is instead used as a deterministic write destination, with collision-safe naming (`{Title}.md`, `{Title} (2).md`, …) so an export never destroys a previous file. Folder-less projects keep the dialog path.
- **One export behavior, two entry points**: the Save button and the reading window's Export button run the same `ExportCurrentOutputAsync` — no drift between windows. The reading window ([[Features/MVP Avalonia UI]]) shows the output as a larger, read-only snapshot for comfortable reading; its content is the snapshot taken when the window opens.
- **Markdown export is verbatim + front matter**: since pipeline output is always Markdown, the only transformation is prepending metadata — structure preservation is free and exact.
- **Title derivation**: `"{BookTitle} — {N} Minute Distillation"` with midpoint rounding away from zero (matching `OutputGenerationService`'s whole-minute convention); falls back to `"CerebraStill Output"` when no book title exists.
- **`generated_at` is the export timestamp**, not the original pipeline-run date — the issue's "Generation date" is ambiguous and the export-time reading was chosen deliberately.
- **Word-count source**: the actual word count comes from `IDurationCalculationService` (deterministic whitespace-split count), not from a new counter — specifically the script-only count: the source-reference appendix and the "What Was Left Out" section are pipeline metadata and are never counted.
- **Estimate guard**: `Estimate` throws for non-positive target minutes, so `SaveAsync` passes `max(TargetMinutes, 1)` to the estimate while the raw `TargetMinutes` value goes into the metadata.
- **Broad exception catch in `SaveAsync`** is intentional: it guarantees no crash on any file failure, following the existing `ImportDocumentAsync` precedent.

## Components

- **`IExportService` / `ExportService`** (`src/Services/`) — stateless export service; `Format` is pure and I/O-free, `ExportAsync` performs the UTF-8 (no BOM) write. Unit-tested in `tests/CerebraStill.Tests/ExportServiceTests.cs` (Markdown/plain-text formatting, metadata and title derivation, YAML escaping, Unicode round-trip, empty/malformed content, file-failure propagation).
- **`ExportFormat` / `ExportMetadata`** (`src/Services/IExportService.cs`) — the format enum and the metadata record; all values are supplied by the caller, the service only formats them.
- **DI** — registered as a singleton in `CerebraStillServiceCollectionExtensions`, next to `IDurationCalculationService`.
- **`MainWindowViewModel`** (`src/ViewModels/`) — `SaveCommand` delegates to `ExportCurrentOutputAsync` (project-folder write or save dialog, format inference, metadata assembly, error routing); `OpenOutputWindowCommand` opens the reading window. The `SaveCommand` name and its XAML binding are unchanged.
- **`OutputWindow` / `OutputWindowViewModel`** (`src/Views/`, `src/ViewModels/`) — the dedicated reading window: a read-only text surface with Export… and Close buttons; its Export delegates to the main view model's export, and Close raises a `CloseRequested` event the window code-behind maps to `Close()` (the `SettingsWindow` pattern).

## Limitations

- Out of scope by design: PDF/DOCX export, Obsidian-specific integrations, cloud synchronization.
- The plain-text strip is heuristic: the `_word_` emphasis rule can theoretically join snake_case-like tokens (pinned by a test, cosmetic only).
- The project-folder export, the collision counter and the error-banner path are covered by headless unit tests; the picker/dialog path and the reading window were verified by code inspection only — no interactive GUI run was performed.

## Related

- [[Features/MVP Avalonia UI]] — the control panel whose Save button triggers export; owns `IDurationCalculationService` and the error banner
- [[Features/Narrative Planning and Output Generation]] — produces the Markdown output that export consumes
- [[persistence]] — generated exports live on the filesystem, not in the database
- [[architecture]] — Offline First, MVVM and infrastructure-layer principles