# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Novelist is a local-first AI long-form writing workstation built as a pure C# **.NET 11 + AwAUI** cross-platform self-drawn desktop app (`.awaui` declarative components, build-time Tailwind CSS v4, Skia/GPU/software rendering, and built-in F12 DevTools; zero WebView and zero Node.js runtime). It manages character state, reference corpus, writing methodology (Skills), and version history with embedded AI assistance.

Authoritative product design, module boundaries, UX SOPs, contracts, and phased execution gates live under `docs/architecture/` (start with `docs/architecture/README.md` and `docs/architecture/05-development-roadmap-and-acceptance-gates.md`).

## Commands

All `.NET` commands run from the **repository root**.

### Restore & Build

```bash
dotnet restore Novelist.slnx
dotnet build Novelist.slnx --no-restore
```

### Run Desktop App

```bash
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --devtools
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --software
```

### Test

```bash
dotnet test Novelist.slnx --no-restore -v minimal    # All unit, integration, and AwAUI.Headless UI tests
```

### Publish

```bash
bash scripts/novelist-publish.sh win-x64                # Self-contained pure .NET output -> build/bin/novelist/
VERSION=1.2.3 bash scripts/novelist-package-windows.sh  # Windows installer -> build/dist/
```

## Architecture

The UI calls strongly typed domain services directly via the in-process composition root (`DesktopAppRuntime`) and subscribes to `InProcessAppEventBus` — no WebView IPC or JSON-RPC bridge layer exists.

### Solution Layers (`src/`)

| Project | Role |
|---|---|
| `Novelist.App` | `.NET 11 + AwAUI` desktop host, `DesktopAppRuntime`, `InProcessAppEventBus`, `Styles/app.css`, and all `.awaui` views/components under `UI/` (uses conditional `AwAUI.Desktop.Windows` / `macOS` / `Linux` platform backends) |
| `Novelist.Contracts` | Cross-layer DTOs, event payloads, and single-source domain constants (`NovelistDomainConstants.cs`) |
| `Novelist.Core` | Domain service interfaces, event bus contracts, and core safety boundaries |
| `Novelist.Infrastructure` | Filesystem I/O, SQLite/sqlite-vec storage, LibGit2Sharp version history, ONNX embeddings, RAG, and unified L1/L2 corpus pipeline |
| `Novelist.Agent` | Microsoft Agent Framework tool adapters for AI assistance |

### UI Architecture (`src/Novelist.App/UI/`)

- `AppState` uses `AppSignal<T>` (reactive rendering + explicit subscription lifecycle in `OnMount`/`OnUnmount`)
- `AwAUI.Shadcn` for controls/toasts, `AwAUI.Arc` for `CodeEditor`, `DiffEditor`, and StreamMark `Markdown` + Mermaid, and `Sugiyama` + `DrawingSurface` for self-drawn relation graphs, story-arc swimlanes, and writing heatmaps
- `UI/Localization/NovelistDisplayLabels.cs` is the single source of truth for Chinese display labels (never expose raw backend enum keys)
- Three-zone shell: Books / Corpus / Settings in `ActivityBar`, 5-group book context in `SidePanel`, persisted resizable splitters in `WorkspaceView`, and unified `ConfirmDialog`

### Key Technical Dependencies

- **SQLite + sqlite-vec**: vector search for semantic retrieval; `sqlite-vec` native lib ships via NuGet
- **LibGit2Sharp**: embedded Git for version history; no system Git CLI required
- **ONNX Runtime**: local embeddings via `bge-small-zh-v1.5` int8 (`build/runtime/models/{model.onnx,vocab.txt}`) or online Embeddings API
- **MinVer**: version derived from Git tags (`vX.Y.Z`)

### Corpus-Driven Writing

L1 materialization and L2 feature observations / technique specimens / JSONL corpus packs run on one unified event-driven worker pipeline (`ReferenceMaterializationWorker` -> `ReferenceCorpusAnalysisWorker` -> `ReferenceCorpusTechniqueVectorMaintenanceLoop`), supporting global workspace corpus (`NovelId == 0`). The legacy assembly line (`NarrativePattern`, blueprint iteration, fidelity assembly, orchestration runs, insertion audits) is retired. Preserve the 1,000-item job-store micro-benchmark and the required 50K full-pipeline performance gate.

## Coding Conventions

- Keep contracts in `Novelist.Contracts`, interfaces in `Novelist.Core`, and runtime implementations in `Novelist.Infrastructure`
- Use idiomatic C# with nullable annotations and add `@key` to every `.awaui` loop (`@foreach` / `@for`)
- Do **not** add code under retired legacy directories (`goink-master/`, `app/`, `internal/`, `python-master/`, `frontend/`, or Photino/WebView layers)

## Commit Style

Concise English subjects with typed prefixes: `feat:`, `fix:`, `test:`, `docs:`, `assets:`. No emoji, no `Co-Authored-By` trailers. For UI changes, include headless snapshots or recordings.

## Security Notes

- API keys, local model paths, and user data must not enter git
- Preserve `SafePath`, approval-flow (manual approval always enforced for `delete` and prose writes), `BaselineHash` conflict checks, SSRF checks, and sandbox checks when touching file editing, web tools, or agent tool code
- Migration operations must copy-first, leave the source untouched, and write a manifest
- Runtime binaries, downloaded models, and machine-specific overrides under `build/runtime/` must stay untracked; preserve explicitly approved tracked assets such as `build/runtime/models/vocab.txt`
