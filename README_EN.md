[中文](README.md) · **English**

<p align="center">
  <img src="assets/logo-dark.svg#gh-dark-mode-only" alt="Novelist" />
  <img src="assets/logo-light.svg#gh-light-mode-only" alt="Novelist" />
</p>

# Novelist

Novelist is a local-first desktop workspace for long-form fiction. Keep chapters, outlines, characters and plot threads together. Ask an assistant to check earlier chapters or review a draft, then inspect proposed edits in a diff.

[Windows x64 releases](https://github.com/devhxj/novelist/releases) · [User guide in Chinese](docs/architecture/03-ux-information-architecture-and-workflows.md) · [Build from source](docs/build-setup.md) · [Architecture](docs/architecture/README.md)

## Start writing

1. Choose a local data directory. In **书籍** (Books), create a project or import EPUB, TXT or Markdown. Editing, worldbuilding and browsing local Git history work offline.
2. Open the project, add a chapter and write its outline. The sidebar holds characters, locations, story arcs, timelines and reader knowledge. Export your manuscript as EPUB, Markdown or TXT.
3. For AI features, open **设置 → 大模型服务商** (Settings → Model providers). Configure the service, test the connection and save all model settings. Choose a model in the book’s chat panel. Use a tool-capable model for actions such as chapter indexing.
4. Try asking the assistant to find when a character learned a secret and then check the current chapter for contradictions. Keep **手动审批** (Manual approval) enabled to review each file edit.

**Privacy** · Novelist stores manuscripts and indexes locally. Chat, chapter indexing and corpus analysis send relevant text to your selected model. An online embedding service also receives passages from your work. Process only material you have permission to share with those services.

## Search and reference books

| Goal | Steps |
|---|---|
| Find passages in your own book | Open **搜索** (Search). Full Windows x64 builds include BGE Small Chinese INT8 for semantic search. It is selected automatically when no embedding configuration exists. |
| Change embedding models | In **设置 → 向量 Embedding**, choose local Small, separately supplied BGE-M3 or an online service. With a book open, save the settings and select **重建索引** (Rebuild index). |
| Prepare a reference | Use **语料 → 添加参考书** (Corpus → Add reference) with UTF-8 `.txt` or `.md`. In **制作**, choose **全书拆章** (Index the whole book). Check the pages of chapter boundaries before confirming materialization. Materialization requires both a language model and an embedding model. |
| Resume indexing | The internal chapter agent processes the entire book in batches. Choose **继续拆章** when returning to **制作**. Changes to the source, model or reasoning settings invalidate previous progress. |

Importing a manuscript creates a project. Registering a reference makes it available for corpus processing. See the [workflow guide](docs/architecture/03-ux-information-architecture-and-workflows.md) for scope and file limits.

## Local development

Use the .NET 11 SDK selected by [global.json](global.json) and run these commands from the repository root.

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[Build and test](docs/build-setup.md) · [NativeAOT and packaging](docs/releases/release-process.md) · [Architecture](docs/architecture/README.md) · [Corpus benchmarks](docs/corpus-driven-writing/development-plan.md)

## Latest updates

### 2026-12-20

- Whole-book indexing handles mixed heading styles, supports resume and shows paged previews. Saved chapter boundaries remain available after an upgrade.
- Chat can retrieve earlier evidence before reviewing a chapter. Each subtask has its own progress. Approvals and Git history share a diff viewer.
- Windows x64 builds use NativeAOT by default. The full package includes a local Chinese embedding model. Check the current book’s index status and rebuild after switching models.

[Release notes in Chinese](docs/releases/release-notes.md)

## License and attribution

Novelist began as a fork of the MIT-licensed version of [goink](https://github.com/sigpanic/goink). It remains [MIT licensed](LICENSE) and does not incorporate upstream code published after the license change. Keep the copyright and permission notices when redistributing. See [NOTICE](NOTICE) and the [bundled model license](build/package/bge-small-LICENSE.txt).
