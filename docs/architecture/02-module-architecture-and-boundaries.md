# 02. 系统分层、模块划分与服务处置账本

> 本文定义 Novelist（`.NET 11 + AwAUI`）的分层依赖边界、**三大主区 × 八大业务模块（M1–M8）** 的重组蓝图、全仓 32 个领域服务与 3 个后台 Worker 的明确去留账本，以及 AwAUI 响应式状态与事件协同机制。

---

## 1. 五层代码架构与依赖规则

```mermaid
flowchart TB
    App["Novelist.App<br/>AwAUI 窗口宿主 / .awaui 组件 / AppState / DesktopAppRuntime / InProcessAppEventBus"]
    Agent["Novelist.Agent<br/>Microsoft Agent Framework 工具适配（Read / Edit / StoryMemory / Structured / Reference / Web / Subagent）"]
    Infra["Novelist.Infrastructure<br/>文件系统 / SQLite / sqlite-vec / LibGit2Sharp / ONNX / LLM HTTP / 语料管线"]
    Core["Novelist.Core<br/>领域服务接口 / 纯领域规则 / 状态机 / 审批协调器 / 事件总线契约"]
    Contracts["Novelist.Contracts<br/>跨层不可变 DTO / 单一真值枚举与常量"]

    App --> Agent
    App --> Infra
    App --> Core
    App --> Contracts
    Agent --> Core
    Agent --> Contracts
    Infra --> Core
    Infra --> Contracts
    Core --> Contracts
```

### 强制依赖纪律
1. **`Novelist.Contracts` 零外部框架依赖**：只存放不可变 `record` DTO 与**单一真值常量/枚举**（所有枚举键与路径常量必须下沉到此层或 `Novelist.Core`）。
2. **`Novelist.Core` 不依赖 I/O 与 UI**：只放领域接口、状态机、校验器、纯算法（如 `ChapterContentBaselineHash`、`CorpusNeed`、`ToolApprovalCoordinator`）。
3. **`Novelist.Infrastructure` 实现所有持久化与外部调用**：不引用 AwAUI，不直接操作 UI 线程，事件仅通过 `IBridgeEventSink` 发出。
4. **`Novelist.Agent` 只做工具语义适配与参数校验**：严禁直接绕过 `IChapterContentService` / `IApprovalCoordinator` 读写磁盘。
5. **`Novelist.App` 是唯一组合根与 UI 层**：通过 `DesktopAppRuntime` 直接调用强类型服务，通过 `InProcessAppEventBus` 接收异步事件并切回 UI `IDispatcher`。**严禁**在 `.awaui` 中直接实例化 `SqliteConnection`、`HttpClient` 或直接读写用户作品文件。

---

## 2. 功能重组织：三大主区 × 八大业务模块

彻底终结“13 个平级入口 + 职责重叠”的碎片状态，将全产品重组为 **3 个顶层主区** 与 **8 个边界清晰的业务模块（M1–M8）**：

```mermaid
flowchart LR
    Root["Novelist 工作台"] --> Z1["主区一：书籍与写作"]
    Root --> Z2["主区二：语料资产库"]
    Root --> Z3["主区三：系统与设置"]

    Z1 --> M1["M1 作品与书架"]
    Z1 --> M2["M2 计划与正文工作台"]
    Z1 --> M3["M3 AI 对话写作引擎"]
    Z1 --> M4["M4 世界观与叙事设定"]
    Z1 --> M5["M5 全书检索与版本历史"]

    Z2 --> M6["M6 统一语料库<br/>总览 · 制作 · 浏览 · 语料包"]

    Z3 --> M7["M7 个人中心与写作统计"]
    Z3 --> M8["M8 模型、向量、数据与更新设置"]
```

### 模块职责矩阵

