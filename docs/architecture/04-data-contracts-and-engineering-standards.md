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
| `reference-anchor/index.sqlite` | 参考书来源、拆章检查点与预览、画像、作者包与选择、材料化任务、材料、观察和标本 |

### 重排配置与分数

配置目录中的 `rerank.enc` 独立保存加密的 [RerankConfigPayload](../../src/Novelist.Contracts/App/RerankConfigPayload.cs)，适用于所有作品。模式为 `off`、`onnx` 或 `api`。默认下载目录为配置目录下的 `models/bge-reranker-base-int8/`。数量和超时范围见[检索重排](03-ux-information-architecture-and-workflows.md#检索重排)。在线模式必须设置 `AllowOnline`。

故事记忆和全局语义搜索保留原始 `relevance`，仅成功评分时附带 `rerank_score`。参考书素材保留融合分，在 `ScoreComponents` 中附加 `rerank`。重排分数不写入索引。

### 画像与分段进度

[画像服务](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.Story.cs) 在 `reference_story_profiles` 中为每个确认方案各保留一份草稿和已发布画像。在 `reference_story_notes` 中按版本、章节和原文区间保存已审查记录、排除计数和用量。

- `reviewed-v3-` 分段校验值包含上一段校验值、章节、起止偏移和记录，首段从版本标识起算。续跑只复用连续通过校验的部分，模型或推理配置变化会重建草稿。
- 发布事务先复核完整校验链，再替换旧版。查询只校验截止章内的记录，损坏时拒绝返回，不修改已发布数据。删除私有来源会级联删除画像，移除共享来源后不可查询。
- 已发布的 `reviewed-v2-` 仍可读取，缺省身份短语为空，缺失用量不会补成零。未经审查的画像不参与查询。
- [请求适配器](../../src/Novelist.Agent/ReferenceToolChatClient.cs) 每次成功调用记一次用量。优先取 `total_tokens`，否则将输入和输出相加。重复累计帧取最大值。`ReferenceStoryUsage` 分开保存请求数、报告用量的请求数和已报告的 Token 总数。

### 作者包与选择

[契约](../../src/Novelist.Contracts/App/AuthorPackPayloads.cs) · [服务接口](../../src/Novelist.Core/App/IAuthorPackService.cs) · [SQLite 存储](../../src/Novelist.Infrastructure/App/AuthorPackStore.cs)

| 数据 | 约束 |
|---|---|
| `author_packs` | `novel_id=0` 表示工作区共享。本地包绑定署名、来源、原文哈希、拆章方案和已发布画像版本。更新时在事务中核对来源、所属范围和旧版号。 |
| `author_pack_bindings` | `chapter=0` 表示作品默认。没有单章记录时继承，存在记录但 `pack_id` 为空时停用。移除包时外键置空，保留停用状态。 |
| [author_book_summaries](../../src/Novelist.Infrastructure/App/AuthorPackStore.Summaries.cs) | 每个作用范围和画像版本只保留最近一份单书摘要。摘要独立提交，可跨同范围内的包复用。画像删除或替换时级联清除。 |

复用前核对来源、模型、推理设置和归纳流程版本，再验证内容校验值与证据位置。只有全部单书均复用且有序摘要与上次输出的联合校验值匹配时，才沿用上次跨书归纳。

[导入导出](../../src/Novelist.Infrastructure/App/AuthorPackService.cs) 使用 `.authorpack` 文件，格式为 UTF-8 JSON v1，导入上限 1 MiB。文件包含包名、署名、来源数量、写法和证据位置。书序号从 1 开始，安装时生成新的包 ID。文件不含原书、画像、路径、模型配置、强度或本地数据库标识。格式校验无法核实外部来源。

### 作品文件

- `chapters/NNN.md` 是正文，`outlines/NNN.md` 是本章细纲。章号至少三位。`novelist.md` 保存故事状态。编辑时对照 [FileSystemChapterContentService](../../src/Novelist.Infrastructure/App/FileSystemChapterContentService.cs) 的路径白名单。
- [FileSystemPlanningService](../../src/Novelist.Infrastructure/App/FileSystemPlanningService.cs) 将 `far`、`near`、`next` 映射到作品下的 `plans/大纲.md`、`plans/部纲.md`、`plans/细纲.md`。滚动计划的镜像与逐章细纲分开维护。覆盖度和聊天注入先读本章细纲，缺失或内容为空时再读 `next`。
- [FileSystemSkillCatalogService](../../src/Novelist.Infrastructure/App/FileSystemSkillCatalogService.cs) 按作品、用户、内置的顺序去重，同名时先找到的生效。`SkillPathConventions` 中的显示路径与磁盘解析分开处理。技能文件可参考[内置示例](../../src/Novelist.Infrastructure/BuiltinSkills/next.md)。

目录迁移先复制并保留来源，写入迁移清单。数据库结构变更需验证旧数据与关联。章节方案升级由 [ReferenceCorpusSchemaProvisioner](../../src/Novelist.Infrastructure/App/ReferenceCorpusSchemaProvisioner.cs) 在同一事务中备份方案表并移除过时列。保留方案 ID、来源、原文哈希、确认状态、章节边界及材料化关联，提交后记录清单。旧来源在 UI 中显示为「历史方案」。旧库的 `chapter_batch_size` 白名单通过备份和重建表移除，已有批大小原样保留。

## 文本模型版本

[模型配置](../../src/Novelist.Contracts/App/LlmPayloads.cs) 中的 `chat_url` 仅为兼容字段。请求地址由 `base_url`、`endpoint_type` 和需要时的模型 ID 构造。已保存的配置缺少 `supports_tools` 时按启用读取，界面添加和自动发现的新模型显式关闭工具。

[ModelVersion](../../src/Novelist.Core/App/IChatCompletionClient.cs) 包含两份摘要。公开配置摘要覆盖供应商键、模型 ID、地址、协议、温度、上下文窗口、输出上限、工具、推理等级与能力、视觉能力。拆章进度、画像草稿和单书摘要的复用键包含该摘要及独立的推理强度。调整 [ModelProfile](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.cs) 序列化字段或顺序时需核对已有进度能否复用。密钥摘要只在运行中的任务内比较，不写入进度、日志或会话。

## 契约定义

| 领域 | 修改时查阅 |
|---|---|
| 模型、来源格式、故事弧、读者认知、时间线、技能路径 | [NovelistDomainConstants.cs](../../src/Novelist.Contracts/App/NovelistDomainConstants.cs)。模型键按第一个 `/` 分隔服务商键和模型 ID，服务调用使用键，展示使用名称。参考书格式值为 `text` 或 `markdown`。 |
| 拆章与材料化 | [ReferenceMaterializationPayloads.cs](../../src/Novelist.Contracts/App/ReferenceMaterializationPayloads.cs)。可执行模式由 `ReferenceChapterSplitModes.All` 定义。新任务默认每批 5 章。[重新分组](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationRunStore.Batches.cs) 仅调整排队中或运行中任务的待处理章节，每批允许 1 至 10 章。 |
| 人物与作者画像 | [ReferenceStoryPayloads.cs](../../src/Novelist.Contracts/App/ReferenceStoryPayloads.cs) 定义人物变化、事件、写法、审查计数、用量和进度。[IReferenceStoryProfileService.cs](../../src/Novelist.Core/App/IReferenceStoryProfileService.cs) 定义建立、查询、分析和回查接口。 |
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

- 组件在 `OnMount` 订阅状态，在 `OnUnmount` 取消请求并释放订阅。跨作品和切页更新需核对请求版本，避免只依赖 `AdoptProps` 触发加载。作品变更时清空旧标签、撤销快照、搜索定位和助手草稿。
- 正文和细纲按文件分别延迟保存。[编辑器保存逻辑](../../src/Novelist.App/UI/State/EditorDrafts.cs) 串行执行自动、手动和离开前的保存，每次重新读取标签内容和对应哈希。覆盖冲突时校验作者确认的磁盘版本。切书、关窗和迁移目录前若仍有未保存的文件，返回对应标签。
- `INovelExportService.ExportNovelAsync` 写出成功返回 `true`，取消选择目标返回 `false`。桌面只在写出成功后提示，桥接层维持原有空响应。
- `.awaui` 列表使用稳定 `@key`。用受支持的 `div`、`span` 和 Shadcn 控件。Arc 与 Shadcn 名称冲突时使用别名，别名组件的字符串属性用显式表达式。[主题配置](../../src/Novelist.App/UI/Theme/NovelistTheme.cs) 为窗口、Arc 和 Shadcn 设置语义色，[app.css](../../src/Novelist.App/Styles/app.css) 定义样式与状态色。自绘表面订阅 `PaletteCell`，同一明暗模式下换色也需更新 `PaintVersion`。
- `ui-theme.json` 在本机设置目录保存当前明暗模式、两套最近选择的配色和正文字号。旧文件只有 `dark` 时保留明暗偏好。Arc Markdown 的 `LineHeight` 使用实际行高，例如 16 像素正文配 28 像素行高。
- 工作区三栏首行共用 `.work-bar`，目录与正文底栏共用 `.work-footer`，高度均为 52px。分栏拖动区延续相邻横线。多章标签放在首行工具栏下方。模型设置使用 `.settings-footer` 将操作按钮留在滚动区外。用 [Headless 布局测试](../../tests/Novelist.IntegrationTests/AwAuiHeadlessUiTests.cs) 检查 960 × 640 和 1366 × 860 的实际边界。
- [正文编辑区](../../src/Novelist.App/UI/Components/Content/Manuscript.cs) 使用 AwAUI 多行文本输入，源码与细纲使用 Arc CodeEditor。检索偏移按 Unicode 码点计算，选区需扣除折叠的标题和 CRLF 转换造成的差值。
- 记录可诊断的错误，并向作者显示中文提示。不得用空异常处理隐藏失败。保护路径沙箱、外部进程权限和 Web 工具的 SSRF 检查。释放文件和 SQLite 连接后再清理测试工作区，必要时清除连接池。
- 五个产品项目启用 `IsAotCompatible`。新 JSON 类型应在所属层的 `JsonSerializerContext` 注册实际使用的输入、输出和集合。保持原有字段名、数据库快照和哈希计算契约。修改后按[发布说明](../releases/release-process.md)检查裁剪和动态代码告警。
