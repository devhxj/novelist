# 04. 数据模型、单一真值契约与工程规范

> 本文定义 Novelist 的磁盘与数据库布局、全仓单一枚举与路径真值表、AI Agent 与审批/事件协议，以及 `.NET 11 + AwAUI` 强制编码红线。所有代码审查必须逐条对照本规范。

---

## 1. 磁盘目录与数据存储规范

### 1.1 应用配置与数据目录
```text
<ConfigDirectory>/                      # 系统配置目录（如 %APPDATA%/Novelist）
├── app-config.json                     # 数据目录路径、窗口位置/尺寸、主题、布局、更新检查配置
├── llm-config.json                     # 大模型服务商配置与模型列表（严禁入库 Git）
├── embedding-config.json               # 向量服务配置（API / 内置 ONNX）
└── migration-manifest.json             # Copy-First 迁移记录（保留源目录不删除）

<DataDirectory>/                        # 创作数据根目录（支持安全迁移）
├── novels/
│   └── <novel-id>/                     # 每部作品独立的本地 Git 仓库（LibGit2Sharp 管理）
│       ├── .git/
│       ├── novelist.md                 # 故事当前状态文档（角色现状/主线进展/未解悬念摘要）
│       ├── chapters/
│       │   └── 001.md .. 999999.md     # 章节正文（UTF-8 无 BOM，LF）
│       ├── outlines/
│       │   └── 001.md .. 999999.md     # 章节细纲唯一真值（供作者编辑、AI 审批写入、覆盖度与语料注入消费）
│       ├── plans/
│       │   ├── outline.md              # 全书宏观大纲（兼容读取/迁移既有 大纲.md）
│       │   └── arcs.md                 # 部纲/卷纲（兼容读取/迁移既有 部纲.md）
│       ├── skills/
│       │   └── <name>.md               # 小说级自定义写作技能
│       └── cover.<ext>                 # 作品封面图
├── skills/                             # 用户级自定义技能（逻辑路径 ~/.novelist/skills/<name>.md）
├── reference-anchor/
│   └── index.sqlite                    # 参考语料库（文本树、L1 激活素材、L2 观察/标本、向量、任务状态）
└── novelist.sqlite                     # 作品元数据、设定实体、聊天会话/消息、写作统计、RAG 索引
```

### 1.2 计划真值统一规则（消除三套并行模型）
- **第 `N` 章细纲**：以 `outlines/{N:D3}.md` 为唯一真值文件。
  - `ContentPanel` 的「大纲/细纲」视图必须提供**编辑 + 预览**模式，直接读写 `outlines/{N:D3}.md`（带 `BaselineHash`）。
  - `IChapterCorpusCoverageService` 与 `FileSystemChatSessionService.BuildChapterCorpusInjectionAsync` 在给定 `chapterNumber` 时，**优先读取 `outlines/{chapterNumber:D3}.md`**；仅当该文件不存在或为空时，降级读取 `IPlanningService` 的 `scope="next"` 滚动计划作为兜底。
  - `FileSystemPlanningService.AdvanceChapterPlanAsync` 推进计划时，必须修复重复累加 `near → far` 的缺陷（改为归档当前 `next` 摘要并清空 `next`，不把整份 `near` 重复拼进 `far`）。

---

## 2. 全仓单一真值契约表（严禁散落手写字面量）

以下契约以 `Novelist.Contracts` / `Novelist.Core` 为唯一真值。UI 层通过统一的 `NovelistDisplayLabels` 静态映射类转为中文展示，**严禁在 `.awaui` 中硬编码未受约束的英文字符串**。