| 模块 | 归属主区 | 核心职责 | 核心 UI 入口（`src/Novelist.App/UI/`） | 核心领域服务 |
|---|---|---|---|---|
| **M1 作品与书架** | 书籍 | 作品 CRUD、封面设置、EPUB/TXT/MD 异步导入（含进度与取消）、多格式导出、启动导入恢复 | `Components/Novel/BookshelfView.awaui`<br/>`Components/Novel/NovelDialogs.awaui` | `INovelService`、`INovelImportRunService`、`INovelImportRecoveryService`、`INovelExportService` |
| **M2 计划与正文工作台** | 书籍 | 章节目录（创建/重命名/删除+撤销）、故事状态 `novelist.md`、三层计划（全书大纲/部纲/章节细纲 `outlines/NNN.md`）、多标签编辑（正文/细纲/技能/Diff）、防抖保存与 `BaselineHash` 并发冲突处理 | `Components/Sidebar/SidePanel.awaui`<br/>`Components/Content/ContentPanel.awaui` | `IChapterContentService`、`IPlanningService` |
| **M3 AI 对话写作引擎** | 书籍 | 多轮流式会话、**访谈选择题（`choices` 交互卡片）**、章节细纲覆盖度信号与自动语料注入（+用量卡）、工具调用与**真实生效的审批策略**、子 Agent（`memory`/`review`）折叠卡片隔离、上下文压缩、斜杠技能调用、历史会话完整回放 | `Components/Chat/ChatPanel.awaui`<br/>（拆分 `ChoiceCard`、`ToolApprovalCard`、`SubagentCard` 子组件） | `IChatSessionService`、`IChapterCorpusCoverageService`、`IApprovalCoordinator`、`ISkillCatalogService`、`IStoryMemorySearchService` |
| **M4 世界观与叙事设定** | 书籍（当前书「设定」分组） | 完整 CRUD + 关系边维护 + 状态流转：<br/>① 角色 & 关系图（`Sugiyama`）<br/>② 地点层级 & 空间图（`Sugiyama`）<br/>③ 故事弧 & 节点泳道图<br/>④ 伏笔与写作指令时间线<br/>⑤ 读者认知（已知/悬念/误知）<br/>⑥ 创作偏好（全局/单书）<br/>⑦ 写作技能（内置/用户/单书三层） | `Components/World/*`<br/>`Components/Graphs/*` | `IWorldEntityService`、`IPlanningService`、`IPreferenceService`、`ISkillCatalogService` |
| **M5 全书检索与版本历史** | 书籍（当前书工具） | 全书关键词 + RAG 语义混合搜索（显式展示降级态）并一键精准定位到正文行或具体设定实体；内置 `LibGit2Sharp` 提交历史分页、检索、文件列表与只读 Diff | `Components/Search/SearchPanel.awaui`<br/>`Components/Git/GitHistoryView.awaui` | `IWorkspaceSearchService`、`IVersionControlService` |
| **M6 统一语料资产库** | 语料（跨书全局资产，可按书启用/引用） | 单一语料管线与四视图：<br/>① **总览**：真实对齐的资产统计 + 12 维覆盖度地图<br/>② **制作**：导入参考书 → 章节切分预览/确认 → 后台统一材料化与分析（自动轮询进度） → 候选卡片复核<br/>③ **浏览**：按书/维度/关键词分页筛选 L1 激活素材与 L2 观察/标本（全中文映射）<br/>④ **语料包**：JSONL 导出/合并导入（同时覆盖激活素材与 L2 资产） | `Components/Reference/CorpusAreaView.awaui` | `IReferenceAnchorService`、`IReferenceMaterializationService`、`IReferenceAdvancedMaterialService`、`IReferenceCorpusAnalysisService`（整合后） |
| **M7 个人中心与写作统计** | 设置 / 账户 | 笔名与头像管理、累计字数、连续写作天数、年度 52 周热力图（响应明暗主题重绘） | `Components/Profile/ProfileView.awaui` | `IWritingStatisticsService`、`IAppSettingsService` |
| **M8 系统配置与数据治理** | 设置 | 首次引导初始化（`InitView`）、LLM 多服务商配置/模型发现/连接测试、Embedding（在线 API / 内置 ONNX + `sqlite-vec`）、Copy-First 数据目录迁移（迁移后全局状态重载）、Git 提交身份、索引重建、更新检查与帮助指南 | `Views/InitView.awaui`<br/>`Components/Settings/SettingsDialog.awaui`<br/>`Components/Update/UpdateDialog.awaui`<br/>`Components/Help/HelpDialog.awaui` | `IAppInitializationService`、`IAppSettingsService`、`IPhase15AppSettingsService`、`ILlmConfigurationService`、`IEmbeddingSettingsService`、`IUpdateCheckService` |

