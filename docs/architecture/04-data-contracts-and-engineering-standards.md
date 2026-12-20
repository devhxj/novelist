# 04 数据、事件与工程约定

[文档导航](README.md) · [运行机制](02-module-architecture-and-boundaries.md)

## 文件与数据库

[AppInitializationOptions](../../src/Novelist.Infrastructure/App/AppInitializationOptions.cs) 区分配置目录和默认数据目录。Windows 下分别使用 `%APPDATA%\novelist` 和 `%LOCALAPPDATA%\novelist`。其他平台按 .NET 的 `ApplicationData` 和 `LocalApplicationData` 解析。配置目录的 `config.json` 指向实际数据目录，路径以 [AppDataDirectoryResolver](../../src/Novelist.Infrastructure/App/AppDataDirectoryResolver.cs) 的结果为准。

| 相对实际数据目录的路径 | 用途 |
|---|---|
| `app_settings.json` | 当前模型选择、审批等应用设置 |
| `llm/config.enc`、`embedding/config.enc` | 模型服务与向量服务配置，按敏感数据处理 |
| `novels/index.json`、`novels/<id>/` | 书架索引和各书工作区 |
| `planning/index.json`、`world/index.json`、`sessions/index.json` | 计划和故事弧等规划数据、世界设定、会话记录 |
| `skills/`、`novels/<id>/skills/` | 用户级与作品级技能 |
| `rag/index.sqlite` | 作品索引和向量状态 |
| `reference-anchor/index.sqlite` | 参考书来源、拆章检查点与预览、材料化任务、材料、观察和标本 |

### 作品文件

- `chapters/NNN.md` 是正文，`outlines/NNN.md` 是本章细纲。章号至少三位。`novelist.md` 保存故事状态。编辑时对照 [FileSystemChapterContentService](../../src/Novelist.Infrastructure/App/FileSystemChapterContentService.cs) 的路径白名单。
- [FileSystemPlanningService](../../src/Novelist.Infrastructure/App/FileSystemPlanningService.cs) 将 `far`、`near`、`next` 映射到作品下的 `plans/大纲.md`、`plans/部纲.md`、`plans/细纲.md`。滚动计划的镜像与逐章细纲分开维护。覆盖度和聊天注入先读本章细纲，缺失或内容为空时再读 `next`。
- [FileSystemSkillCatalogService](../../src/Novelist.Infrastructure/App/FileSystemSkillCatalogService.cs) 按作品、用户、内置的顺序去重，同名时先找到的生效。`SkillPathConventions` 中的显示路径与磁盘解析分开处理。技能文件可参考[内置示例](../../src/Novelist.Infrastructure/BuiltinSkills/next.md)。

目录迁移先复制并保留来源，写入迁移清单。数据库结构变更需验证旧数据与关联。章节方案升级由 [ReferenceCorpusSchemaProvisioner](../../src/Novelist.Infrastructure/App/ReferenceCorpusSchemaProvisioner.cs) 在同一事务中备份方案表并移除过时列。保留方案 ID、来源、原文哈希、确认状态、章节边界及材料化关联，提交后记录清单。旧来源在 UI 中显示为「历史方案」。

## 契约定义

| 领域 | 修改时查阅 |
|---|---|
| 模型、来源格式、故事弧、读者认知、时间线、技能路径 | [NovelistDomainConstants.cs](../../src/Novelist.Contracts/App/NovelistDomainConstants.cs)。模型键按第一个 `/` 分隔服务商键和模型 ID，服务调用使用键，展示使用名称。参考书格式值为 `text` 或 `markdown`。 |
| 拆章与材料化 | [ReferenceMaterializationPayloads.cs](../../src/Novelist.Contracts/App/ReferenceMaterializationPayloads.cs)。可执行模式由 `ReferenceChapterSplitModes.All` 定义。批大小使用 `ReferenceMaterializationBatchSizes.Default`，创建任务时冻结。 |
| 高级素材 | [ReferenceAdvancedMaterialPayloads.cs](../../src/Novelist.Contracts/App/ReferenceAdvancedMaterialPayloads.cs)。层级为 `observation`、`specimen`、`strategy`。分类为 `world`、`style`、`craft`、`technique`、`structure`。变更时同步核对证据、边界和复核状态校验。 |
| 对话与审批 | [ChatPayloads.cs](../../src/Novelist.Contracts/App/ChatPayloads.cs)、[ApprovalPayloads.cs](../../src/Novelist.Contracts/App/ApprovalPayloads.cs) |
| 中文展示 | [NovelistDisplayLabels.cs](../../src/Novelist.App/UI/Localization/NovelistDisplayLabels.cs)。枚举和标识在服务层保持稳定，UI 统一映射。 |

