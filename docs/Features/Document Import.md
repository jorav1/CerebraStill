---
type: feature
status: current
tags:
- feature
- document-import
aliases:
- PDF Import
---

# Document Import

## Overview

Document import is the first stage of the CerebraStill pipeline ([[architecture]]): it turns a PDF, Word (.docx) or OpenDocument text (.odt) file into a `Book` row plus one row of normalized text per source page, stored in the `BookPages` table ([[persistence]]). It is fully deterministic — no OCR, no chunking, no LLM processing.

Page boundaries are preserved deliberately for PDFs: gapless 1-based page numbers plus a unique `(BookId, PageNumber)` index are what make future chunks traceable back to their source pages via `ChunkEntity.StartPage`/`EndPage`. Word and OpenDocument documents have no intrinsic pages (pagination is a rendering concern), so they are imported as a single logical page — synthetic pagination was rejected because it would invent traceability the format does not provide. This traceability is mandatory for everything extracted later.

## Workflow

`IDocumentImportService.ImportAsync(projectId, documentPath)` runs:

1. **Validate** — empty or missing path returns a structured `FileNotFound` result.
2. **Hash** — SHA-256 of the file bytes, streamed (files may be large), lowercase hex. The hash is computed exactly once; the file's hash is its canonical identity, never its filename.
3. **Project check** — a missing project throws `KeyNotFoundException`, matching the existing `IBookService` convention (caller error, not an import error).
4. **Cache check** — a `Book` already stored for `(ProjectId, FileHash)` with `Status.Completed` and its source file still present is returned as-is (`FromCache`); the document is not re-parsed. A stale row (earlier failure, or source file gone) is reused and its page rows replaced.
5. **Parse** — `IDocumentParser`, dispatched by `DocumentParserRouter` on the file extension, produces a `Document` (one `DocumentPage` per source page, 1-based; Word/ODT: a single logical page). Each page also carries its detected figures (caption text, bounds — null for Office formats, sample sizes, image hash — issue: Figure Information Pipeline).
6. **Normalize** — `TextNormalizer` applies deterministic string surgery to every page.
7. **Classify empty results** — zero pages → `EmptyDocument`; every page empty → `ImageOnly` (OCR is not implemented). An unsupported file extension is rejected before any parsing happens.
8. **Persist** — book row, page rows and figure rows commit in a single explicit transaction, so a failed parse never leaves half-written state.

Every failure mode (missing, invalid, corrupted, password-protected, empty, image-only, unsupported format) returns a structured `DocumentImportResult` error; the application never crashes on a bad file.

## Components

- **`IDocumentParser` / `DocumentParserRouter`** — the parser abstraction and its dispatcher. The router is the only place a caller's file extension meets a format library, so `DocumentImportService` and every caller never names a format library; an unknown extension fails with the structured `UnsupportedFormat` before any parsing happens. Dispatch is case-insensitive (`.DOCX` behaves like `.docx`). This keeps the parsers replaceable, as the architecture requires of infrastructure ([[architecture]]).
- **`PdfPigParser`** — the only file allowed to reference `UglyToad.PdfPig`; library exceptions are mapped to `DocumentParseException` (carrying the error kind) at that boundary, so nothing below it ever names the PDF library. It also detects figures from word geometry (line clustering, vertical proximity, horizontal overlap) and exposes `ExtractFigureImage` for the optional vision enrichment — the only place that turns image XObjects into displayable bytes.
- **`DocxParser`** — the only file allowed to reference `DocumentFormat.OpenXml` (the OpenXML SDK). It walks `word/document.xml`: paragraphs, headings, table cell text (row-major), list items (markers are auto-numbering, not stored text), hyperlink text, line breaks, tabs and content controls (accepted view). Figures come from embedded image parts via DrawingML (`a:blip/@r:embed`) and legacy VML (`v:imagedata/@r:id`), each associated with its paragraph for caption proximity. Excluded (MVP, documented): headers/footers, footnotes/endnotes, comments, text boxes and `mc:Fallback` duplicates. Tracked changes follow the accept-changes view: `w:delText` is skipped, inserted runs are included. Error classification: an OLE compound-file header (encrypted `.docx` or legacy `.doc`) → `PasswordProtected`; a non-ZIP file → `InvalidDocument`; anything else → `CorruptedDocument`.
- **`OdtParser`** — home-made and BCL-only: no open-source ODF reader on NuGet was worth a dependency, and an ODT is a ZIP whose `content.xml` follows the OASIS OpenDocument spec. It parses `content.xml` with namespace-aware `XDocument` (XXE-safe by default). Blocks: `text:p`/`text:h` paragraphs, `text:span`/`text:a` runs, line breaks, tabs, `text:s` space counts, tables (including header-row and row-group wrappers), lists (nested included), sections and figures — `draw:image` hrefs resolved against the `Pictures/` ZIP entries, each associated with its paragraph for caption proximity. Excluded (MVP, documented): footnotes/endnotes, text boxes, database fields. ODF has no standard password protection — anything unreadable is corrupt, never "protected".
- **`CaptionRules` / `ImageProbe`** — the caption keyword rule shared by every parser (anchored to the line start, clamped to 300 characters) and the magic-bytes image probe (PNG/JPEG/GIF dimensions; EMF/WMF/BMP/TIFF return null — "skip, never guess"). OOXML and ODF extents are EMU/centimetre layout data, so real pixel dimensions come from the image bytes, never from the layout.
- **`TextNormalizer`** — deterministic normalization only: whitespace collapse/trim, hyphenated-break rejoining (lowercase continuation), conservative broken-line merging (no sentence punctuation + lowercase continuation), exact-match repeated header/footer stripping on a clear majority (≥3 pages), empty-page flagging. Never fuzzy, never semantic, never empties a page.
- **`DocumentImportService`** — orchestration only; owns the transaction and the cache decision.
- **`BookPages` / `BookFigures` tables** — persistence detail defined in [[persistence]].

