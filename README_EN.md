[中文](README.md) · **English**

<p align="center">
  <img src="assets/logo-dark.svg#gh-dark-mode-only" alt="Novelist" />
  <img src="assets/logo-light.svg#gh-light-mode-only" alt="Novelist" />
</p>

# Novelist

Novelist is a local-first desktop workspace for long-form fiction. Keep chapters, outlines, characters and plot threads together. Ask an assistant to check earlier chapters or review a draft, then inspect proposed edits in a diff.

[Windows x64 releases](https://github.com/devhxj/novelist/releases) · [User guide in Chinese](docs/architecture/03-ux-information-architecture-and-workflows.md) · [Build from source](docs/build-setup.md) · [Architecture](docs/architecture/README.md)

## Start writing

1. Choose a local data directory. In **书籍** (Books), create a project or import EPUB, TXT or Markdown. Editing, worldbuilding and browsing Git history work offline.
2. Under **设置 → 文本模型** ([Text models](docs/architecture/03-ux-information-architecture-and-workflows.md#配置文本模型)), configure DeepSeek or add a provider. Check the request URL and test the connection. New models start in chat-only mode. For chapter indexing, profiling or author packs, test or enable tool calling under **编辑 → 展开高级配置**. Save the model and configuration, then select it in the writing assistant or under **语料 → 制作**.
3. Open a chapter and ask when a character first learned a secret, then ask the assistant to check the draft for contradictions. Keep **手动审批** (Manual approval) enabled to review the diff before saving edits.

**Privacy and costs** · Manuscripts and indexes stay on your device. Chat, chapter indexing, profiling and writing send relevant text to your chosen model and may incur multiple charges. An online embedding service also receives text for indexing or search. Only share material you have permission to process.

## Write with a reference book

1. Register a UTF-8 `.txt` or `.md` file under **语料 → 添加参考书**. In **制作**, select **全书拆章**, check the chapter boundaries and choose **确认并建立画像**.
2. Save the author credit under **作者画像**. In **语料 → 作者包**, select works by the same author and build a pack, or install an existing `.authorpack` file.
3. Open **作者包** in the assistant and save a default for the book or an override for a chapter. Save the chapter, enter a request and choose **按作者包创作**. The assistant plans, drafts, reviews and revises before submitting one full-chapter edit under your approval settings.

[Profiles and recovery](docs/architecture/03-ux-information-architecture-and-workflows.md#参考书画像) · [Author pack settings](docs/architecture/03-ux-information-architecture-and-workflows.md#用作者包创作) · [Search and embeddings](docs/architecture/03-ux-information-architecture-and-workflows.md#配置向量检索)

## Local development

Use the .NET 11 SDK selected by [global.json](global.json) and run these commands from the repository root.

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[NativeAOT and packaging](docs/releases/release-process.md) · [Corpus benchmarks](docs/corpus-driven-writing/development-plan.md)

## Latest updates

### 2026-12-21

The [writing workspace](docs/architecture/03-ux-information-architecture-and-workflows.md#外观与帮助) includes focus mode, adjustable manuscript type size and six themes. Author packs support incremental updates and per-chapter overrides. Local search uses 512-dimensional BGE Small. [Release notes in Chinese](docs/releases/release-notes.md)

## License and attribution

Novelist began as a fork of the MIT-licensed version of [goink](https://github.com/sigpanic/goink). It remains [MIT licensed](LICENSE) and does not incorporate upstream code published after the license change. Keep the copyright and permission notices when redistributing. See [NOTICE](NOTICE) and the [bundled model license](build/package/bge-small-LICENSE.txt).
