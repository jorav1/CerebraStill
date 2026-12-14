---
type: plan
status: current
tags:
- plan
- word
- docx
- odt
- import
aliases: []
---

# Word and OpenDocument Import — Implementation Plan

CerebraStill imports PDFs only: [[Features/Document Import]] extracts words through `PdfPigParser` (PdfPig), and everything downstream — chunking, extraction, figures, the pipeline — consumes that text. Microsoft Word (`.docx`) and OpenOffice/LibreOffice Writer (`.odt`) documents cannot be imported at all today. This plan brings both formats into the same pipeline **without changing any pipeline stage**: they become additional `IPdfParser`-shaped sources of the same `Document` model.

## Goal

1. **`.docx` import** — text, tables, lists and figures from Word documents, using the official Microsoft OpenXML SDK.
2. **`.odt` import** — the same from OpenDocument text documents, using a deterministic home-made extractor (no viable open-source ODF reader exists — see investigation).
3. **One import path** — format dispatch inside the existing import service; one transaction, same cache/hash rules, same error contract, same figure persistence.
4. **Figures and vision parity** — detected figures (with captions) flow into the existing `BookFigures` → `<figures>` → vision-enrichment chain ([[Features/Document Import]], [[Features/Knowledge Extraction]]).

## Non-goals

- Legacy binary formats (`.doc`, `.odm` templates, `.rtf`) — rejected with a structured `UnsupportedFormat` error. NPOI (Apache-2.0) could read `.doc` later, but its HWPF support is incomplete; not worth it now.
- OCR of image-only documents — the `ImageOnly` outcome stays for every format.
- Rendering, pagination emulation, or layout fidelity — text and figures only, never visual output.
- Changing chunk text, `TextHash`, word budgets, prompt versions, or any existing persistence row. The PDF path must stay byte-identical.
- A new pipeline stage — Word/ODT documents ride the existing eight display stages unchanged.

## Current state (investigation findings)

**Code touchpoints (verified):**

- `IPdfParser` (`src/Services/`) has two members: `Parse` → `Document` and `ExtractFigureImage` → `FigureImage?`. `PdfPigParser` is the only file allowed to reference PdfPig; the interface contract is already format-agnostic enough to generalize.
- `PdfImportService.ImportAsync` runs: validate path → SHA-256 → `(ProjectId, FileHash)` cache check → `Parse` → `TextNormalizer.NormalizePages` → empty/image-only classification → title from filename → one transaction for `Book` + `BookPages` + `BookFigures` rows. Nothing in it is PDF-specific except the parser call and the error-kind names.
- `PdfImportErrorKind`: `FileNotFound, InvalidPdf, CorruptedPdf, PasswordProtected, EmptyPdf, ImageOnly`. `PdfParseException` carries the kind out of the parser; `ClassifyParseError` maps it.
- `Document`/`DocumentPage`/`FigureRef` (`src/Models/Document.cs`) are deliberately parser-free — but `FigureRef` bounds are **non-nullable** `double`; Word/ODT figures have no page-space bounds.
- `ChunkingService.Chunk(bookId, normalizedPageTexts, chunkSize, chunkOverlap)` splits by size into pieces with a `PageNumber`; `StartPage/EndPage` = min/max piece pages. A single long page works unchanged (one chunk set, pages 1–1).
- The output source appendix (`OutputGenerationService.LoadChunkPagesAsync` → `SourceReference.StartPage/EndPage`, nullable) already renders **"Pages unavailable"** when a chunk has no page provenance — an honest fallback exists for format-less pagination.
- `BookFigures` bounds columns are already nullable; `PageNumber` is a plain int — a single-page document needs **no migration**.
- UI: `MainWindowViewModel.ImportPdfAsync` (picker filter `["*.pdf"]`, button "Import PDF", `ShowError` fallback), DI registration in `CerebraStillServiceCollectionExtensions`, `BookEntity` comments mention "PDF import".
- `TestPdfBuilder` writes minimal PDFs byte-by-byte — the same technique extends to Office fixtures with the BCL's `System.IO.Compression` (no new test dependency).

