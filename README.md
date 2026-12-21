**中文** · [English](README_EN.md)

<p align="center">
  <img src="assets/logo-dark.svg#gh-dark-mode-only" alt="Novelist" />
  <img src="assets/logo-light.svg#gh-light-mode-only" alt="Novelist" />
</p>

# Novelist

Novelist 是本地优先的长篇小说写作桌面应用。你可以在同一部作品里管理正文、细纲、人物关系和伏笔，让 AI 查阅前文、审稿或提出修改，再对照差异决定是否写入。

[下载 Windows x64 安装包](https://github.com/devhxj/novelist/releases) · [使用指南](docs/architecture/03-ux-information-architecture-and-workflows.md) · [从源码运行](docs/build-setup.md) · [开发文档](docs/architecture/README.md)

## 开始写作

1. 选择本地数据目录，在「书籍」新建作品或导入 EPUB、TXT、Markdown。编辑章节、管理设定和查看 Git 历史都能离线完成。
2. 在「设置 → [文本模型](docs/architecture/03-ux-information-architecture-and-workflows.md#配置文本模型)」配置 DeepSeek 或添加供应商，核对请求地址并测试连接。新加模型默认仅对话。拆章、画像或使用作者包创作前，在「编辑 → 展开高级配置」检测或开启工具调用。保存模型和配置后，在写作助手或「语料 → 制作」选择模型。
3. 打开章节，试试「先查前文里林岚何时得知失火的真相，再审阅这一章，列出矛盾和依据」。保留「手动审批」可在写入前核对差异。

**数据与费用**　书稿和索引保存在本机。对话、拆章、画像和创作会把所需文本发送给所选模型，可能多次计费。在线向量服务也会接收待索引或检索的文本。请确认有权处理和发送这些内容。

## 用参考书辅助创作

1. 在「语料 → 添加参考书」登记 UTF-8 的 `.txt` 或 `.md` 文件。到「制作」选择「全书拆章」，核对章节后点「确认并建立画像」。
2. 在「作者画像」保存署名。到「语料 → 作者包」选择同一作者的作品，建立作者包。已有 `.authorpack` 文件也可直接安装。
3. 在写作助手的「作者包」中保存作品默认或单章选择。保存当前章，输入要求，点「按作者包创作」。助手规划、起草、审查并修订后，按审批设置提交整章修改。

[画像查询与续跑](docs/architecture/03-ux-information-architecture-and-workflows.md#参考书画像) · [作者包设置](docs/architecture/03-ux-information-architecture-and-workflows.md#用作者包创作) · [本地搜索与向量模型](docs/architecture/03-ux-information-architecture-and-workflows.md#配置向量检索)

## 本地开发

在仓库根目录使用 [global.json](global.json) 指定的 .NET 11 SDK。

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[NativeAOT 与打包](docs/releases/release-process.md) · [语料性能测试](docs/corpus-driven-writing/development-plan.md)

## 最新更新

### 2026-12-21

写作区支持[专注写作、正文字号和六套配色](docs/architecture/03-ux-information-architecture-and-workflows.md#外观与帮助)。作者包支持增量更新和单章覆盖。本地向量检索统一使用 512 维 BGE Small。[查看更新记录](docs/releases/release-notes.md)

## 许可与来源

项目最初基于 [goink](https://github.com/sigpanic/goink) 的 MIT 许可版本。Novelist 使用 [MIT 许可](LICENSE)，不合并上游变更许可后的代码。分发时请保留版权与许可声明，参见 [NOTICE](NOTICE) 和[随包模型许可](build/package/bge-small-LICENSE.txt)。
