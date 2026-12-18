**English** | [中文](README.md)

<div align="center">

![Today's Verse](https://v2.jinrishici.com/one.svg?font-size=20&spacing=2&color=Chocolate)
</div>

<p align="center">
  <img src="assets/logo-dark.svg#gh-dark-mode-only" alt="Novelist" />
  <img src="assets/logo-light.svg#gh-light-mode-only" alt="Novelist" />
</p>

<h1 align="center">Novelist</h1>
<p align="center">
  A local-first AI workbench for long fiction: manage character state, references, writing methods, and version history, then add narrative point of view before generation.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-11.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 11" />
  <img src="https://img.shields.io/badge/AwAUI-Pure_C%23_UI-2E7D32?style=for-the-badge" alt="AwAUI" />
  <img src="https://img.shields.io/badge/SQLite-3-003B57?style=for-the-badge&logo=sqlite&logoColor=white" alt="SQLite" />
  <br />
  <img src="https://img.shields.io/badge/Tailwind_CSS-v4_(AwAUI)-06B6D4?style=for-the-badge&logo=tailwindcss&logoColor=white" alt="Tailwind 4" />
  <img src="https://img.shields.io/badge/Agent_Framework-Microsoft-5E5CE6?style=for-the-badge" alt="Microsoft Agent Framework" />
  <img src="https://img.shields.io/badge/license-MIT-716B94?style=for-the-badge&logo=opensourceinitiative&logoColor=white" alt="MIT" />
</p>

---

Novelist is built for long-form fiction. Fiction depends on emotional resonance, and current AI is not reliable at controlling emotional progression, expressive restraint, or a character's inner reaction. Raw generation often slips out of the character's inner view and starts explaining the plot. If the character's emotion, misunderstanding, blind spots, and bodily reactions are not prepared first, the model easily falls into explanatory sentences, screenplay-like action, and parenthetical notes.

Novelist keeps character state, reference corpus, Skills, RAG, and Git in one local-first workspace. Before generation, it organizes narrative point of view and constraints. After generation, coverage signals, diffs, and save boundaries keep final manuscript writes under author control.

It does not treat AI as the independent author. Story direction, character relationships, themes, and key plot decisions stay author-defined. AI mainly expands, continues, rewrites, and refines with corpus guidance, turning author intent and approved reference corpus into confirmable candidates.

## Design Rationale

<table>
  <thead>
    <tr>
      <th width="24%">Issue</th>
      <th width="76%">Approach</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><strong>The author sets the core</strong></td>
      <td>Story direction, character relationships, themes, and key plot decisions are set by the author first. AI expands, continues, rewrites, and refines with corpus guidance within those boundaries.</td>
    </tr>
    <tr>
      <td><strong>Weak emotional control</strong></td>
      <td>Fiction depends on emotional resonance. AI can describe emotion, but it is less reliable at controlling where the emotion comes from, where it moves, and how much should be shown. Novelist prepares emotional state before generation.</td>
    </tr>
    <tr>
      <td><strong>Missing narrative awareness</strong></td>
      <td>Good sentences are not enough. AI often turns scenes into explanation or screenplay, without a narrator who has emotion, bias, and limited knowledge.</td>
    </tr>
    <tr>
      <td><strong>Style ingredients are limited</strong></td>
      <td>Labels such as short sentences, conversational tone, or plain description can reduce mistakes, but they do not create human texture on their own. Bias, blind spots, bodily feeling, and drifting thought need to participate as a whole state.</td>
    </tr>
    <tr>
      <td><strong>External reasoning layer</strong></td>
      <td>With an API-only setup, emotional cognition and narrative point of view live outside the model. Before generation, a Tool infers the character's current emotion, expression, knowledge boundary, and visible information, then injects those parameters into the prompt.</td>
    </tr>
  </tbody>
</table>

## Core Capabilities

<table>
  <thead>
    <tr>
      <th width="24%">Capability</th>
      <th width="76%">What it does</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><strong>Narrative point-of-view reasoning</strong></td>
      <td>Prepare the character's current emotion, bias, blind spots, visible information, and narrative position before generation.</td>
    </tr>
    <tr>
      <td><strong>Structured story state</strong></td>
      <td>Keep characters, relationships, foreshadowing, arcs, locations, reader knowledge, preferences, and chapter plans queryable.</td>
    </tr>
    <tr>
      <td><strong>Agent tools</strong></td>
      <td>Let AI read chapters, search prior text, maintain project state, and propose candidates, without silently writing chapter prose.</td>
    </tr>
    <tr>
      <td><strong>Skills</strong></td>
      <td>Store reusable writing procedures in Markdown, such as scene beats, dialogue subtext, pacing, revision, and de-AI passes.</td>
    </tr>
    <tr>
      <td><strong>Corpus area and chapter injection</strong></td>
      <td>The <code>素材库</code>/corpus area imports, processes, reviews, retrieves, and packs shared reference corpus across four views (Overview / Make / Browse / Pack). Chapter-scoped chat turns auto-inject top-5 materials and show coverage and usage; prose writes still require author confirmation.</td>
    </tr>
    <tr>
      <td><strong>Local search and history</strong></td>
      <td>Store RAG state in SQLite/sqlite-vec. Route prose writes through approval boundaries and keep Git history for project changes.</td>
    </tr>
  </tbody>
</table>

## Integrated Desktop Capabilities

User-facing capabilities from the legacy `goink-master` snapshot have been integrated into the current pure C# `.NET 11 + AwAUI` desktop architecture (`goink-master` is kept as a read-only reference only and is never built). The legacy style material library and narrative pattern extraction were retired into the unified corpus channel (see [Corpus-Driven Writing](#corpus-driven-writing)).

- **Novel import**: the bookshelf can import `.epub`, `.txt`, `.md`, and `.markdown` files through the desktop picker or drag and drop. TXT/Markdown parsing detects UTF-8, UTF-16 LE/BE, GB18030, and related edge cases. Import runs expose progress, cancellation, skipped-chapter diagnostics, Git commits, failure cleanup, and startup recovery. Default limits are 50 MB for TXT/Markdown, 100 MB for compressed EPUB, and 250 MB for cumulative EPUB uncompressed content inspected during parsing.
- **Style material library** (retired into the corpus channel on 2026-08-31): previously saved global or per-novel style samples with tag/scope/search filtering and Skill draft generation. Style samples now enter the same pipeline as a corpus import source.
- **Narrative pattern extraction** (retired on 2026-08-31): previously analyzed chapter ranges into boundaries, summaries, phases, and reusable narrative Skill drafts. Extraction-style features were replaced by structured corpus assets.
- **Git history panel**: local history is read through bundled LibGit2Sharp/libgit2 assets, not the system Git CLI. The UI supports paged commits, changed-file lists, rename/delete/binary markers, and lazy read-only diffs with truncation for large text.
- **Update checks and Git author identity**: settings expose a release endpoint, manual update check, dismissed version, and Git commit author name/email. Startup automatic checks are disabled by default and non-blocking; Git author settings fall back to safe defaults and are applied before import and normal save commits.

## Corpus-Driven Writing

The current mainline follows the [lightweight refocus proposal](docs/corpus-driven-writing/lightweight-refocus-proposal-2026-08-31.md): the author controls the macro structure and AI refines and expands. Since 2026-08-31, the legacy assembly line (blueprint iteration, fidelity assembly, orchestration runs, insertion audits, license/similarity gates) has been fully retired with data retained; the style material library and narrative pattern extraction were merged into the corpus channel and no longer have standalone entries.

The corpus area has four lightweight views:

- **Overview**: asset cards (reference books / feature observations / technique specimens / corpus entries) and the coverage map;
- **Make**: drop in a reference book → background analysis → review card flow (source text + dimension judgment, one-click confirm/reject);
- **Browse**: filter observations and specimens by book and dimension, with evidence-side-by-side comparison;
- **Corpus pack**: export/import JSONL per reference book; imports merge by same-book recovery semantics and skip existing entries.

The dialog writing loop is the single main loop:

```text
the author raises an idea point
  -> AI interviews with choice cards (options cite corpus examples when possible)
  -> asks "shall I start writing?" when done
  -> author confirms -> writing:
      corpus coverage sufficient -> auto-inject top-5 materials per chapter, refine + expand
      corpus insufficient (coverage <50%) -> clearly say so; write directly or add a reference book first
  -> the author answers choice cards (beat options / prose candidates / how to proceed)
  -> repeat until the chapter is done
```

- Chapter-scoped chat turns run corpus injection through the same retrieval path used for writing, injecting top-5 materials as a system message and reporting usage through both a tool event and `corpus_usage` (source book, tags, preview);
- coverage is the share of chapter-plan beats matched by that retrieval path: <50% is "corpus insufficient", 50%–90% injects normally and lists the beats lacking material; the author can always choose to write directly (honestly labeled) without blocking writing;
- prose writes require author confirmation: chat and corpus flows never call `SaveContent` automatically. AI may propose candidates and revisions; final prose still goes through author-confirmed editing and saving.

The old reference-anchor guardrails (sources, fact boundaries, POV, blueprints, material bindings) retired with the assembly line; SafePath, approval flows, git/diff audits, and copy-first migration boundaries remain in force (see Quality Boundaries below).

## Custom Skills

Skills store reusable writing methods; they do not replace narrative state. Each Skill is a Markdown file with YAML frontmatter, with three override layers and three activation modes:

<table>
  <thead>
    <tr>
      <th width="22%">Mechanism</th>
      <th width="78%">Description</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><strong>Override order</strong></td>
      <td>Novel-level <code>skills/&lt;name&gt;.md</code><br />User-level <code>~/.novelist/skills/&lt;name&gt;.md</code><br />Read-only built-in <code>/builtin/skills/&lt;name&gt;.md</code></td>
    </tr>
    <tr>
      <td><strong>Activation modes</strong></td>
      <td><code>auto</code> can be invoked by AI or by user <code>/</code> commands. <code>manual</code> is user-triggered only. <code>always</code> is injected at session start.</td>
    </tr>
    <tr>
      <td><strong>State file</strong></td>
      <td><code>novelist.md</code> stores story state so the Agent can recover context and preserve long-term continuity.</td>
    </tr>
  </tbody>
</table>

Minimal Skill file:

```markdown
---
name: Pacing Control
description: Control scene progression, pauses, and suspense release
category: Writing Method
mode: auto
---

# Usage

Adjust narrative pacing according to the current chapter target.
```

## Current Status

<table>
  <thead>
    <tr>
      <th width="24%">Area</th>
      <th width="76%">Status</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><strong>Desktop mainline</strong></td>
      <td>Pure C# <code>.NET 11 + AwAUI</code> self-drawn cross-platform desktop architecture (<code>.awaui</code> components + build-time Tailwind CSS v4 + conditional <code>AwAUI.Desktop.Windows/macOS/Linux</code> backends + built-in F12 DevTools; zero WebView / zero Node.js runtime). Wave 0–Wave 4 roadmap completed (<code>1,047/1,047</code> tests green, 0 product warnings).</td>
    </tr>
    <tr>
      <td><strong>Reference anchoring</strong></td>
      <td>The legacy assembly line is retired: blueprint iteration, fidelity assembly, orchestration runs, insertion audits, and legacy <code>NarrativePattern</code> services were physically removed with historical data retained; chapter writing runs through the single dialog loop.</td>
    </tr>
    <tr>
      <td><strong>Corpus-driven writing</strong></td>
      <td>L1 materialization and L2 feature observations / technique specimens / JSONL corpus packs are unified under event-driven background workers (with global zero-novel corpus access and live status-bar progress); the 50K full-pipeline performance gate passes; the dialog writing loop (<code>choices</code> cards, <code>outlines/NNN.md</code> single source of truth, chapter injection, coverage signals, and diff approval) is covered by integration and <code>AwAUI.Headless</code> tests.</td>
    </tr>
    <tr>
      <td><strong>UI &amp; custom graphics</strong></td>
      <td>Built with <code>AwAUI</code>, <code>AwAUI.Shadcn</code>, <code>AwAUI.Arc</code> (CodeEditor / DiffEditor / StreamMark Markdown + Mermaid), and <code>Sugiyama</code> + <code>DrawingSurface</code> for self-drawn relation graphs, story-arc swimlanes, and writing heatmaps.</td>
    </tr>
    <tr>
      <td><strong>Origin</strong></td>
      <td>Novelist originates from <a href="https://github.com/sigpanic/goink">goink</a> and has been rebuilt into the current desktop writing workbench.</td>
    </tr>
  </tbody>
</table>

## Latest Updates

### 2026-12-18

- **Migrated to pure C# `.NET 11 + AwAUI`**: removed Photino/WebView and Node.js/React layers, rebuilt the entire UI in `.awaui` components + Tailwind CSS v4 + `AwAUI.Shadcn` + `AwAUI.Arc` + `Sugiyama`, and published the authoritative [architecture documentation](docs/architecture/README.md).
- **Completed Wave 0–Wave 4 roadmap (`1,047/1,047` tests green, 0 product warnings)**:
  - Unified writing loop (`choices` interview cards, editable `outlines/NNN.md` single source of truth, real backend `ApprovalMode`, Subagent isolation, full history replay);
  - Unified L1→L2 corpus pipeline with event-driven workers, live status-bar progress, global workspace corpus access, and 50K scale gate preserved;
  - 3-zone navigation convergence (Books / Corpus / Settings), persisted resizable splitters, full World/Planning + relation-edge CRUD, expanded workspace search with accurate Rune-offset highlights, unified confirm dialog & chapter-delete undo, and 100% Chinese display-label coverage;
  - Data-directory migration reload, LLM model discovery & custom provider/model management, update-dialog z-index & dismissed-version sync, paged Git history with search, profile avatar upload, conditional `AwAUI.Desktop.Windows/macOS/Linux` backends, and verified Release desktop launch smoke test.

### 2026-09-03

- The lightweight refocus (finalized 2026-08-31) landed: the activity bar converges to three main areas (Bookshelf / Corpus Library / Settings) plus current-book tools; the corpus area is rebuilt as Overview / Make / Browse / Corpus Pack; the assembly line (blueprint iteration, fidelity assembly, orchestration runs, insertion audits, license/similarity gates) is retired with data retained.
- First version of the dialog writing loop: chapter-scoped chat turns auto-inject top-5 corpus materials with a usage card; a chapter coverage signal (<50% = "corpus insufficient", with direct-writing or book-suggestion choices) is shown; AI interviews proceed through choice cards and the author confirms before writing.
- Landed 2026-09-02/03 user-perspective review fixes (rounds 3/4): migration UI and progress events, chapter-delete safety, toast accessibility, busy locks, approval-stuck escalation, and more.

### 2026-07-11

- The chapter-level `Reference Materials` automatic path now stays focused on “goal → choose a writing blueprint → prose candidate → explicit insert”, with source details and manual controls available as progressive expert detail.
- The selected writing blueprint is restored from the server-owned chapter session after reopening, so authors can continue without recreating the same step.
- `Corpus Library` analysis runs as a persistent background task: authors can return to its progress and receive one clear recovery action for paused, failed, exhausted, or blocked work.
- `Corpus Library` now places reference-book management on the left, six-facet corpus search in the center, and an AI blueprint preview on the right. The preview stays local to the workspace and never writes chapter prose.

See [Release Notes](docs/releases/release-notes.md) for the full change history.

## Screenshots

<p align="center">
  <img src="assets/write-demo.png" width="80%" alt="Chapter writing" />
</p>
<p align="center">
  <img src="assets/arc-demo.png" width="48%" alt="Story arcs" />
  <img src="assets/location-demo.png" width="48%" alt="Location graph" />
</p>
<p align="center">
  <img src="assets/preferences-demo.png" width="48%" alt="Writing preferences" />
  <img src="assets/skill-demo.png" width="48%" alt="Skill system" />
</p>

## Project Structure

```text
src/
  Novelist.App             .NET 11 + AwAUI desktop host, composition root, .awaui components & styles
  Novelist.Contracts       cross-layer DTOs and event contracts
  Novelist.Core            app interfaces, event bus contracts, and core boundaries
  Novelist.Infrastructure  filesystem, SQLite, RAG, corpus processing, and materialization implementations
  Novelist.Agent           Microsoft Agent Framework tool adapters

tests/
  Novelist.Tests           domain and contract unit tests
  Novelist.IntegrationTests integration tests and AwAUI.Headless UI rendering tests
```

## Installation

Current builds target Windows first. Download the Windows installer from [Releases](https://github.com/devhxj/novelist/releases) and run it.

An LLM API key is required. Built-in provider templates include DeepSeek, GLM, and MiMo, and OpenAI-compatible endpoints are supported. The Windows installer includes the desktop host, frontend assets, and LibGit2Sharp native runtime assets. No Python, Node.js, external database, or separately installed Git CLI is required. Local version history is provided by the bundled libgit2 runtime.

Semantic search can use an online Embeddings API or the built-in ONNX mode. ONNX mode uses the bundled fixed `bge-small-zh-v1.5` int8 model and does not silently fall back to online APIs.

Windows SmartScreen may warn about an unsigned app; choose "More info" and continue if you trust the build.

## Build From Source

Requirements:

- Windows 10/11 (Linux and macOS AwAUI desktop platforms are also supported)
- .NET 11 SDK (see `global.json`)
- Git Bash / Git, for source checkout and release scripts; local version history does not depend on system Git
- Inno Setup 6, only when building the Windows installer

```bash
git clone https://github.com/devhxj/novelist
cd novelist
dotnet restore Novelist.slnx
bash scripts/novelist-publish.sh win-x64
```

Start desktop development mode:

```bash
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

Enable built-in AwAUI F12 DevTools or software rendering:

```bash
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --devtools
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --software
```

## Common Commands

<table>
  <thead>
    <tr>
      <th width="42%">Command</th>
      <th width="58%">Purpose</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><code>dotnet&nbsp;run&nbsp;--project&nbsp;src/Novelist.App/Novelist.App.csproj&nbsp;--&nbsp;--desktop</code></td>
      <td>Start the .NET 11 + AwAUI desktop app.</td>
    </tr>
    <tr>
      <td><code>dotnet&nbsp;run&nbsp;--project&nbsp;src/Novelist.App/Novelist.App.csproj&nbsp;--&nbsp;--desktop&nbsp;--devtools</code></td>
      <td>Start the desktop app with built-in AwAUI F12 DevTools enabled.</td>
    </tr>
    <tr>
      <td><code>bash&nbsp;scripts/novelist-publish.sh&nbsp;win-x64</code></td>
      <td>Publish a self-contained pure .NET build for a target RID.</td>
    </tr>
    <tr>
      <td><code>VERSION=1.2.3&nbsp;bash&nbsp;scripts/novelist-package-windows.sh</code></td>
      <td>Build the Windows installer.</td>
    </tr>
    <tr>
      <td><code>dotnet&nbsp;build&nbsp;Novelist.slnx&nbsp;--no-restore</code></td>
      <td>Compile all projects, `.awaui` source generators, and Tailwind CSS stylesheets.</td>
    </tr>
    <tr>
      <td><code>dotnet&nbsp;test&nbsp;Novelist.slnx&nbsp;--no-restore&nbsp;-v&nbsp;minimal</code></td>
      <td>Run all .NET unit, integration, and AwAUI.Headless UI tests.</td>
    </tr>
  </tbody>
</table>

## Quality Boundaries

When developing or reviewing this codebase, preserve these boundaries:

- chapter prose writes must require author confirmation; corpus/chat flows must not directly save prose;
- filesystem access must keep SafePath and sandbox checks;
- web and external-resource tools must keep SSRF protection;
- user-data migration must be copy-first, leave the source untouched, and write a manifest;
- API keys, local model paths, and user data must stay out of git;
- runtime Git and local ONNX model files belong in `build/runtime/` or app data/config paths; ONNX Runtime and sqlite-vec ship through NuGet publish assets, and any override libraries must stay out of source folders.

## Documentation

### Authoritative Architecture & Roadmap (Single Source of Truth)

- [Architecture Documentation Index](docs/architecture/README.md)
- [01. Product Design & Core Invariants](docs/architecture/01-product-design-and-philosophy.md)
- [02. Module Architecture & Service Boundaries](docs/architecture/02-module-architecture-and-boundaries.md)
- [03. UX Information Architecture & Standard Workflows (SOP)](docs/architecture/03-ux-information-architecture-and-workflows.md)
- [04. Data Contracts & Engineering Standards](docs/architecture/04-data-contracts-and-engineering-standards.md)
- [05. Development Roadmap & Acceptance Gates](docs/architecture/05-development-roadmap-and-acceptance-gates.md)

### Releases & Historical Archive

- [Release Notes](docs/releases/release-notes.md)
- [Release Process](docs/releases/release-process.md)
- [Lightweight Refocus Proposal (2026-08-31, historical)](docs/corpus-driven-writing/lightweight-refocus-proposal-2026-08-31.md)
- [Corpus-Driven Writing Development Plan (archive, preserves 50K gate baseline)](docs/corpus-driven-writing/development-plan.md)

## License And Origin

Novelist is released under the MIT License; see [LICENSE](LICENSE). The project began as a fork of the MIT-licensed [goink](https://github.com/sigpanic/goink) line and has since been substantially rebuilt as a pure C# `.NET 11 + AwAUI` cross-platform desktop application. See [NOTICE](NOTICE) for attribution and compatibility boundaries.

This repository does not merge upstream code added after the upstream relicensing to AGPL. Keep the MIT copyright and permission notice when using or distributing copies or substantial portions of this software.