---

## 3. 全仓服务与后台 Worker 处置账本（32 服务 + 3 Worker + Legacy Bridge）

为消除“僵尸服务空转、死代码误导开发者”的现状，对 `DesktopAppRuntime.cs` 现有全部组件确立明确的**留 / 并 / 退**处置策略：

### 3.1 保留并补全接线（核心主干，21 个服务 + 1 个主 Worker）

| 服务 / 组件 | 处置 | 需补齐的断链（详见 `05` 路线图） |
|---|---|---|
| `Initialization` | 保留 | 数据目录迁移完成后强制触发 `AppState.ResetAndReloadAfterMigrationAsync()` |
| `Settings` | 保留 | 补齐 `SaveAvatarAsync`、`SetChatPanelWidthAsync`；将 `ApprovalMode` 注入后端审批决策链路 |
| `Phase15Settings` | 保留 | 补齐可拖拽分栏后的 `SaveLayoutSettingsAsync` 持久化 |
| `Novels` | 保留 | 书架新建/导入后同步刷新封面 |
| `Chapters` | 保留 | 补齐章节重命名 UI（`UpdateChapterTitleAsync`）、章节细纲 `outlines/NNN.md` 可编辑与缓存失效 |
| `Preferences` | 保留 | 补齐 UI 编辑（`UpdatePreferenceAsync`）与搜索支持 |
| `World` | 保留 | 补齐角色性格编辑、角色/地点关系边 CRUD UI、地点父级设置 |
| `Planning` | 保留 | 补齐弧线/节点/时间线/读者视角编辑与状态流转；统一 `outlines/NNN.md` 与 `ChapterPlan(next)` 真值；修复 `AdvanceChapterPlanAsync` 重复累加 bug |
| `Llm` | 保留 | 修复测试连接传 `p.Key`；保存后通知 `ChatPanel` 刷新模型列表；补齐 `DiscoverModelsAsync` 与自定义服务商管理 |
| `Embedding` | 保留 | 保持现有在线 API / 内置 ONNX / `sqlite-vec` 检测 |
| `Skills` | 保留 | 修复用户级路径 `~/.novelist/skills/`；补齐删除自定义技能 UI（`DeleteSkillAsync`） |
| `Search` | 保留 | 补充检索 `ReaderPerspectives` 与 `Preferences`；补齐 `"content"`/`"rag"` 中文标签；修 UTF-16 行号偏移 |
| `Export` | 保留 | 保持现有导出弹窗与过滤器 |
| `WritingStats` | 保留 | 修复热力图主题切换重绘 |
| `StoryMemory` | 保留 | 持续由 Agent `search_story_memory` 消费 |
| `NovelImport` / `NovelImportRecovery` | 保留 | 补齐按钮防连点、订阅 `novel_import:progress` 进度与取消、导入弹窗展示前不抢切页面、中文错误码映射 |
| `UpdateCheck` | 保留 | 解决 `SettingsDialog` 与 `UpdateDialog` 并发保存覆盖 `DismissedVersion` 的竞态 |
| `VersionControl` | 保留 | 补齐分页加载与自动刷新 |
| `Approvals` | 保留 | 注入 `IAppSettingsService` 使 `ApprovalMode` 真实生效；区分 `file_edit` 与 `delete` 审批展示 |
| `Chat` | 保留 | 修复模型键解析、切换小说重置会话、子 Agent `SubTaskId` 隔离、`choices` 渲染、历史完整回放、订阅 `chat:title_updated` 与 Token 统计 |
| `ChapterCorpusCoverage` | 保留 | 优先读当前章 `outlines/NNN.md`；展示逐 beat 缺口与补书建议；响应语料变更自动 `refresh: true` |
| `MaterializationWorker` | 保留为主 Worker | 绑定进度事件至 `StatusBar` 实时计数，并在 Wave 2 中承接或串联统一 L2 产出 |