| 契约域 | 后端真值（必须严格传入的值） | 中文展示映射 | 历史上出现过的错误值（严禁再犯） |
|---|---|---|---|
| **模型标识 `ModelKey`** | `"{providerKey}/{modelId}"`（**斜杠 `/` 分隔**） | `{ProviderDisplayName} · {ModelName}` | 用冒号 `:` 拆分、或传中文 `ProviderDisplayName`（导致每条聊天和测试连接失败） |
| **LLM 连接测试 `ProviderName`** | `provider.Key`（如 `deepseek`、`zhipu`、`mimo`、`openai`） | `provider.DisplayName`（如“智谱 GLM”） | 传 `provider.Name` 中文展示名 |
| **参考书格式 `SourceKind`** | `"text"` \| `"markdown"` | `纯文本 (TXT)` / `Markdown` | 传 `"txt"`（导致所有 `.txt` 参考书导入抛错） |
| **故事弧类型 `StoryArcType`** | `"main"` \| `"sub"` \| `"character"` \| `"background"` | `主线` / `支线` / `角色弧` / `背景线` | 传 `"subplot"` |
| **故事弧状态 `StoryArcStatus`** | `"active"` \| `"paused"` \| `"completed"` \| `"abandoned"` | `进行中` / `已暂停` / `已完成` / `已废弃` | 裸露英文 |
| **读者认知类型 `ReaderPerspectiveType`** | `"known"` \| `"suspense"` \| `"misconception"`（`misconception` 必填 `related_truth`；`planted_chapter >= 1`） | `已知信息` / `活跃悬念` / `读者误知` | 传 `"mystery"` / `"misunderstanding"` 或 `planted_chapter = 0` |
| **时间线条目类型 `TimelineCategory`** | `"foreshadowing"` \| `"user_directive"` | `伏笔` / `写作指令` | 硬编码仅支持一种、目标章号传 `0` |
| **用户级技能路径 `SkillPath`** | 内置：`/builtin/skills/{name}.md`（只读）<br/>用户：`~/.novelist/skills/{name}.md`<br/>小说：`skills/{name}.md` | `内置` / `用户级` / `本书` | 拼成 `/user/skills/{name}.md` |
| **审批模式 `ApprovalMode`** | `"manual"` \| `"auto"` | `手动审批` / `自动批准编辑` | 仅落盘不读、后端忽略该值 |
| **搜索结果类型 `SearchResult.Type`** | `"chapter"` \| `"content"` \| `"rag"` \| `"character"` \| `"location"` \| `"storyarc"` \| `"timeline"` \| `"reader"` \| `"preference"` | `章节` / `正文` / `语义记忆` / `角色` / `地点` / `故事弧` / `时间线` / `读者视角` / `创作偏好` | 漏掉 `"content"` / `"rag"` / `"reader"` / `"preference"` |
| **语料 12 维 `FeatureFamily`** | 句级：`syntax` / `rhythm` / `sensory` / `emotion` / `rhetoric`<br/>段级：`narrative` / `pov` / `action` / `character` / `commercial`<br/>场景级：`scene` / `trope` | `句法` / `节奏` / `感官` / `情绪` / `修辞` / `叙事功能` / `视角` / `动作` / `人物` / `网文张力` / `场景结构` / `桥段模式` | 幻影值 `interaction` / `hook` / `structure` 或裸露英文键 |
| **复核动作与状态** | 动作：`confirm` / `reject`<br/>状态：`unverified` / `low_confidence` / `confirmed` / `rejected` | 统一用 **「确认入库 / 驳回」**、**「待复核 / 低置信 / 已确认 / 已驳回」** | 混用“拒绝”与“驳回” |

---

## 3. AI Agent、审批与事件流契约

### 3.1 `choices` 访谈选择题协议
- **生产者**：主 Agent 系统提示词约定，每轮最多输出 1 个标准 fenced 代码块：
  ````markdown
  ```choices
  {"options": ["选项一（可附参考书案例说明）", "选项二", "都不满意，换个方向"]}
  ```
  ````
- **消费者（`ChatPanel`）**：
  1. 解析器必须从 `msg.Content` 中剥离合法的 `choices` 代码块（非合法 JSON 时安全回退原文本，不得崩溃）。
  2. 仅对**最后一条**未回答的助手消息将选项渲染为可点击卡片按钮；历史消息中的 `choices` 渲染为已归档只读提示或折叠状态。
  3. 点击任一选项立即作为新一轮用户消息发送；提供「直接开写」常驻逃生门按钮。

### 3.2 子 Agent（`SubTaskId`）事件隔离协议
- `AgentEventPayload` 带有 `SubTaskId` 字段（主 Agent 为 `null`/空，子 Agent `memory` / `review` 为非空任务 ID）。
- **`ChatPanel` 强制规则**：
  - `string.IsNullOrWhiteSpace(ev.SubTaskId)` 的事件写入主回复气泡的 `Thinking` / `Content` / `ToolCalls`。
  - 非空 `ev.SubTaskId` 的事件必须按 `SubTaskId` 归集到独立的**折叠子任务卡片**（标注「记忆检索员」或「章节审稿人」、独立思考与工具明细、独立状态），**严禁**拼接到主回复正文或主思考链。
  - 历史会话加载时，仅将 `AgentType == "main"` 的 `user` / `assistant` 消息作为主气泡，并保留 `eventType == "corpus_usage"`、`eventType == "compression"`、`tool_displays` 与子任务摘要卡片的完整回放。

### 3.3 审批协调器真实执行语义
`ToolApprovalCoordinator` 必须注入 `IAppSettingsService`（或实时读取当前 `ApprovalMode`）：
- **`ApprovalType == "file_edit"`**：
  - 当 `ApprovalMode == "manual"`：挂起等待作者在聊天卡片或 `DiffEditor` 中批准/拒绝；自动弹出 Diff 标签页（支持正文与 `outlines/*.md` 的真实双版本对比）。
  - 当 `ApprovalMode == "auto"`：自动批准执行，仍校验磁盘基线防止并发覆写，落盘后发射 `file:changed` 并在聊天流记录「已自动应用修改（可查看 Diff）」。
- **`ApprovalType == "delete"`（`delete_record`）**：
  - **任何模式下均强制人工确认**，审批卡片明确展示目标表中文名、记录标题/摘要与影响说明，**不得**误提示“已同步打开差异预览”。