**Library investigation (verified against nuget.org, network reachable):**

- **`.docx` — `DocumentFormat.OpenXml` 3.5.1** (latest stable): official Microsoft OOXML reader, **MIT** license (matches the project's Apache-2.0 dependency posture set by PdfPig), targets net8.0/net10.0 ✓. Reads `word/document.xml`, image parts, styles, relationships. The sane choice over a home-made OOXML walker (OOXML's quirks — relationship indirection, styles, fields — are exactly what the SDK encodes).
- **`.odt` — no viable open reader.** ODF is a ZIP containing `content.xml` (OASIS OpenDocument spec). NuGet search found only: `Independentsoft.Office.Odf` (LicenseAcceptance=true, file license — **commercial**), Aspose/GroupDocs (**commercial**), `AODLCore` (creation-focused, unclear license), `Scrubkit.OpenDocument` (an add-on for a different product). A **home-made deterministic extractor** is the honest option: ODF's text model (`text:p`, `text:h`, `text:span`, `text:a`, `text:line-break`, `text:tab`, `text:s`, tables with `table:number-columns-repeated`, lists, `draw:image` → `Pictures/…`) is simpler than OOXML, fully spec-defined, and testable — and it keeps the "no new dependency" posture for this format.
- Legacy `.doc`: NPOI (Apache-2.0) exists but its HWPF `.doc` support is incomplete — out of scope.

## Design

### 1. Parser abstraction

`IPdfParser` → **`IDocumentParser`** (same two members; `ExtractFigureImage` keeps its `(path, pageNumber, figureIndex)` contract — for Office formats `pageNumber` is always 1). Three implementations, each isolating its own world exactly like `PdfPigParser` does:

- `PdfPigParser` — unchanged (PdfPig stays confined here).
- `DocxParser` — new; the only file referencing `DocumentFormat.OpenXml`.
- `OdtParser` — new; home-made, references only BCL (`System.IO.Compression`, `System.Xml`).

The import service receives all three (DI) and dispatches on the file extension; unknown extensions return the new `UnsupportedFormat` error before any parsing. Each parser maps its library's failures to the shared typed exception (renamed `PdfParseException` → `DocumentParseException`) carrying the structured kind — callers never name a format library.

### 2. The page-model decision (the one real design question)

**Word and ODF documents have no intrinsic pages.** Pagination is a rendering concern: Word/LibreOffice compute it at display time from fonts, paper size and margins; the file stores a text flow. Options considered:

- **A. Single logical page (recommended).** The whole document is page 1. Deterministic, honest about the format, zero pipeline changes; figures land on page 1; the source appendix cites "Page 1".
- B. Synthetic pagination (split every N characters into fake pages). Rejected: the numbers would not match what the user sees in Word/LibreOffice — fabricated traceability is worse than none.
- C. Render-time pagination via headless LibreOffice. Rejected: external binary dependency, violates offline-first.
- D. Section-based provenance (cite headings/paragraph ranges instead of pages). The right long-term answer, but it touches the chunker, `ChunkEntity` page columns, the appendix and narrative planning — too large to bundle here. Note: the appendix's existing **"Pages unavailable"** path (nullable `SourceReference` pages) is the graceful landing zone if D or a "no page provenance for Office formats" variant is ever wanted; for MVP the chunker's 1–1 pages are kept.

### 3. `.docx` extraction (`DocxParser`, OpenXML SDK)