### 3.2 合并与统一接线（语料域收口，4 个服务 + 2 个 Worker）

| 服务 / 组件 | 当前问题 | 目标处置方案 |
|---|---|---|
| `ReferenceAnchors` + `ReferenceMaterialization` | 存在 v1 `CreateAnchorAsync` 与 v2 `RegisterMaterializationSourceAsync` 双入口；`.txt` 传参不匹配；`SelectedReferenceAnchorIdsCell` 未接入检索 | 统一导入入口走 `RegisterMaterializationSourceAsync`（允许无当前小说时以全局/公共域导入）；修复 `"text"` 映射；明确跨书语料作用域规则 |
| `ReferenceCorpusAnalysis` + `ReferenceAdvancedMaterials` + `ReferenceAdvancedMaterialPipeline` + `ReferenceCorpus` | 制作页只跑 L1 `MaterializationWorker`，导致总览计数、L2 高级素材、语料包全部读空表 | **Wave 2 统一闭环**：材料化激活后自动触发（或由统一任务流水线串联）L2 观察/技法标本产出，总览卡片同时清晰展示「激活素材 / 特征观察 / 技法标本」，语料包导出完整覆盖激活素材 + 观察 + 标本 |
| `AnalysisWorker` & `TechniqueVectorMaintenanceLoop` | 无任务时高频空转轮询 SQLite | 改为事件唤醒（有入队任务才活跃，空闲时进入长休眠等待信号），并在统一管线收口后合并调度职责 |

### 3.3 明确清理 / 物理退场（已退役能力，6 个僵尸模块）

| 组件 | 现状 | 处置要求（Wave 2 执行） |
|---|---|---|
| `FileSystemNarrativePatternExtractionService`（1,954 行） | 无 DI 注册、无 UI、无 Agent 调用 | 物理移除实现与接口（保留历史迁移表结构不删用户旧库数据） |
| `StyleSamples` (`IStyleSampleService`) | 0 UI、0 Agent 调用 | 从 `DesktopAppRuntime` 解绑并物理清理（2026-08-31 已定稿并入语料通道） |
| `StyleSkillExtraction` (`IStyleSkillExtractionService`) | 0 UI、0 Agent 调用 | 从 `DesktopAppRuntime` 解绑并物理清理 |
| `ReferenceCorpusGovernance` (`IReferenceCorpusGovernanceService`) | 0 UI、0 Agent 调用 | 从 `DesktopAppRuntime` 取消默认实例化（按需仅保留测试或随清理评估） |
| `ReferenceStyleProfiles` (`IReferenceStyleProfileService`) | 0 UI 入口，仅挂了永远返回空的 Agent 工具 | 从 `NovelistMafToolRegistry` 移除死工具并从 `DesktopAppRuntime` 解绑，避免误导 Agent 空调用 |
| `BridgeDispatcher` / `BridgeOperationGate` (`Novelist.Core/Bridge/`) | Photino 已彻底删除，仅剩旧单元测试引用 | 评估保留 `IBridgeEventSink` + `BridgeErrorCodes` + `BridgeRequestException`（重命名为通用应用事件/错误边界），逐步清退无用的 JSON-RPC `BridgeDispatcher` |

---

## 4. AwAUI 响应式状态与跨模块协同规范

本次审计暴露的最隐蔽架构问题是 **AwAUI `AdoptProps` 响应式断链**（导致设置页空白、编辑作品空白、快捷键失效、切章不刷覆盖度、侧栏不刷新）。特确立以下强制状态架构：

