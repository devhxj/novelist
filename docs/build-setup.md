# 开发环境与本地运行

[文档导航](architecture/README.md) · [使用指南](architecture/03-ux-information-architecture-and-workflows.md) · [发布与打包](releases/release-process.md)

## 准备环境

从仓库根目录运行命令。使用 [global.json](../global.json) 选定的 .NET 11 SDK，基准为 `11.0.100`，允许同一主、次版本内更新功能带，禁用预发布版。通过 `dotnet --version` 检查实际选择的 SDK。

[桌面项目](../src/Novelist.App/Novelist.App.csproj) 根据宿主系统或目标 RID 引入 Windows、macOS 或 Linux 后端。还原 NuGet 包后，构建会处理 `.awaui` 组件和 [Tailwind 样式](../src/Novelist.App/Styles/app.css)。启动桌面程序需要图形会话。应用内的本地历史使用 LibGit2Sharp。

## 从干净工作区开始

```sh
dotnet restore Novelist.slnx
dotnet build Novelist.slnx --no-restore
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

在首次启动时选择本地创作目录。调试应用时，请使用专门的测试作品。普通桌面启动会读取当前用户的设置和数据。要在隔离工作区验证发布包，请运行[原生自检](releases/release-process.md)。

| 需求 | 启动命令 |
|---|---|
| 使用内置 F12 开发工具 | `dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --devtools` |
| 排查 GPU 或驱动问题 | `dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop --software` |

## 本地向量模型

源码运行时，构建和启动命令不会自动下载权重。Windows x64 发布脚本默认准备 Small。开发时可以在 Git Bash 中独立运行模型准备脚本。

```bash
bash scripts/novelist-bge-small.sh build/tmp/dev-models
```

这会把校验过的 `model.onnx`、`vocab.txt` 和许可文件放入 `build/tmp/dev-models/`。在「设置 → 向量 Embedding」选「本地 ONNX」和 BGE Small，填入两个文件的绝对路径。也可让本地客户端从 `build/runtime/models/` 查找缓存和词表。切换后先保存配置，再重建当前作品的索引。

| 设置 | 用途 |
|---|---|
| `NOVELIST_BGE_SMALL_CACHE` | 准备脚本使用的模型文件缓存，默认 `build/runtime/models/model.onnx` |
| `HF_ENDPOINT` | 准备脚本下载 Small 的 HTTPS 源。下载的模型与仓库词表都需要通过固定 SHA-256 校验。 |
| `NOVELIST_ONNX_MODEL_PATH`、`NOVELIST_ONNX_VOCAB_PATH`、`NOVELIST_ONNX_MODELS_DIR` | 本地 Small 模型文件、词表和搜索目录。显式配置优先。 |
| `NOVELIST_BGE_M3_DIR` | 指向单独准备的 M3 目录。包含 `model.onnx`、导出图引用的外部权重和 `tokenizer.json`。自检检测到此变量时也会验证 M3。 |

使用 M3 时需要在设置里选择相应模型，Small 的词表不适用于 M3。不要将用户配置、密钥、模型权重或书稿提交到仓库。

## 测试与诊断

```sh
dotnet test Novelist.slnx --no-restore -v minimal
```

全量测试包含单元测试、SQLite 和 Git 集成测试以及 AwAUI 无头界面测试。测试项目与场景对应关系见[验收要求](architecture/05-development-roadmap-and-acceptance-gates.md)。语料调度性能测试另有[脚本与判定标准](corpus-driven-writing/development-plan.md)。

Windows 启动日志优先写到 `%LOCALAPPDATA%\Novelist\logs\desktop.log`，失败时尝试系统临时目录下的 `Novelist/logs/`。排查启动问题时先检查 SDK、桌面后端和原生库是否匹配，再尝试软件渲染。
