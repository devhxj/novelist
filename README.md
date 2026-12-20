**中文** · [English](README_EN.md)

<p align="center">
  <img src="assets/logo-dark.svg#gh-dark-mode-only" alt="Novelist" />
  <img src="assets/logo-light.svg#gh-light-mode-only" alt="Novelist" />
</p>

# Novelist

Novelist 是本地优先的长篇小说写作桌面应用。你可以在同一部作品里管理正文、细纲、人物关系和伏笔，让 AI 查阅前文、审稿或提出修改，再对照差异决定是否写入。

[下载 Windows x64 安装包](https://github.com/devhxj/novelist/releases) · [使用指南](docs/architecture/03-ux-information-architecture-and-workflows.md) · [从源码运行](docs/build-setup.md) · [开发文档](docs/architecture/README.md)

## 第一次使用

1. 启动应用，选择创作数据目录。在「书籍」新建作品，或导入 EPUB、TXT、Markdown。正文编辑、设定管理和查看本地 Git 历史都可以离线使用。
2. 打开作品，建立章节并填写细纲。人物、地点、故事弧、时间线和读者认知可在作品侧栏维护。需要交付书稿时，可导出 EPUB、Markdown 或 TXT。
3. 使用 AI 前，在「设置 → 大模型服务商」配置服务和模型，测试连接并点击「保存所有模型配置」。打开作品，在聊天面板选择模型。需要调用工具的任务应选支持工具调用的模型。
4. 试着输入「先查一下前文中林岚何时得知失火的真相，再审阅这一章，列出矛盾和依据」。助手可以分步检索和审稿。若要逐项检查写入，请保留「手动审批」，在差异视图核对修改。

**数据边界**　作品和索引保存在本机。聊天、全书拆章和语料分析会向选定模型发送所需文本。使用在线向量服务时，正文片段也会发送到该服务。请只处理有权使用和发送的内容。

## 检索与参考书

| 目标 | 操作 |
|---|---|
| 查找自己写过的内容 | 打开作品的「搜索」。语义检索使用作品索引，Windows x64 完整包内置 BGE Small 中文 INT8，首次使用且没有保存过向量配置时自动选用。 |
| 切换向量模型 | 「设置 → 向量 Embedding」支持本地 Small、另配的 BGE-M3 或在线服务。打开作品，保存配置后点击「重建索引」。 |
| 从参考书提取素材 | 「语料 → 添加参考书」登记 UTF-8 的 `.txt` 或 `.md` 文件。在「制作」选择「全书拆章」，逐页核对后点击「确认并开始材料化」。此步骤需要可用的大模型和向量模型。 |
| 继续拆章 | 内部子代理按段处理全书。中断后回到「制作」选择「继续拆章」。原文、模型或推理配置变化时会重新分析。 |

新建作品用「书籍」导入，参考书用「语料」登记。两者的格式限制和数据用途见[操作指南](docs/architecture/03-ux-information-architecture-and-workflows.md)。

## 本地开发

在仓库根目录使用 [global.json](global.json) 指定的 .NET 11 SDK。

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[构建与测试](docs/build-setup.md) · [NativeAOT 与打包](docs/releases/release-process.md) · [架构与约束](docs/architecture/README.md) · [语料性能测试](docs/corpus-driven-writing/development-plan.md)

## 最新更新

### 2026-12-20

- 全书拆章支持混合标题、断点续跑和分页预览。升级后仍能查看和确认已保存的方案。
- 聊天支持先检索记忆再审稿，分开显示子任务进度。审批与 Git 历史共用差异视图。
- Windows x64 默认采用 NativeAOT 发布。完整包附带本地中文向量模型，切换模型后可查看并重建当前作品索引。

[查看更新记录](docs/releases/release-notes.md)

## 许可与来源

项目最初基于 [goink](https://github.com/sigpanic/goink) 的 MIT 许可版本。Novelist 使用 [MIT 许可](LICENSE)，不合并上游变更许可后的代码。分发时请保留版权与许可声明，参见 [NOTICE](NOTICE) 和[随包模型许可](build/package/bge-small-LICENSE.txt)。