## Design Decisions

- **Line reconstruction from word baselines (PDF).** PdfPig's `Page.Text` flattens characters into content order with no line breaks, which would silently defeat every line-based normalization rule. `PdfPigParser` therefore clusters words on their baseline Y (tolerance 0.6 × median word height) and joins words left-to-right within a line. This assumes **single-column layouts**; multi-column text would interleave.
- **Invalid vs corrupted classification (PDF).** PdfPig throws the same exception for a non-PDF file and a truncated PDF; the parser distinguishes them by checking for a `%PDF` header (no header → `InvalidDocument`, header present → `CorruptedDocument`).
- **Single logical page for Word/ODT.** Pagination is a rendering concern, not a document fact. Synthetic pagination, headless-LibreOffice pagination and section-based provenance were all rejected: they would fabricate page boundaries the format does not define. The appendix's existing "Pages unavailable" path is the future landing zone if page-aware provenance is ever needed.
- **One router, three parsers.** Extension dispatch lives in exactly one place (`DocumentParserRouter`), so the import service, the UI and the figure pipeline never branch on format. Legacy `.doc`, `.rtf` and `.odm` are out of MVP scope and fail with `UnsupportedFormat` before any library is touched.
- **Format libraries stay confined to their parsers.** PdfPig only in `PdfPigParser`, the OpenXML SDK only in `DocxParser`, `OdtParser` BCL-only. Swapping or removing a format library touches one file.
- **Import does not reuse `BookService.AddBookToProjectAsync`.** Atomicity requires book + page rows in one transaction, and that method opens its own context/transaction. Book creation is therefore duplicated logic by necessity; the file is still hashed exactly once.
- **Figure captions are detected conservatively at parse time** (issue: Figure Information Pipeline). PDF: a line qualifies only when it starts with a caption keyword (figure/fig./chart/diagram/table/exhibit/photo/illustration), sits within a small vertical gap of the image, and horizontally overlaps it. Office formats: the block immediately after the figure (caption below — the common convention) or immediately before it, when it starts with a caption keyword or carries a caption/figure style id. A wrong caption is worse than none, so "no caption" is always a valid outcome; image masks (stencil shapes) are skipped. Detected figures persist as `BookFigures` rows in the same import transaction; re-import replaces them. Image bytes are never stored — they are re-extracted on demand for the optional vision enrichment.
- **Office figure geometry is null, never invented.** Word/ODT extents are not tied to pages, so `FigureRef` bounds stay null; sample dimensions come from `ImageProbe` and stay 0 when undeterminable (vision eligibility excludes them rather than guessing). An EMF/WMF figure still persists its metadata row (inspectable) but yields no vision bytes.

## Limitations

- No OCR: image-only documents are reported, not processed.
- Header/footer stripping is exact-match only, per the "reliably detectable" requirement.
- Figure caption detection is a heuristic tuned for single-column PDF layouts; Office caption detection is adjacent-block only. Exotic layouts can mis-associate (conservative by design — see the design decisions above).
- Word/ODT MVP exclusions: headers/footers, footnotes/endnotes, comments, text boxes, database fields; Word tracked changes are read in the accept-changes view, so deleted text is not recoverable from an import.
- The cache check + insert is not concurrency-safe (no unique constraint on `(ProjectId, FileHash)`); acceptable for single-user desktop scope.
- The password-protected PDF path is covered by tests with a stub parser, not a real encrypted fixture; it relies on PdfPig's documented `PdfDocumentEncryptedException`. The Word encrypted path is covered with an OLE-header fixture — an actually encrypted package cannot be opened without its password anyway.

## Related

- [[persistence]] — `BookPages`/`BookFigures` schema, migration, and persistence rules
- [[project]] — project status
- [[architecture]] — pipeline stages and infrastructure replaceability