- Open read-only; walk `MainDocumentPart.Document` in document order.
- **Include**: paragraphs, headings, table cell text (row-major, cells joined), list items (plain text — list markers are auto-numbering, not stored text), hyperlink text, line breaks (`w:br`/`w:cr` → newline), tabs (`w:tab` → tab).
- **Exclude (MVP, documented)**: headers/footers (redundant — `TextNormalizer` would strip them anyway), footnotes/endnotes, text boxes/floating shapes (positionally ambiguous), comments. Tracked changes follow the **accept-changes view**: `w:delText` (deleted) is skipped, `w:ins` runs (inserted) are included naturally.
- **Figures**: drawings/pictures inside a paragraph → resolve the blip's relationship id → image part bytes + content type; dimensions probed from the bytes (see §5). Inline and anchored drawings both sit inside a paragraph, so a figure associates with that paragraph's position for caption proximity — same conservative rule as PDF (below).
- **Captions**: the PDF heuristic (line-start keyword + vertical proximity + horizontal overlap) translates to paragraphs; plus a docx bonus signal — a paragraph whose style name contains "Caption" (resolved via the styles part) is a strong caption candidate. A wrong caption is worse than none; "no caption" stays a valid outcome.

### 4. `.odt` extraction (`OdtParser`, home-made)

