# Repository Guidelines

## Project Structure & Module Organization

Novelist is a pure C# **.NET 11 + AwAUI** cross-platform self-drawn desktop app (`.awaui` components, Tailwind CSS v4 compiled at build time, Skia/GPU/software rendering, and built-in F12 DevTools). The primary codebase lives under `src/`: `Novelist.App` hosts the AwAUI desktop window, in-process composition root (`DesktopAppRuntime`), `InProcessAppEventBus`, `Styles/app.css`, and all `.awaui` UI views/components under `src/Novelist.App/UI/`; `Novelist.Contracts` owns cross-layer DTOs; `Novelist.Core` owns domain interfaces and event/bridge boundaries; `Novelist.Infrastructure` owns filesystem/SQLite/Git/RAG/corpus implementations; and `Novelist.Agent` owns Microsoft Agent Framework tool adapters. Tests live under `tests/Novelist.Tests` and `tests/Novelist.IntegrationTests` (including `AwAUI.Headless` UI rendering tests).

## Build, Test, and Development Commands

- `dotnet restore Novelist.slnx`: restore all .NET 11 and AwAUI packages.
- `dotnet build Novelist.slnx --no-restore`: compile all projects, `.awaui` source generators, and Tailwind CSS stylesheets.
- `dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop`: run the .NET 11 + AwAUI desktop app.
- `dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --devtools`: run the desktop app with built-in AwAUI F12 DevTools enabled.
- `dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --software`: run the desktop app with software rendering.
- `dotnet test Novelist.slnx --no-restore -v minimal`: run all .NET unit, integration, and `AwAUI.Headless` UI tests used by CI.
- `bash scripts/novelist-publish.sh win-x64`: publish a pure .NET self-contained Windows app output to `build/bin/novelist/`.
- `VERSION=1.2.3 bash scripts/novelist-package-windows.sh`: build the Windows installer into `build/dist/`.

## Authoritative Architecture & Roadmap Docs

`docs/architecture/` is the single source of truth for current product design, module boundaries, UX workflows, data/enum contracts, AwAUI coding rules, and phased development execution (`Wave 0`–`Wave 4`). Read `docs/architecture/README.md` and `docs/architecture/05-development-roadmap-and-acceptance-gates.md` before starting feature or refactor work; do not follow retired Photino/React or assembly-line specifications from historical docs.

## Coding Style & Naming Conventions

Use idiomatic C# with nullable annotations and keep contracts in `Novelist.Contracts`, interfaces in `Novelist.Core`, and filesystem/runtime implementations in `Novelist.Infrastructure`. UI lives in `src/Novelist.App/UI/` using `.awaui` components, `AwAUI.Shadcn`, `AwAUI.Arc` (`CodeEditor`, `DiffEditor`, `Markdown` + Mermaid), `Sugiyama` + `DrawingSurface`, and semantic CSS variables in `src/Novelist.App/Styles/app.css`. Run .NET commands from the repository root.

Do not revive retired legacy implementations: do not add new code under legacy `goink-master/`, `app/`, `internal/`, `python-master/`, `frontend/`, or Photino/WebView layers. UI calls strongly typed domain services directly via `DesktopAppRuntime` and subscribes to `InProcessAppEventBus`.

## Testing Guidelines

Prefer focused unit tests in `tests/Novelist.Tests` for pure domain/contract behavior and integration tests in `tests/Novelist.IntegrationTests` for filesystem, SQLite, Git, migration, desktop runtime, and `AwAUI.Headless` UI rendering/theme/layout behavior. Add tests for storage, path safety, migrations, version history, and user-facing workflow changes.

For corpus-driven writing, follow `docs/corpus-driven-writing/development-plan.md`: keep the 1,000-item job-store micro-benchmark, use 50K as the required full scheduler/builder/worker/fake-analyzer gate, and reserve 2M for explicit non-blocking long runs. The formal 50K gate has passed; future changes must preserve it. Do not expand the retired corpus assembly-line control surface.

## Commit & Pull Request Guidelines

Recent history uses concise English subjects with typed prefixes: `feat: ...`, `fix: ...`, `test: ...`, `docs: ...`, and occasional `assets:`. Keep subjects specific; avoid emoji and `Co-Authored-By` trailers. PRs should describe behavior changes, list verification commands, link issues when available, and include headless snapshots or recordings for UI changes. Release workflow lives in `docs/releases/release-process.md`.

## Security & Configuration Tips

Keep API keys, local model paths, and user data out of git. Preserve SafePath, approval-flow, SSRF checks, migration copy-first behavior, and sandbox checks when touching file editing, web tools, or agent tool code. Runtime Git, optional ONNX Runtime/model assets, and optional sqlite-vec native libraries belong in `build/runtime/` or app data/config paths, not source folders. Existing user data migration must leave the source untouched and write a manifest.

The user usually communicates in Chinese; respond in Chinese unless they ask otherwise.