拆章从原始字节计算来源哈希。解码 UTF-8 后移除开头的 BOM，将 CRLF 和 CR 归一为 LF。子代理提交从 1 起的原文行号。宿主按规范化文本中从 0 起的 UTF-16 代码单元计算偏移，正文区间左闭右开。`reference_chapter_index_windows` 存分段检查点，`reference_chapter_split_profiles` 与 `reference_chapter_split_boundaries` 存方案及其章节边界。桌面按页呈现完整边界列表，兼容确认接口最多返回 20 条。

## 事件与审批

| 频道 | 接收方应做的事 |
|---|---|
| `chat:started` | 聊天面板用本次 `RequestId` 绑定 `SessionId` 和 `TurnId` |
| `agent:{turnId}` | 先检查会话和轮次，随后按 `SubTaskId` 将主回复与子任务卡片分开。正文和思考可以合并刷新，工具、审批和终态按序处理。 |
| `chat:session_created`、`chat:title_updated` | 更新会话列表及与当前会话匹配的标题 |
| `file:changed` | 编辑器刷新文件或显示冲突，细纲变更时更新相关缓存和覆盖度。历史页面刷新提交列表。 |
| `novel_import:progress` | 更新作品导入进度、状态和取消入口 |
| `corpus:chapter_split_progress` | 按作品、参考书、请求编号匹配，展示行数、标题数和阶段 |
| `corpus:materialization_progress` | 更新状态栏任务数、制作进度和复核信息 |

同轮事件按序号递增。独立子任务采用工具调用 ID，组合审稿按节点附加 `/memory` 和 `/review`。子任务返回时把末尾序号交还父任务。历史回放展示已记录的工具、子任务、语料用量和压缩结果，不发起新的工具调用。访谈中的 `choices` 围栏使用 JSON 对象和 `options` 字符串数组，解析失败时保留原文。

[ToolApprovalCoordinator](../../src/Novelist.Core/App/ToolApprovalCoordinator.cs) 匹配会话、轮次和一次性审批标识。`manual` 等待作者批准或拒绝，`auto` 只自动批准 `file_edit`。删除记录仍需确认。执行写入时再次检查路径和 `BaselineHash`，拒绝并发覆盖。取消或过期的审批不能复用。

## UI、资源与 NativeAOT

- 组件在 `OnMount` 订阅状态，在 `OnUnmount` 取消请求并释放订阅。跨作品和切页更新需核对请求版本，避免只依赖 `AdoptProps` 触发加载。延迟保存前捕获作品、标签、路径、内容和已保存基线。
- `.awaui` 列表使用稳定 `@key`。用受支持的 `div`、`span` 和 Shadcn 控件。Arc 与 Shadcn 名称冲突时使用别名，别名组件的字符串属性用显式表达式。颜色取自 [app.css](../../src/Novelist.App/Styles/app.css)，自绘表面随主题更新 `PaintVersion`。
- 记录可诊断的错误，并向作者显示中文提示。不得用空异常处理隐藏失败。保护路径沙箱、外部进程权限和 Web 工具的 SSRF 检查。释放文件和 SQLite 连接后再清理测试工作区，必要时清除连接池。
- 五个产品项目启用 `IsAotCompatible`。新 JSON 类型应在所属层的 `JsonSerializerContext` 注册实际使用的输入、输出和集合。保持原有字段名、数据库快照和哈希计算契约。修改后按[发布说明](../releases/release-process.md)检查裁剪和动态代码告警。