- Open the ZIP; parse `content.xml` (namespace-aware). Missing/invalid `content.xml` → `CorruptedDocument`; a password-protected ODT (non-standard, LibreOffice-specific) → `PasswordProtected` best-effort, else `CorruptedDocument`.
- **Include**: `text:p`, `text:h`, `text:span`, `text:a` text, `text:line-break` → newline, `text:tab` → tab, `text:s` → space (ODF's double-space element), tables (`table:table`/`table:table-row`/`table:table-cell`, honouring `table:number-columns-repeated`/`number-rows-repeated`), lists (`text:list`/`text:list-item`).
- **Exclude (MVP)**: `text:note` (footnotes/endnotes), `draw:text-box` content, comments (not in `content.xml` anyway).
- **Figures**: `draw:frame`/`draw:image` with `xlink:href` → the matching `Pictures/…` ZIP entry; associated with the enclosing paragraph for caption proximity. Same caption heuristic as docx (ODF paragraph styles named "Caption"/"Figure" are a bonus signal).

### 5. Figures and vision parity

- `FigureRef` bounds become **nullable `double?`** (PDF keeps real bounds; Office formats pass null — `BookFigureEntity` bounds are already nullable, so persistence needs no change). `FigureExtractionTests` and the PdfPig call site adjust.
- Image bytes for vision: docx → image part (PNG/JPEG/GIF kept; **EMF/WMF/BMP/TIFF skipped** — not vision-model input, same policy as exotic PDF filters, logged as skipped); odt → `Pictures/` entry (same filter).
- One shared `ImageProbe` helper (BCL only) reads native pixel dimensions from PNG (IHDR), JPEG (SOF) and GIF headers — needed by both parsers because drawing extent (EMU) is not native pixels, and the vision eligibility rule (≥ 64×64 samples) needs real dimensions. Unknown dimensions → figure skipped from vision, never guessed.
- Everything downstream — `BookFigures` rows, the `<figures>` block, `FigureDescriptionService`, the extraction-hash figure-state fingerprint — works unchanged with page 1.

### 6. Import flow, error kinds and renames

`PdfImportService` → **`DocumentImportService`** (`IDocumentImportService`): identical flow, plus extension dispatch. `PdfImportResult` → `DocumentImportResult` (shape unchanged). `PdfImportErrorKind` → `DocumentImportErrorKind`:

| old | new |
|---|---|
| `FileNotFound` | `FileNotFound` |
| `InvalidPdf` | `InvalidDocument` |
| `CorruptedPdf` | `CorruptedDocument` |
| `PasswordProtected` | `PasswordProtected` |
| `EmptyPdf` | `EmptyDocument` |
| `ImageOnly` | `ImageOnly` |
| — | `UnsupportedFormat` (new; unknown/legacy extension) |

`ImageOnly` now means "no extractable text in any supported format" (a docx/odt of pure images hits it — no OCR). Encrypted `.docx` (Agile encryption) → `PasswordProtected` via the SDK's exception. Cache/hash rules, the stale-row replacement transaction and figure-row replacement are untouched — they are already format-agnostic.

**Rename inventory (code, 15 files):** `IPdfParser.cs`→`IDocumentParser.cs`, `PdfImportService.cs`/`IPdfImportService.cs`→`DocumentImportService.cs`/`IDocumentImportService.cs`, `PdfImportResult.cs`→`DocumentImportResult.cs`, `PdfParseException.cs`→`DocumentParseException.cs`, plus consumers: `CerebraStillServiceCollectionExtensions`, `MainWindowViewModel` (`_pdfImport`→`_documentImport`), `BookEntity`/`ChunkingService`/`PdfPigParser` comments, and tests `PdfImportTests`→`DocumentImportTests`, `MainWindowViewModelTests`, `FigureExtractionTests`, `ChunkingTests`. `PdfPigParser` keeps its name (it is the PDF implementation — the name stays accurate).

### 7. UI

- Button "Import PDF" → "Import Document"; picker title likewise; filter `*.pdf;*.docx;*.odt` ("Documents").
- `ImportPdfAsync` → `ImportDocumentAsync`; error fallback text "The document could not be imported."
- Book Information already shows File/Pages — Pages reads 1 for Office documents (honest under the single-page model). No Book Information schema change; format is inferred from `SourceFile`'s extension (validated at import, hash-keyed cache — a `SourceFormat` column was considered and rejected as unnecessary).

### 8. Pipeline impact

**None.** Chunking, extraction, figures, vision enrichment, narrative, output and durations all consume persisted text/chunks/figures and are format-blind. The PDF path stays byte-identical; the only shared-code changes are the renames above and `FigureRef` bounds becoming nullable.

## Test plan

- **`TestOfficeBuilder`** (tests, BCL `System.IO.Compression` only): minimal `.docx` (`[Content_Types].xml`, `_rels/.rels`, `word/document.xml`, `word/_rels/document.xml.rels`, `word/media/image1.png`) and minimal `.odt` (`mimetype`, `META-INF/manifest.xml`, `content.xml`, `Pictures/…`) fixtures built byte-by-byte — the `TestPdfBuilder` philosophy.
- **Parser tests** (per format): text extraction (paragraphs/headings/tables/lists/breaks/tabs; docx tracked-change view), exclusions (footnotes/text boxes/headers), figure detection + caption association (incl. docx "Caption" style, far-away caption not attached), EMF/WMF skipped, determinism (identical input → identical output), corrupt ZIP → `CorruptedDocument`, encrypted docx → `PasswordProtected`, unknown extension → `UnsupportedFormat`, image-only → `ImageOnly`, empty → `EmptyDocument`.
- **Import tests**: dispatch per extension; cache hit by hash; single transaction; re-import replaces pages + figures; `PageCount == 1` for Office formats; figure rows land on page 1 with null bounds.
- **End-to-end**: import docx fixture → chunk → fake-LLM extraction sees the `<figures>` block; vision enrichment describes a caption-less figure (fake parser/LLM, as in `FigureDescriptionTests`).
- **Regression**: the whole existing PDF suite stays green unchanged (except the mechanical renames).
- **Manual (cannot automate offline)**: one real Word-exported and one real LibreOffice-exported document through the UI; ODF variants (LibreOffice/Calligra/Google Docs export) spot-checked against the home-made extractor.

## Open decisions (need your call)

1. **Page model** — single logical page (recommended, §2-A) vs. waiting for section-based provenance before shipping Office import?
2. **`.docx` library** — OpenXML SDK (recommended, MIT, official) vs. home-made OOXML walker (zero dependency, notably more work and risk)?
3. **`.odt`** — home-made extractor (recommended; no open reader exists) vs. a commercial library (Independentsoft/Aspose — license cost)?
4. **MVP text scope** — confirm excluding footnotes/endnotes, text boxes and comments (§3/§4); confirm the accept-changes view for tracked changes.
5. **Doc rename** — `Features/PDF Import.md` → `Features/Document Import.md` with wiki-link fixes in 6 files (recommended), or keep the filename and extend it in place?

Answers/Decisions:
1. single logical page
2. go with openXML SDK
3. home-made extractor
4. exlude footnotes/endnotes, text boxes and comments
5. rename the doc

One more note: if .docx or .odt contains images / illustrations etc, they should also work, just like if a .pdf contains images / illustrations

## Risks and limitations

- **"Page 1" citations.** Office-document source references will cite page 1 (single logical page). The appendix's "Pages unavailable" path exists if provenance-less citations are preferred later.
- **OOXML long tail.** Fields, content controls, complex tables and text boxes are excluded or simplified; exotic documents may lose some content. The SDK makes the common 95% reliable; the exclusions are documented, not silent.
- **Home-made ODF extractor.** Correctness across LibreOffice/Calligra/Google Docs/Word-export variants is the main risk; mitigated by a conservative spec-driven walk, fixture tests, and the manual real-file check above.
- **EMF/WMF figures** (common in Word) are invisible to vision — skipped and logged, same as exotic PDF filters.
- **New dependency** `DocumentFormat.OpenXml` (MIT, a few MB) — restore required on first build; runtime stays fully offline.
- **Very large documents** become one big page text; the chunker already handles size-based splitting, memory is linear — acceptable for desktop scope.

## Documentation sync (on implementation)

Update [[Features/Document Import]] (rename or extend — open decision 5), [[persistence]] (BookFigures nullable-bounds note, `UnsupportedFormat`), [[Features/MVP Avalonia UI]] (button/picker), [[Components/Local LLM Service]] (nothing — wire format unchanged), and this index. No new feature notes before the code exists — this plan note is the only new document. Once implemented, this plan note can be deleted — the feature notes carry the knowledge (the convention the implemented figure-pipeline plan followed).

## Related

- [[Features/Document Import]] — the format being generalized
- [[Features/Semantic Chunking]] — consumes the single-page text unchanged
- [[Features/Knowledge Extraction]] — `<figures>` block works for Office figures too
- [[persistence]] — `BookFigures`/`BookPages` contracts (no migration needed)
- [[architecture]] — parser-isolation and DI rules this plan follows
## Implementation status

**Implemented 2026-12-14.** The plan executed as written; open decision 5 resolved as recommended — the feature note was renamed and extended into [[Features/Document Import]] covering all three formats.

- `DocxParser` (OpenXML SDK 3.5.1, confined to that file) and `OdtParser` (home-made, BCL-only) implement `IDocumentParser`; `DocumentParserRouter` dispatches on file extension (case-insensitive, `UnsupportedFormat` for anything else). The import surface was renamed to format-neutral names: `IDocumentImportService`/`DocumentImportService`, `DocumentImportResult`, `DocumentParseException`, `DocumentImportErrorKind` (+ `UnsupportedFormat`).
- Shared `CaptionRules` (keyword rule + clamp) and `ImageProbe` (magic-bytes dimensions; EMF/WMF/BMP/TIFF → no vision bytes). `FigureRef` bounds are nullable for Office figures — `BookFigures` columns were already nullable, no migration.
- UI: "Import Document" button; picker accepts `.pdf`, `.docx`, `.odt`.
- Tests: 394/394 pass (+51). Fixtures are generated in-test by `TestOfficeBuilder`/`TestImageBytes` (valid minimal OOXML/ODF packages, BCL only) — no external files.
- Documentation sync done: [[Features/Document Import]] (renamed + extended), [[persistence]] (ticket bullets, nullable-bounds note, immutable-source wording), [[Features/MVP Avalonia UI]], [[architecture]], [[Features/Semantic Chunking]], [[Features/Knowledge Extraction]], [[project]], [[index]].
- Outstanding manual check: real Word/LibreOffice/Google-Docs-export files. The home-made ODT extractor's correctness across export variants is this plan's main risk; fixtures cannot fully retire it.

Per the convention stated above, this plan note can now be deleted — [[Features/Document Import]] and [[persistence]] carry the knowledge.