### 3.4 进程内事件总线标准频道（`InProcessAppEventBus`）

| 频道名 | 发射方 | 订阅方与必须动作 |
|---|---|---|
| `chat:started` | `FileSystemChatSessionService` | `ChatPanel` 绑定 `SessionId` 与 `TurnId`，解锁取消按钮 |
| `agent:{turnId}` | `FileSystemChatSessionService` | `ChatPanel` 分类处理思考(0)、正文(1)、工具(2)、审批(3)、Token 用量(4)、结束(5)、压缩(6)、错误(7)，严格按 `SubTaskId` 分流 |
| `chat:session_created` / `chat:title_updated` | `FileSystemChatSessionService` | `ChatPanel` 刷新顶栏标题与历史列表 |
| `file:changed` | `EditMafTool` / `IChapterContentService` | `ContentPanel` 同步刷新或触发冲突条，**且若路径为 `outlines/NNN.md` 必同步失效对应章节的 `OutlineContent` 缓存并刷新覆盖度**；`GitHistoryView` 标记需刷新 |
| `novel_import:progress` | `INovelImportRunService` | `NovelDialogs` 实时更新导入阶段、百分比与可取消状态 |
| `corpus:materialization_progress`（Wave 2 新增） | `ReferenceMaterializationWorker` / 统一分析管线 | `StatusBar` 更新实时后台任务数；`CorpusAreaView` 实时刷新进度条与候选计数 |

### 3.5 Agent 工具提示词清理要求
- 修正 `NovelistMafReferenceTools.cs` 中残留的「用于给蓝图 beat 绑定材料」过时描述，统一改为「用于细化扩写与访谈选项质量迁移，不逐句复用原文，不直接写章节」。
- 从 `NovelistMafToolRegistry` 移除无 UI 生产入口的 `ReferenceStyleProfileMafTools`。
- 对齐 `MainAgentPrompt` 的大纲写入指令与 `outlines/NNN.md` 单一细纲真值。

---

## 4. `.NET 11 + AwAUI` 强制编码红线

以下 10 条红线在 Code Review 中拥有一票否决权：

1. **禁止 `AdoptProps` 驱动数据拉取**：子组件监听全局 `AppState` 变化（如弹窗打开、切小说、快捷键、刷新信号）必须采用 `OnMount` 订阅 + `OnUnmount` 释放，或在 `Build()` 渲染路径读取 `State<T>` 后幂等调度，禁止只写在 `AdoptProps` 里。
2. **所有 `@foreach` / `@for` 必须提供稳定 `@key`**：消除全部 `AW4008` 告警，防止列表重排或动态插入时状态错位。
3. **禁止在 `.awaui` 使用未支持的小写 HTML 标签**：使用 `<div>` / `<span>` 与 `AwAUI.Shadcn` 组件（如 `<Button>`、`<AwAUI.Shadcn.Input>`、`<AwAUI.Shadcn.Textarea>`），禁止使用 `<button>` / `<h1>` / `<p>`。
4. **避免 `AwA.Arc` 与 `AwAUI.Shadcn` 命名冲突**：在同时使用 Shadcn 组件的 `.awaui` 文件中，统一用 `@using ArcIcons = AwA.Arc.ArcIcons`、`@using CodeEditor = AwA.Arc.CodeEditor`、`@using DiffEditor = AwA.Arc.DiffEditor`、`@using ArcMarkdown = AwA.Arc.Markdown`。
5. **别名组件的字符串属性用 `@("...")`**：凡经 `@using Alias = ...` 引入的组件，字面量字符串属性统一写 `LanguageId="@("markdown")"`。
6. **异步防抖与延迟操作必须捕获值快照**：如 `ContentPanel` 500ms 防抖保存必须在调度前捕获 `(novelId, tabId, path, content, savedHash)`，严禁在延迟回调里重读 `App.ActiveNovelIdCell.Value`。
7. **禁止吞错的空 `catch`**：任何 `catch` 必须至少做两件事之一：① 上报至 UI（`ErrorCallout` / `Toasts`）或降级标志位；② 写入 `DesktopLaunchLog`。
8. **自绘组件（`DrawingSurface`）必须主题感知**：凡涉及画笔/文字/网格色的 `DrawingSurface` 均需随 `App.IsDarkCell` 变化递增 `PaintVersion` 并从语义色板取值，禁止写死单一主题 Hex。
9. **资源与句柄清理**：所有订阅的 `IDisposable` 必须在 `OnUnmount()` 释放；所有涉及临时 SQLite 的集成测试在 `Dispose()` 删除目录前必须调用 `SqliteConnection.ClearAllPools()`，杜绝 Windows 文件锁 flaky。
10. **安全与隐私边界**：保持 `SafePath`、SSRF 拦截、Copy-First 迁移与 `manifest`；API Key、本地模型、用户创作数据与运行日志永不入仓。
