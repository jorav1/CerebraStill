# CerebraStill

**CerebraStill** is an offline-first desktop app that turns books into condensed, high-quality
knowledge. Import a PDF, Word or OpenDocument document, and CerebraStill parses it, extracts
structured knowledge with a local LLM, builds and distills knowledge graphs, and writes a
coherent script at a reading length you choose
— for example a 5-minute read of a 300-page book.

It is deliberately *not* a summarizer. The book is first understood as knowledge — concepts,
definitions, claims, relationships, themes — and natural language is only reconstructed at the
very end, from the distilled graph. Every intermediate stage is deterministic, inspectable, and
stored in a local SQLite database.

## How it works

A run moves through eight deterministic stages:

```
Document
 ↓
1. Document Parsing          extract and normalize the page text
 ↓
2. Semantic Chunking         split the text into meaningful, page-traceable chunks
 ↓
3. Knowledge Extraction      the LLM extracts typed knowledge per chunk
 ↓
4. Graph Construction        deterministic merge into structural / concept / theme graphs
 ↓
5. Graph Analysis            score the importance of every node
 ↓
6. Progressive Distillation  prune the graph down to your target duration
 ↓
7. Narrative Planning        order the distilled knowledge into steps
 ↓
8. Output Generation         write the script to a word budget (Markdown or plain text)
```

The LLM only extracts evidence; merging, scoring, pruning and planning constraints are handled by
deterministic code. See [docs/architecture.md](docs/architecture.md) for the full picture.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A local LLM server that speaks the OpenAI chat completions API — LM Studio, a llama.cpp
  server, Ollama's OpenAI-compatible endpoint, and similar. CerebraStill never talks to cloud
  services; the server you configure is the only network endpoint it uses.
- Linux, Windows or macOS.

## Quick start

1. **Start your LLM server** and note its URL (for example `http://localhost:1234/v1`) and the
   name of the loaded model.
2. **Run the app** from the repository root:

   ```bash
   dotnet run --project src/CerebraStill.csproj
   ```

