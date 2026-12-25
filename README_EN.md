[中文](README.md) · **English**

<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-dark.svg" />
    <img src="assets/logo-light.svg" alt="Novelist" />
  </picture>
</h1>

Novelist is a local-first desktop workspace for long-form fiction. Keep chapters, outlines, characters and plot threads together. Ask an assistant to check earlier chapters or review a draft, then inspect proposed edits in a diff.

[Windows x64 releases](https://github.com/devhxj/novelist/releases) · [Screenshots](docs/screenshots-en.md) · [User guide in Chinese](docs/architecture/03-ux-information-architecture-and-workflows.md) · [Build from source](docs/build-setup.md) · [Architecture](docs/architecture/README.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/writing-dark.png" />
  <img src="assets/screenshots/writing-light.png" alt="Chapter 4 of Fog Harbor at Night, with the chapter list on the left and feedback on the suspense on the right" />
</picture>

Sample chapter and assistant feedback from *Fog Harbor at Night* · [Light](assets/screenshots/writing-light.png) · [Dark](assets/screenshots/writing-dark.png) · [All six themes](docs/screenshots-en.md#themes)

## Start writing

1. Choose a local data directory. In **书籍** (Books), create a project or import EPUB, TXT or Markdown. Editing, worldbuilding and browsing Git history work offline.
2. Under **设置 → 文本模型** ([Text models](docs/architecture/03-ux-information-architecture-and-workflows.md#配置文本模型)), configure DeepSeek or add a provider. Check the request URL and test the connection. New models start in chat-only mode. For chapter indexing, profiling or author packs, test or enable tool calling under **编辑 → 展开高级配置**. Save the model and configuration, then select it in the writing assistant or under **语料 → 制作**.
3. Open a chapter and ask, “When did Lin Shen first see the warning on the back of the ticket? Does this chapter contradict the earlier scene?” Keep **手动审批** (Manual approval) enabled to review the diff before saving edits.

**Privacy and costs** · Manuscripts and indexes stay on your device. Chat, chapter indexing, profiling and writing send relevant text to your chosen model and may incur multiple charges. An online embedding service receives text for indexing or search. If you enable online reranking, the service receives queries and candidate passages, including reference material, and may charge for requests. Only share material you have permission to process.

| Focus mode hides both sidebars | Git history shows what changed |
|:---:|:---:|
| [![The draft on a warm paper background in focus mode](assets/screenshots/focus.png)](assets/screenshots/focus.png) | [![Read-only diff for the same chapter, below its commit and file lists](assets/screenshots/history.png)](assets/screenshots/history.png) |

## Write with a reference book

1. Register a UTF-8 `.txt` or `.md` file under **语料 → 添加参考书**. Select **全书拆章**, check the chapter boundaries and choose **一键制作**. This builds profiles and then extracts searchable material if an embedding model is configured. Use **分开制作** to run a single task.
2. Save the author credit under **作者画像**. Choose **制作作者包** to prefill the source and pack name, or use **语料 → 作者包** to combine works by the same author or install an existing `.authorpack` file.
3. Open **调整参考** in the assistant, choose a pack and strength, and save a book default or chapter override. Save the chapter, enter a request and choose **按作者包创作**. The assistant plans, drafts, reviews and revises before submitting one full-chapter edit under your approval settings.

Profiling brings relevant earlier events back into view alongside recent ones. Extracted dialogue keeps its original line breaks and quotation marks across paragraphs.

In the [author profile](docs/screenshots-en.md#reference-books-and-author-packs), “A-Qi put the letter away without answering” illustrates how a gesture can replace a line of dialogue. To borrow that technique, raise the dialogue setting in the author pack. When local embeddings are unavailable, the assistant matches techniques to keywords in your request and outline on your device.

<p align="center">
  <a href="assets/screenshots/author-profile.png"><img src="assets/screenshots/author-profile.png" width="58%" alt="An observation about dialogue with a citation from chapter one" /></a>
  <a href="assets/screenshots/author-pack.png"><img src="assets/screenshots/author-pack.png" width="38%" alt="Book and chapter settings for style, characters, plot, dialogue and pacing" /></a>
</p>

[Profiles and recovery](docs/architecture/03-ux-information-architecture-and-workflows.md#参考书画像) · [Author pack settings](docs/architecture/03-ux-information-architecture-and-workflows.md#用作者包创作) · [Search and embeddings](docs/architecture/03-ux-information-architecture-and-workflows.md#配置向量检索)

## Local development

Use the .NET 11 SDK selected by [global.json](global.json) and run these commands from the repository root.

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[NativeAOT and packaging](docs/releases/release-process.md) · [Corpus benchmarks](docs/corpus-driven-writing/development-plan.md)

## Latest updates

### Unreleased

Chapter tabs now sit below the editor toolbar, keeping the outline, editor and assistant headers aligned. Press Enter to run a global search. Test and save buttons stay at the bottom of the embedding and reranking settings.

Under **设置 → [检索重排](docs/architecture/03-ux-information-architecture-and-workflows.md#检索重排)** (Settings → Reranking), choose a local model or online service and set the candidate and result limits independently. Reranking is off by default. When enabled, it returns up to 5 of 30 candidates by default and requires no index rebuild.

### 2026-12-24

Updated the desktop UI and Markdown dependencies, adapted to the new APIs and cleared build warnings. The release workflow now builds Linux x64 AppImage and macOS Apple Silicon DMG packages, plus self-contained portable archives. [Platform details in Chinese](docs/releases/release-process.md#其他平台) · [Release notes in Chinese](docs/releases/release-notes.md)

### 2026-12-22

Windows x64 builds include an installer, a full portable archive and a smaller core package with optional local search components. [Compare downloads](docs/releases/release-process.md#安装包和便携包)

The [writing workspace](docs/architecture/03-ux-information-architecture-and-workflows.md#写作与审阅) checks for unsaved chapters and outlines before switching books or closing the window. On narrow screens, Git history shows the diff below the commit and file lists. [Release notes in Chinese](docs/releases/release-notes.md)

## License and attribution

Original Novelist material is available under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE) where authorized by its copyright holders. Section 2 excludes Anthropic and the other parties it defines. Other users may use, modify, redistribute and sell the work under the license terms. Releases through v0.1.1 retain their original terms.

Novelist began as a fork of the MIT-licensed version of [goink](https://github.com/sigpanic/goink) and does not incorporate upstream code published after the license change. The original goink material remains under MIT. When redistributing, include [LICENSE](LICENSE), [NOTICE](NOTICE) with the full upstream MIT license, and applicable third-party notices, including the [bundled model license](build/package/bge-small-LICENSE.txt).