### 4.1 状态分层
1. **全局共享状态（`AppState`，通过 `Context.Provide` 注入）**：只存放跨面板共享的 `State<T>` 信号：
   - 导航与会话上下文：`ViewModeCell`、`ActiveZoneCell`（`"books"` / `"corpus"` / `"settings"`）、`ActiveBookSubViewCell`、`ActiveNovelIdCell`、`ActiveTabIdCell`
   - 主题与布局：`IsDarkCell`、`SidebarWidthCell`、`ChatPanelWidthCell`
   - 跨模块失效版本号（Revision Signals）：`ChapterListVersionCell`、`LlmModelsVersionCell`、`CorpusVersionCell`、`PlanVersionCell`、`GitHistoryVersionCell`
   - 后台运行指示：`ActiveBackgroundJobsCountCell`
   - 跨面板跳转意图：`NavigationIntentCell`（封装目标面板 + `EntityId` / `FilePath` + `MatchOffset` + `MatchLength` + 一次性消费序号 `Nonce`）
2. **页面局部状态（`[State]` 字段）**：表单草稿、分页游标、加载态、当前列表数据，完全封装在各 `.awaui` 组件内部。

### 4.2 强制响应式规则（彻底杜绝 `AdoptProps` 陷阱）
- **禁止**在 `AdoptProps` 中编写「检测 `AppState` 某个 `State<T>` 是否变化并触发异步加载」的逻辑！因为 `AdoptProps` 仅在**父组件重建该子组件节点时**才会执行，若父组件未读取该 `State<T>`，子组件的 `AdoptProps` **永远不会被调用**。
- **正确做法（二选一）**：
  1. **事件驱动订阅（推荐用于弹窗打开、快捷键、跨模块刷新信号）**：在 `OnMount()` 中订阅 `InProcessAppEventBus` 或 `AppState` 暴露的 `event Action` / `State<T>` 订阅句柄，并在 `OnUnmount()` 中 `Dispose()` 解除订阅。
  2. **构建期读取 + 异步副作用调度**：若某状态本身参与 `Build()` 渲染（例如 `App.ShowSettingsCell.Value`、`App.ActiveNovelIdCell.Value`、`App.ActiveTabIdCell.Value`），则在 `Build()` 渲染路径中读取该 `State<T>.Value` 建立依赖追踪，并在值相对 `_lastObservedValue` 变化时，通过 `Dispatcher.Post(...)` 调度一次幂等异步加载。

### 4.3 关键跨模块联动协议

| 触发动作 | 必须联动的模块与动作 |
|---|---|
| 切换小说（`SelectNovelAsync`） | 重置 `EditorTabs`、`ChatPanel`（清空当前会话并恢复目标小说的 `LastSessionId`）、`SearchPanel` 结果、`NavigationIntent`、刷新章节/设定/覆盖度 |
| 保存 LLM 配置（`SettingsDialog`） | 递增 `LlmModelsVersionCell` → `ChatPanel` 自动重新加载可用模型列表并校正 `SelectedModelKey` |
| 迁移数据目录（`SettingsDialog`） | 在 `RunExclusiveAsync` 完成后执行 `AppState.ReloadAfterDataDirMigrationAsync()`：关闭全部标签、清空缓存、重拉作品列表与配置、重启后台 Worker |
| AI 写入 `outlines/NNN.md` 或用户保存细纲 | 发出 `file:changed` → `ContentPanel` 立即失效对应章节标签的 `OutlineContent` 缓存；递增 `PlanVersionCell` → `ChatPanel` 自动以 `refresh: true` 重算本章覆盖度 |
| 语料材料化/复核/导入完成 | 递增 `CorpusVersionCell` → `SidePanel`、`CorpusAreaView` 与 `ChatPanel`（重算覆盖度）同步刷新；`StatusBar` 实时更新 `ActiveBackgroundJobsCountCell` |
| 点击全局搜索结果 | 写入一次性 `NavigationIntentCell` → 目标视图消费后：正文标签自动切回 `"content"` 模式并滚动高亮；实体视图自动选中并高亮/滚动到目标卡片（图谱模式下同步聚焦节点） |