3. **Configure the connection** — click **Settings** in the header, fill in Endpoint, Model and
   the remaining fields (see [Settings](#settings) below), then save. Settings persist in the
   workspace and are reloaded on the next start.
4. **Open a project folder** — in the sidebar click **Open Project Folder…** and pick any folder.
   The project is created and named after the folder automatically, and the folder is remembered
   as the project's location. (Use **Create** only for a project without a folder.)
5. **Import a document** — select the project, click **Import Document** (the file picker opens
   inside the project folder and accepts PDF, Word (.docx) and OpenDocument (.odt) files) and
   choose a book.
6. **Process the book** — select the imported book, choose a target duration (2 / 5 / 10 / 20
   minute presets, or Custom) and optionally type focus instructions ("what should this
   distillation emphasize?"), then click **Start Processing**.
7. **Watch the run** — per-stage progress with elapsed time appears in the main pane. Failures are
   reported per stage with a Retry button, and every run writes a log file to the workspace's
   `logs/` folder.
8. **Use the output** — the generated script supports Copy, Save, Export (`.md` or `.txt`) and
   Regenerate. Every generated version is kept in the book's Saved Outputs history.

## Building the desktop app

All builds are `dotnet publish` with `--self-contained true` — end users need no .NET installation. Run the commands from the repo root; cross-publishing works from any OS (verified: win-x64 and osx-arm64 published from Linux). Output goes to `dist/`, which is gitignored.

### Linux — AppImage

```bash
# 1. Publish
dotnet publish src/CerebraStill.csproj -c Release -r linux-x64 --self-contained true -o /tmp/cs-publish

# 2. Assemble the AppDir
APPDIR=/tmp/CerebraStill.AppDir
rm -rf "$APPDIR" && mkdir -p "$APPDIR/usr/bin"
cp -r /tmp/cs-publish/. "$APPDIR/usr/bin/"
cp src/Assets/CerebraStill_icon_256.png "$APPDIR/CerebraStill.png"

cat > "$APPDIR/CerebraStill.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=CerebraStill
Comment=Offline-first book-to-knowledge pipeline
Exec=CerebraStill
Icon=CerebraStill
Terminal=false
Categories=Office;
EOF

cat > "$APPDIR/AppRun" <<'EOF'
#!/bin/sh
SELF=$(readlink -f "$0")
HERE=${SELF%/*}
exec "${HERE}/usr/bin/CerebraStill" "$@"
EOF
chmod +x "$APPDIR/AppRun"
chmod -R a+rX "$APPDIR"    # AppImages run for other users too — fix file modes

# 3. Package (appimagetool is a one-time download)
curl -fsSL -o /tmp/appimagetool https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage
chmod +x /tmp/appimagetool
mkdir -p dist
ARCH=x86_64 /tmp/appimagetool "$APPDIR" dist/CerebraStill-x86_64.AppImage
```

Result: `dist/CerebraStill-x86_64.AppImage` (~61 MB). Running it needs FUSE (`/dev/fuse` + the user in the `fuse` group); without FUSE, launch with `--appimage-extract-and-run`.

### Windows — .exe

```powershell
dotnet publish src/CerebraStill.csproj -c Release -r win-x64 --self-contained true -o dist\publish-win
```

Result: `dist\publish-win\CerebraStill.exe` — zip the folder to distribute. The project already carries the application icon (`Assets/CerebraStill_icon.ico`) and manifest, so the exe is branded out of the box. An installer (Inno Setup / MSIX / Squirrel) is not automated — the portable exe is the build artifact.

### macOS

```bash
# Apple Silicon
dotnet publish src/CerebraStill.csproj -c Release -r osx-arm64 --self-contained true -o dist/publish-mac-arm64

# Intel
dotnet publish src/CerebraStill.csproj -c Release -r osx-x64 --self-contained true -o dist/publish-mac-x64
```

Result: a self-contained `CerebraStill` Mach-O binary per architecture — runnable directly from a terminal. A Finder-integrated `.app` bundle / `.dmg` is not automated; to wrap it, place the binary at `CerebraStill.app/Contents/MacOS/CerebraStill` inside a bundle with an `Info.plist`. Unsigned binaries trigger Gatekeeper on first run (`xattr -dr com.apple.quarantine CerebraStill` or right-click → Open).

## Settings

The **Settings** dialog configures the LLM connection. Values are stored in `llm-settings.json`
in the workspace (see below).

| Field | Meaning | Default |
| --- | --- | --- |
| Endpoint | Base URL of your OpenAI-compatible server, no trailing slash | `http://localhost:1234/v1` (LM Studio) |
| API key | Optional bearer token; local servers usually ignore it | none |
| Model | Model identifier the server should use | `local-model` |
| Temperature | Sampling temperature; low values keep extraction deterministic | `0.2` |
| Max tokens | Maximum completion tokens requested per call | `2048` |
| Timeout | Per-request timeout, in seconds | `120` |
| Reading words/min | Words per minute used to estimate the output's reading duration | `200` |
| Speaking words/min | Words per minute used to estimate the output's speaking duration | `130` |

Tuning tips:

- **Output ends abruptly / "response ended early"** — the model hit the token limit; raise
  *Max tokens*.
- **Request timed out** — slow local models often need several minutes; raise *Timeout*.
- **Reading / speaking speed** only affects the duration estimates shown after a run — the app
  divides the output's word count by these speeds to estimate how long reading or speaking it aloud
  takes (the speaking estimate also feeds the "Actual" and "Difference" rows of the statistics
  panel). They never change the generated text: its length is set by the target duration, which
  the pipeline budgets at about 120 words per minute.

## Prompts (optional)

The **Prompts** dialog lets you edit the exact instructions sent to the LLM for the three LLM
stages: knowledge extraction, narrative planning and output generation. Edits are stored in
`prompts.json` and change the identity of the affected stages, so those stages re-run on the next
processing of a book. The built-in prompts are a reasonable starting point for most models.

## Where your data lives

On first run the app creates a workspace folder:

- Linux: `~/.config/CerebraStill/`
- Windows: `%AppData%\CerebraStill\`

| File | Contents |
| --- | --- |
| `cerebrastill.db` | SQLite database: projects, books, chunks, knowledge, graphs and outputs. Migrations run automatically at startup. |
| `llm-settings.json` | Your LLM settings. |
| `prompts.json` | Your prompt edits. |
| `logs/run-*.txt` | One log file per pipeline run (progress, stage timings, repairs and failures). |

Everything stays on your machine. Deleting the workspace folder resets the app to a clean state.

## Troubleshooting

- **"LLM returned invalid structured output"** — the model's reply was not valid JSON. The app
  retries and repairs responses automatically; if it persists, check the run log in `logs/`, try a
  stronger model, or lower the temperature.
- **"Request timed out"** — raise *Timeout* in Settings.
- **Stages re-ran although you did not change the book** — expected after a prompt edit: the edit
  changes the stage identity, so affected stages run again.

## Documentation

The [docs/](docs/index.md) folder is the project knowledge base: architecture, persistence, the
knowledge-graph model, and one page per feature (document import, semantic chunking, knowledge
extraction, concept resolution and graphs, graph analysis and distillation, narrative planning and
output generation, the UI, export, saved output versions, and prompt editing).
[docs/project.md](docs/project.md) tracks what is implemented.

## Third-party components

CerebraStill is built on the open-source packages below. Licenses are as declared by each package; this section is the attribution record for redistribution — keep it when you fork or repackage the app.

| Package | Role | License |
| --- | --- | --- |
| [Avalonia](https://avaloniaui.net) 12.0.3 (Desktop, Themes.Fluent) | cross-platform UI | MIT |
| [Avalonia.Fonts.Inter](https://github.com/AvaloniaUI/Avalonia.Fonts.Inter) 12.0.3 | Inter UI font | MIT (package); the bundled Inter typeface is [SIL OFL 1.1](https://openfontlicense.org/) |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) 8.4.1 | MVVM source generators | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) 0.1.15 | PDF text and image extraction | Apache-2.0 |
| [DocumentFormat.OpenXml](https://github.com/dotnet/Open-XML-SDK) 3.5.1 | Word (.docx) parsing | MIT |
| [Entity Framework Core](https://learn.microsoft.com/ef/core/) 10.0.10 (+ Sqlite, Design) | persistence and migrations | MIT |
| [Microsoft.Extensions.\*](https://github.com/dotnet/runtime) 10.0.10 | dependency injection, HTTP client, memory cache | MIT |
| [System.Security.Cryptography.Xml](https://github.com/dotnet/runtime) 10.0.15 | XML-DSig signing primitives | MIT |
| [SQLitePCLRaw.lib.e_sqlite3](https://github.com/ericsink/SQLitePCL.raw) 2.1.12 | native SQLite library | Apache-2.0; the bundled SQLite amalgamation is [public domain](https://www.sqlite.org/copyright.html) |
| [xUnit](https://xunit.net/) 3.2.2 (+ runner, Microsoft.NET.Test.Sdk 18.0.0) | tests only — never shipped | Apache-2.0 / MIT |

`AvaloniaUI.DiagnosticsSupport` 2.2.1 is development-only (Debug builds; excluded from Release publishes) and declares no license — AvaloniaUI project tooling.

OpenDocument (.odt) import is home-made on the base class library (ZIP + XML) and adds no third-party dependency.

## License

CerebraStill is free software: you can redistribute it and/or modify it under the terms of the GNU Affero General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. See [LICENSE](LICENSE) for the full text.

Copyright (C) 2026 Joonas Ravila
