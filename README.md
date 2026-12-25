**中文** · [English](README_EN.md)

<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-dark.svg" />
    <img src="assets/logo-light.svg" alt="Novelist" />
  </picture>
</h1>

Novelist 是本地优先的长篇小说写作桌面应用。你可以在同一部作品里管理正文、细纲、人物关系和伏笔，让 AI 查阅前文、审稿或提出修改，再对照差异决定是否写入。

[下载 Windows x64 安装包](https://github.com/devhxj/novelist/releases) · [界面导览](docs/screenshots.md) · [使用指南](docs/architecture/03-ux-information-architecture-and-workflows.md) · [从源码运行](docs/build-setup.md) · [开发文档](docs/architecture/README.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/writing-dark.png" />
  <img src="assets/screenshots/writing-light.png" alt="《雾港夜话》第 4 章「雨落码头」，左侧是章节目录，右侧是写作助手对悬念的建议" />
</picture>

《雾港夜话》第 4 章「雨落码头」，书稿与助手回复均为示例。 [浅色](assets/screenshots/writing-light.png) · [深色](assets/screenshots/writing-dark.png) · [六套主题](docs/screenshots.md#外观主题)

## 开始写作

1. 选择本地数据目录，在「书籍」新建作品或导入 EPUB、TXT、Markdown。编辑章节、管理设定和查看 Git 历史都能离线完成。
2. 在「设置 → [文本模型](docs/architecture/03-ux-information-architecture-and-workflows.md#配置文本模型)」配置 DeepSeek 或添加供应商，核对请求地址并测试连接。新加模型默认仅对话。拆章、画像或使用作者包创作前，在「编辑 → 展开高级配置」检测或开启工具调用。保存模型和配置后，在写作助手或「语料 → 制作」选择模型。
3. 打开章节，试试「帮我查查前文，林深第一次看到船票背面的警告是在什么时候？这一章和前文有矛盾吗？」保留「手动审批」可在写入前核对差异。

**数据与费用**　书稿和索引保存在本机。对话、拆章、画像和创作会把所需文本发送给所选模型，可能多次计费。在线向量服务会接收待索引或检索的文本。启用在线重排后，重排服务会收到查询和候选正文，包括参考书素材，也可能收费。请确认有权处理和发送这些内容。

| 专注写作，收起目录和助手 | 版本历史，逐行查看修改 |
|:---:|:---:|
| [![暖纸主题下的「雨落码头」正文，目录和助手已收起](assets/screenshots/focus.png)](assets/screenshots/focus.png) | [![选中第四章的提交和文件，查看下方的只读正文差异](assets/screenshots/history.png)](assets/screenshots/history.png) |

## 用参考书辅助创作

1. 在「语料 → 添加参考书」登记 UTF-8 的 `.txt` 或 `.md` 文件。点「全书拆章」，核对章节后点「一键制作」。先建立画像，配置了向量模型还会接着提取素材。只做一项时选「分开制作」。
2. 在「作者画像」保存署名，点「制作作者包」即可带入本书和包名。也可在「语料 → 作者包」合并同一作者的多本书或安装 `.authorpack` 文件。
3. 在写作助手点「调整参考」，选择作品默认或单章、作者包和参考强度，再点「保存选择」。保存本章，输入要求，点「按作者包创作」。助手规划、起草、审查并修订后，按审批设置提交整章修改。

建立画像时会结合近期事件和前文线索。提取素材时，跨段对白保留原文换行和引号。

「阿七收起信，没回答。」[作者画像](docs/screenshots.md#参考书与作者包)把这句归为「用动作代替回答」。想在新章里借鉴这种写法，可以在作者包里调高「对白」的参考强度。没有本地向量模型时，助手会用要求和细纲里的关键词匹配写法。

<p align="center">
  <a href="assets/screenshots/author-profile.png"><img src="assets/screenshots/author-profile.png" width="58%" alt="作者画像中的对白写法和第一章原文依据" /></a>
  <a href="assets/screenshots/author-pack.png"><img src="assets/screenshots/author-pack.png" width="38%" alt="作者包的作品默认值和单章设置，可分别调整笔触、人物、剧情、对白和节奏" /></a>
</p>

[画像查询与续跑](docs/architecture/03-ux-information-architecture-and-workflows.md#参考书画像) · [作者包设置](docs/architecture/03-ux-information-architecture-and-workflows.md#用作者包创作) · [本地搜索与向量模型](docs/architecture/03-ux-information-architecture-and-workflows.md#配置向量检索)

## 本地开发

在仓库根目录使用 [global.json](global.json) 指定的 .NET 11 SDK。

```sh
dotnet restore Novelist.slnx
dotnet run --project src/Novelist.App/Novelist.App.csproj -- --desktop
```

[NativeAOT 与打包](docs/releases/release-process.md) · [语料性能测试](docs/corpus-driven-writing/development-plan.md)

## 最新更新

### 未发布

打开多个章节时，标签排在「正文 / 细纲」下方，目录和助手的工具栏保持对齐。全局搜索支持回车提交。向量检索与重排的测试、保存按钮固定在设置面板底部。

在「设置 → [检索重排](docs/architecture/03-ux-information-architecture-and-workflows.md#检索重排)」选择本地或在线模型，可分别设置候选数和返回数。默认关闭，启用后默认从最多 30 条候选中返回前 5 条，无需重建索引。

### 2026-12-24

升级桌面界面和 Markdown 依赖，修复新版本 API 兼容并清除构建警告。发行流程新增 Linux x64 AppImage 和 macOS Apple Silicon DMG，并提供自包含便携包。[下载与平台说明](docs/releases/release-process.md#其他平台) · [查看更新记录](docs/releases/release-notes.md)

### 2026-12-22

Windows x64 提供安装版、完整便携版和可按需补充本地检索的核心包。[选择下载文件](docs/releases/release-process.md#安装包和便携包)

[写作区](docs/architecture/03-ux-information-architecture-and-workflows.md#写作与审阅) 在切书和关窗前检查正文、细纲的保存状态。窄窗下可以同时查看提交、文件和差异。[查看更新记录](docs/releases/release-notes.md)

## 许可与来源

Novelist 有权授权的原创部分采用 [MIT + NO CLAUDE（MITNC-1.0）](LICENSE)。第 2 条将 Anthropic 及条款列明的关联方等排除在授权范围外。其他用户可依照协议使用、修改、分发和商用。v0.1.1 及更早版本沿用发布时的许可。

本项目源自 [goink](https://github.com/sigpanic/goink) 的 MIT 许可版本，未合并上游变更许可后的代码。上游代码继续适用 MIT 许可。分发时请保留 [LICENSE](LICENSE)、含上游 MIT 全文的 [NOTICE](NOTICE) 及适用的第三方声明，包括[随包模型许可](build/package/bge-small-LICENSE.txt)。
