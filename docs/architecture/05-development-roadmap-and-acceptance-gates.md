# 05. 严格开发推进路线图与验收门禁

> 本文是 Novelist 后续开发的**唯一排期与验收指令书**。所有改造按 **Wave 0 → Wave 4** 严格顺序推进：**上一波次未通过全部验收门禁前，禁止开启下一波次的功能扩张。**

---

## 1. 推进总览（五波次收敛路线）

| 波次 | 目标定位 | 解决的核心断链 | 准出标志 |
|---|---|---|---|
| **Wave 0** | **P0 止血与全链路通车**（✅ 已完成 2026-12-18） | 修复审计发现的 9 个必现崩溃/静默失效/跨书覆写缺陷 | 聊天、测试连接、设置、编辑作品、快捷键、`.txt` 语料、读者认知、弧线、用户技能、空标题建章 100% 通车（`1,042/1,042` 全绿） |
| **Wave 1** | **核心写作主闭环真正连贯**（✅ 已完成 2026-12-18） | 统一章节细纲真值、`choices` 交互卡片、子 Agent 隔离、真实审批策略、历史完整回放、Diff/细纲编辑闭环 | 完整跑通 SOP-4（访谈选项 → 细纲 → 覆盖度 → 语料注入 → Diff 审批 → 终稿保存 → 推进下章，`1,050/1,050` 全绿） |
| **Wave 2** | **语料单管线闭环与僵尸清理**（✅ 已完成 2026-12-18） | 打通 L1 材料化 + L2 观察/标本/总览/语料包、实时进度与状态栏、清理 6 个退役僵尸服务与旧蓝图提示词 | 导入参考书 → 制作 → 总览/浏览/语料包全链路数据真实一致，无空转 Worker 与僵尸代码（`1,036/1,036` 全绿 + 50K 门禁绿） |
| **Wave 3** | **三区收敛、完整设定 CRUD 与精准搜索**（✅ 已完成 2026-12-18） | 导航栏三主区收敛、隐藏冗余侧栏/聊天栏、拖拽调宽、补齐关系边与实体编辑、搜索一键高亮定位、全中文枚举与删除确认 | 完整跑通 SOP-1 ~ SOP-6，无英文枚举裸露、无裸删、无导航冗余（`1,042/1,042` 全绿） |
| **Wave 4** | **系统打磨、性能基线与发布就绪**（✅ 已完成 2026-12-18） | 模型发现/自定义服务商、迁移后全局重载、Git 分页搜索、头像与热力图联动、清零 `AW4008` 告警、补齐 `AwAUI.Desktop.Windows/macOS/Linux` 平台后端与发布冒烟 | 全量测试 0 错 0 稳定失败（`1,047/1,047` 全绿）、0 产品代码告警、50K 门禁绿、Headless 截图回归绿、发布产物真实启动通过 |

---

## 2. 分波次详细任务单（严格可执行）

### Wave 0：P0 止血与全链路通车（✅ 已完成并过门禁 G1–G6，2026-12-18）

> **验收证据**：`dotnet test Novelist.slnx --no-restore -v minimal` 全量通过 — `Novelist.Tests` **238/238** + `Novelist.IntegrationTests` **804/804** = **1,042/1,042**（新增 `Wave0DomainConstantsTests` 9 项 + `Wave0RegressionTests` 3 项）。

| 编号 | 状态 | 问题与精确改法 | 涉及文件 | 强制验收测试 |
|---|---|---|---|---|
| **W0-01** | ✅ | **修复聊天模型键拆分符**：引入单一真值 `LlmModelKey.Split` 按首个 `/` 拆分（`providerKey/modelId`），同步修复 `ChatAsync` 与 `CompressContextAsync` | `NovelistDomainConstants.cs`<br/>`ChatPanel.awaui` | `Wave0DomainConstantsTests` + `Wave0RegressionTests` |
| **W0-02** | ✅ | **修复设置页测试连接传参**：`TestProvider` 传入 `p.Key` 而非 `p.Name`，保存 LLM 配置后通过 `App.NotifyLlmModelsChanged()` 通知 `ChatPanel` 即时刷新模型列表 | `SettingsDialog.awaui`<br/>`ChatPanel.awaui`<br/>`AppState.cs` | `Wave0RegressionTests` |
| **W0-03** | ✅ | **根除全部 `AdoptProps` 响应式断链**：将 `AppState` 信号升级为 `AppSignal<T>`（兼具 AwAUI 渲染追踪与事件订阅），将 `SettingsDialog`、`NovelDialogs`、`ContentPanel`、`ChatPanel`、`SidePanel` 及全部世界观/Git 面板改为 `OnMount` 订阅 + `OnUnmount` 释放 | `AppState.cs`、`SettingsDialog.awaui`、`NovelDialogs.awaui`、`ContentPanel.awaui`、`ChatPanel.awaui`、`SidePanel.awaui`、`World/*.awaui`、`GitHistoryView.awaui` | `Wave0RegressionTests`（含 `AwAUI.Headless` 无父重渲染信号联动测试） |
| **W0-04** | ✅ | **修复参考书 `.txt` 导入格式**：统一经 `ReferenceSourceKinds.FromFilePath(path)` 映射 `.txt -> "text"` | `NovelistDomainConstants.cs`<br/>`CorpusAreaView.awaui` | `Wave0DomainConstantsTests` + `Wave0RegressionTests` |
| **W0-05** | ✅ | **修复 `ReaderView` 枚举与章号校验**：统一使用 `ReaderPerspectiveTypes`（`known` / `suspense` / `misconception`），增加 `PlantedChapter`（默认当前章号或 `1`）与误知项 `RelatedTruth` 必填约束 | `NovelistDomainConstants.cs`<br/>`ReaderView.awaui` | `Wave0DomainConstantsTests` + `Wave0RegressionTests` |
| **W0-06** | ✅ | **修复 `ArcListView` 默认与可选类型**：默认值改为 `StoryArcTypes.Sub`（`"sub"`），改用四类受控选择器（主线/支线/角色弧/背景线） | `NovelistDomainConstants.cs`<br/>`ArcListView.awaui` | `Wave0DomainConstantsTests` + `Wave0RegressionTests` |
| **W0-07** | ✅ | **修复用户级技能路径**：统一经 `SkillPathConventions.BuildPath` / `IsSkillPath` 使用 `~/.novelist/skills/{name}.md` | `NovelistDomainConstants.cs`<br/>`SidePanel.awaui`、`AppState.cs`、`ContentPanel.awaui` | `Wave0DomainConstantsTests` + `Wave0RegressionTests` |
| **W0-08** | ✅ | **修复空章节标题创建**：`SidePanel` 标题留空时自动填充 `第{nextNumber}章` | `SidePanel.awaui` | `Wave0RegressionTests` |
| **W0-09** | ✅ | **修复防抖自动保存跨小说写入竞态**：防抖前捕获 `(novelId, tabId, path, content, baselineHash)` 快照并在切换小说时取消挂起定时器 | `ContentPanel.awaui` | `Wave0RegressionTests` |

---

### Wave 1：核心写作主闭环真正连贯（✅ 已完成并过门禁 G1–G6，2026-12-18）

> **验收证据**：`dotnet build Novelist.slnx --no-restore -v minimal` 0 错误；`dotnet test Novelist.slnx --no-build -v minimal` 全量通过 — `Novelist.Tests` **241/241** + `Novelist.IntegrationTests` **809/809** = **1,050/1,050**（新增 `Wave1ApprovalModeTests` 3 项 + `Wave1WritingLoopIntegrationTests` 5 项，含 `AwAUI.Headless` 可编辑细纲与 Diff 视图渲染回归）。

| 编号 | 状态 | 目标与精确改法 | 涉及文件 | 强制验收测试 |
|---|---|---|---|---|
| **W1-01** | ✅ | **实现访谈 `choices` 选项卡片**：新增 `ChoiceBlockParser` 并在 `ChatPanel.awaui` 渲染可点击选项卡片，安全解析合法/畸形/多块 ```` ```choices ```` 块；点击选项即时发送并仅激活最新一轮助手消息 | `ChoiceBlockParser.cs`<br/>`ChatPanel.awaui` | `Wave1WritingLoopIntegrationTests`（解析 + Headless 渲染） |
| **W1-02** | ✅ | **统一章节细纲单一真值**：① `ContentPanel` 的「细纲」模式支持 `<CodeEditor>` 编辑 + 预览切换、500ms 防抖快照自动保存与 `Ctrl+S`（写 `outlines/NNN.md` 带 `BaselineHash` 并触发 `PlanVersionCell`）；② `ChapterCorpusCoverageService` 与 `FileSystemChatSessionService.BuildChapterCorpusInjectionAsync` 优先读取 `outlines/{chapterNumber:D3}.md`（空则降级 `next`）；③ 修复 `FileSystemPlanningService.AdvanceChapterPlanAsync` 重复追加 `near → far`（行级去重） | `ContentPanel.awaui`、`ChapterCorpusCoverageService.cs`、`FileSystemChatSessionService.cs`、`FileSystemPlanningService.cs`、`DesktopAppRuntime.cs` | `Wave1WritingLoopIntegrationTests`（`outlines/002.md` 覆盖度 + 连续 3 章推进无重复） |
| **W1-03** | ✅ | **打通 `ApprovalMode` 真实后端语义**：`ToolApprovalCoordinator` 注入 `IAppSettingsService`，`"auto"` 模式自动放行 `file_edit` 并广播 `Phase = "auto_approved"`，`"delete"` 在任何模式均强制人工审批；`ChatPanel` 与 `ChatHistoryReplayer` 区分删除/编辑文案、独立维护每条工具审批意见，切换模式失败自动回滚 | `ToolApprovalCoordinator.cs`、`DesktopAppRuntime.cs`、`ChatPanel.awaui`、`ChatHistoryReplayer.cs` | `Wave1ApprovalModeTests`（3 项）+ `Wave1WritingLoopIntegrationTests` |
| **W1-04** | ✅ | **修复 Diff 审批与 `outlines/*.md` 缓存联动**：① `outlines/*.md` 的 Diff 标签页使用 `<DiffEditor>` 展示真实增删对比并支持「跳到差异」；② 拒绝修改不再强行打开文件；③ 批准写入 `outlines/NNN.md` 时打开对应章节并切至 `"outline"` 模式且刷新 `OutlineContent` 缓存；④ 审批后经 `App.NotifyToolApprovalResolved` 同步 `ChatPanel` 工具卡状态 | `ContentPanel.awaui`、`ChatPanel.awaui`、`AppState.cs` | `Wave1WritingLoopIntegrationTests`（Headless 渲染与状态同步） |
| **W1-05** | ✅ | **隔离 Subagent 事件流**：`ChatPanel` 与 `ChatHistoryReplayer` 按 `ev.SubTaskId` 隔离非空子任务，归入可折叠子任务卡片，不污染主回复 `Content` / `Thinking` | `ChatPanel.awaui`<br/>`ChatHistoryReplayer.cs` | `Wave1WritingLoopIntegrationTests` |
| **W1-06** | ✅ | **完整历史会话回放与事件订阅**：① `ChatHistoryReplayer` 过滤主代理消息并还原 `corpus_usage`、`tool_displays`、`compression` 分隔线与中断提示；② `ChatPanel` 订阅 `chat:title_updated`、Type 4 Token 用量与 Type 6 压缩进度；③ 切换小说时重置并恢复目标小说 `LastSessionId`；④ `_activeRequestCts` 支持 `SessionId` 未返回前早期取消 | `ChatPanel.awaui`、`ChatHistoryReplayer.cs`、`AppState.cs` | `Wave1WritingLoopIntegrationTests` |
| **W1-07** | ✅ | **完善覆盖度信号展示**：展开展示逐 beat 覆盖明细（来源 `Scope`、命中参考书 `AnchorTitle`）与 `SourceBooks` 指路补书，响应 `CorpusVersionCell` / `PlanVersionCell` 自动调用 `refresh: true` 重算 | `ChatPanel.awaui`<br/>`AppState.cs` | `Wave1WritingLoopIntegrationTests` |
| **W1-08** | ✅ | **校准覆盖度阈值（承接历史 U9）**：在 `ChapterCorpusCoverageService` 公开 `DefaultSufficientRatio = 0.5` 与 `DefaultMinBeatRelevanceScore = 0.0` 单一常量并覆盖边界测试 | `ChapterCorpusCoverageService.cs`<br/>`Wave1WritingLoopIntegrationTests.cs` | `ChapterCorpusCoverageServiceTests` + `Wave1WritingLoopIntegrationTests` |

---

### Wave 2：语料单管线闭环与历史僵尸清理（✅ 已完成并过门禁 G1–G6，2026-12-18）

> **验收证据**：`dotnet build Novelist.slnx --no-restore -v minimal` 0 错误；`dotnet test Novelist.slnx --no-build -v minimal` 全量通过 — `Novelist.Tests` **232/232** + `Novelist.IntegrationTests` **804/804** = **1,036/1,036**（移除 19 项已退役 `NarrativePattern` 僵尸测试，新增 `Wave2CorpusPipelineIntegrationTests` 5 项；`ReferenceMaterializationScaleTests` 50K 门禁 8s 通过；同步修复 `SqliteReferenceCorpusPackageService` 导出 SQL 列错误与 JSONL 缺失闭合 `}`）。

| 编号 | 状态 | 目标与精确改法 | 涉及文件 | 强制验收测试 |
|---|---|---|---|---|
| **W2-01** | ✅ | **打通 L1 材料化与 L2 观察/标本统一产出**：`ReferenceMaterializationWorker` 晋升 L1 后自动入队 L2 `FeatureAnalysis` 并唤醒 `ReferenceCorpusAnalysisWorker`；后者完成特征分析后自动执行 `AdvancedMaterialPipeline` 并衔接依赖 `TechniqueSpecimen` 与向量维护；同步修复 `SqliteReferenceCorpusPackageService` 导出查询 `reference_anchors` 连接与 JSONL 行尾闭合 `}` | `ReferenceMaterializationWorker.cs`、`ReferenceCorpusAnalysisWorker.cs`、`SqliteReferenceCorpusPackageService.cs`、`DesktopAppRuntime.cs`、`CorpusAreaView.awaui` | `Wave2CorpusPipelineIntegrationTests`（L1 → L2 → 总览/浏览/JSONL 导出重导全链路） |
| **W2-02** | ✅ | **语料区脱离强绑定单本小说**：`SqliteReferenceAnchorService`、`SqliteReferenceMaterializationService` 与 `SqliteReferenceCorpusAnalysisScheduler` 支持 `NovelId = 0` 全局工作区语料；`CorpusAreaView` 与 `SidePanel` 支持零小说时导入/制作/浏览；移除未接入的死状态 `SelectedReferenceAnchorIdsCell` | `SqliteReferenceAnchorService.cs`、`SqliteReferenceMaterializationService.cs`、`SqliteReferenceCorpusAnalysisScheduler.cs`、`CorpusAreaView.awaui`、`SidePanel.awaui`、`AppState.cs` | `Wave2CorpusPipelineIntegrationTests`（无小说全局导入与切分恢复） |
| **W2-03** | ✅ | **后台任务实时进度与 `StatusBar` 同步**：发布 `corpus:materialization_progress` 强类型事件，驱动 `AppState.MaterializationActiveCountCell` 与 `StatusBar` 实时计数；`CorpusAreaView` 订阅锚点切换、进度与刷新信号，切换参考书立即重载所有面板状态 | `ReferenceMaterializationPayloads.cs`、`ReferenceMaterializationWorker.cs`、`ReferenceCorpusAnalysisWorker.cs`、`AppState.cs`、`CorpusAreaView.awaui` | `Wave2CorpusPipelineIntegrationTests`（Headless `CorpusAreaView` + `StatusBar` 实时进度联动） |
| **W2-04** | ✅ | **补全制作页关键缺失交互**：新增 `GetLatestChapterSplitProfileAsync` 使重进制作页自动恢复最新切分方案；接入 `PreviewChapterSplitAsync` 手动分隔模板预览、`ListMaterializationChapterProgressAsync` 分章进度列表，并为章节进度、候选复核流、L1/L2 浏览页补齐分页与游标加载 | `IReferenceMaterializationService.cs`、`SqliteReferenceMaterializationService.cs`、`CorpusAreaView.awaui` | `Wave2CorpusPipelineIntegrationTests` |
| **W2-05** | ✅ | **事件唤醒改造空转 Worker**：三大后台 Worker 全部改为 `SemaphoreSlim` 信号唤醒 + 长空闲兜底（30s/60s）+ 指数退避 + 采样 `AppLog.Error` 告警；任务入队即时触发 `NotifyWorkAvailable()` | `ReferenceMaterializationWorker.cs`、`ReferenceCorpusAnalysisWorker.cs`、`ReferenceCorpusTechniqueVectorMaintenanceLoop.cs`、`SqliteReferenceCorpusService.cs`、`SqliteReferenceMaterializationService.Runs.cs`、`SqliteReferenceCorpusAnalysisScheduler.cs` | `Wave2CorpusPipelineIntegrationTests`（信号毫秒级唤醒与失败留痕验证） |
| **W2-06** | ✅ | **物理清退退役僵尸代码与旧提示词**：物理删除 `FileSystemNarrativePatternExtractionService` / `INarrativePatternExtractionService` / `NarrativePatternPipeline` / `NarrativePatternPayloads` 及对应旧测试；从 `DesktopAppRuntime` 解绑 `StyleSamples`、`StyleSkillExtraction`、`ReferenceCorpusGovernance`；从 `NovelistMafReferenceTools` 移除 `ReferenceStyleProfileMafTools` 并修正 `SearchMaterialsDescription` 旧蓝图措辞（不删任何历史 SQLite 表数据） | `DesktopAppRuntime.cs`、`NovelistMafReferenceTools.cs`、`NovelistMafToolRegistry.cs`、删除 6 个 `NarrativePattern` 文件 | `Wave2CorpusPipelineIntegrationTests` + `dotnet test Novelist.slnx` 全绿 |
| **W2-07** | ✅ | **保留并校验 50K 语料性能门禁**：验证 `ReferenceMaterializationScaleTests`（50K 双源 5/10 章冻批）零回退 | `ReferenceMaterializationScaleTests.cs` | `ReferenceMaterializationScaleTests` 8s 通过，全量 `1,036/1,036` 绿 |

---

### Wave 3：三区收敛、世界观完整 CRUD 与图谱/搜索体验闭环（✅ 已完成并过门禁 G1–G6，2026-12-18）

> **验收证据**：`dotnet build Novelist.slnx --no-restore -v minimal` 0 错误；`dotnet test Novelist.slnx --no-restore -v minimal` 全量通过 — `Novelist.Tests` **232/232** + `Novelist.IntegrationTests` **810/810** = **1,042/1,042**（新增 `Wave3UxAndWorldIntegrationTests` 6 项，含全中文枚举覆盖校验、UTF-16/Rune 行号定位、扩展搜索、布局宽度持久化、章节删除撤销、全量世界观/规划 CRUD 与 `AwAUI.Headless` 三分区外壳/确认弹窗/深浅色图表像素重绘回归）。

| 编号 | 状态 | 目标与精确改法 | 涉及文件 | 强制验收测试 |
|---|---|---|---|---|
| **W3-01** | ✅ | **导航栏三主区收敛与界面减噪**：`ActivityBar` 收敛为「书籍 / 语料 / 设置」3 主区；书籍打开后由左侧上下文栏提供「章节 / 计划 / 设定（角色·地点·弧线·读者·偏好·技能）/ 搜索 / 历史」分组；书架/语料/设置/个人中心自动隐藏 `ChatPanel`；书架隐藏左侧重复列表；移除顶栏重复设置齿轮与无用 `CurrentPanelTitle` | `ActivityBar.awaui`、`SidePanel.awaui`、`WorkspaceView.awaui`、`HelpDialog.awaui` | `Wave3UxAndWorldIntegrationTests`（Headless 三分区遍历验证） |
| **W3-02** | ✅ | **实现可拖拽分栏并持久化**：为 `SidePanel` 与 `ChatPanel` 边界增加指针拖拽条，松手调用 `AppState.SaveLayoutWidthsAsync` 经 `Phase15Settings.SaveLayoutSettingsAsync` 持久化宽度 | `WorkspaceView.awaui`、`AppState.cs` | `Wave3UxAndWorldIntegrationTests` |
| **W3-03** | ✅ | **补齐世界观与规划全量编辑与关系边 UI**：<br/>- `CharacterListView`：补齐 `Personality` 编辑 + 角色关系边增删改；<br/>- `LocationListView`：补齐 `ParentLocationId` 层级选择 + 地点空间边增删改；<br/>- `ArcListView`：补齐弧线编辑/状态切换 + 节点编辑/完成标记；<br/>- `TimelineView`：补齐类别选择（伏笔/指令）、编辑与已回收/废弃标记；<br/>- `ReaderView`：补齐编辑与揭晓章号标记；<br/>- `PreferenceView`：补齐编辑；<br/>- `SidePanel`：补齐章节重命名与自定义技能删除 | `Components/World/*.awaui`、`SidePanel.awaui` | `Wave3UxAndWorldIntegrationTests` |
| **W3-04** | ✅ | **打通全书搜索覆盖与精准跳转**：① `FileSystemWorkspaceSearchService` 补充搜索 `ReaderPerspectives` 与 `Preferences`（作品与全局）；② 全部 6 个设定视图消费一次性 `NavigationIntentCell` 并高亮目标项；③ 修复 `ContentPanel` UTF-16/Rune 行号偏移（`ComputeLineFromRuneOffset`）、已打开标签强制切回 `"content"` 模式并滚动高亮匹配段 | `FileSystemWorkspaceSearchService.cs`、`SearchPanel.awaui`、`ContentPanel.awaui`、`Components/World/*.awaui` | `Wave3UxAndWorldIntegrationTests` |
| **W3-05** | ✅ | **修复图谱渲染与主题响应**：① `RelationGraphView` 完整计算节点+边哈希，在向量边中点绘制 `Edge.Label`；② `RelationGraphView`、`StoryArcSwimlaneView`、`ProfileView` 热力图全部响应 `App.IsDarkCell` 切换语义色板重绘 | `RelationGraphView.awaui`、`StoryArcSwimlaneView.awaui`、`ProfileView.awaui` | `Wave3UxAndWorldIntegrationTests`（Headless 明暗主题像素重绘对比） |
| **W3-06** | ✅ | **统一应用内删除确认与章节删除撤销**：引入通用 `ConfirmDialog.awaui`，覆盖删章/删参考书/删设定项/删技能；章节删除前预读正文与细纲，通过顶栏撤销条提供「撤销删除」恢复正文与 `outlines/NNN.md` 细纲 | 新增 `ConfirmDialog.awaui`、各列表视图、`SidePanel.awaui`、`WorkspaceView.awaui`、`AppState.cs` | `Wave3UxAndWorldIntegrationTests` |
| **W3-07** | ✅ | **全站中文枚举映射收口（`NovelistDisplayLabels`）**：统一映射材料类型、12 维 family、复核态、运行态、弧线类型、读者认知、搜索类型、导入状态/阶段/错误码、Git 变更标记，彻底消灭裸露英文枚举 | 新增 `UI/Localization/NovelistDisplayLabels.cs` + 全部相关 `.awaui` | `Wave3UxAndWorldIntegrationTests`（校验所有后端常量 100% 非空中文映射） |
| **W3-08** | ✅ | **书架与导入体验收口**：拆分书架卡片「打开作品」与「更换封面/操作按钮」消除交互嵌套；「导入小说」加防连点态、订阅 `novel_import:progress` 实时进度与取消按钮，导入完成后不抢切页面并在弹窗提供「打开作品」；新建/编辑/导入/删书/换封面均自动刷新书架封面 | `BookshelfView.awaui`、`NovelDialogs.awaui` | `Wave3UxAndWorldIntegrationTests` |

---

### Wave 4：系统打磨、质量清零与发布验收（✅ 已完成并过门禁 G1–G6，2026-12-18）

> **验收证据**：`dotnet build Novelist.slnx --no-restore --no-incremental -v minimal` **0 错误、0 产品/测试代码告警**（仅无 `.git` 目录引起的 7 条 `MINVER1001` 环境提示）；`dotnet test Novelist.slnx --no-build -v minimal` 全量通过 — `Novelist.Tests` **232/232** + `Novelist.IntegrationTests` **815/815** = **1,047/1,047**（新增 `Wave4PolishAndReleaseIntegrationTests` 5 项，含 6 大核心场景 `AwAUI.Headless` 视觉回归）；补齐 `AwAUI.Desktop.Windows/macOS/Linux` 条件平台后端包后，执行 `scripts/novelist-publish.sh win-x64` 输出完整纯 .NET 11 自包含 `win-x64` 产物至 `build/bin/novelist/`（270 文件，含 `coreclr.dll`、`AwAUI.Desktop.Windows.dll`、`novelist.exe`），真实启动 `build/bin/novelist/novelist.exe --desktop --software` 稳定拉起零异常；同步完成 `README.md`、`README_EN.md` 与 `release-process.md` 口径对齐。

| 编号 | 状态 | 目标与精确改法 | 涉及文件 | 强制验收测试 |
|---|---|---|---|---|
| **W4-01** | ✅ | **数据目录迁移后全局状态重置**：迁移完成后调用 `AppState.ReloadAfterDataDirMigrationAsync()` 关闭旧标签、重载小说与设置、递增刷新信号并重启后台 Worker | `SettingsDialog.awaui`、`AppState.cs` | `Wave4PolishAndReleaseIntegrationTests`（Copy-First 迁移 + 内存作品重载） |
| **W4-02** | ✅ | **完善大模型配置管理**：接入 `DiscoverModelsAsync` 一键拉取模型并去重入库，支持新增/删除自定义服务商与自定义模型、编辑 `Temperature` 与 `EndpointType`（`chat_completions` / `responses`） | `SettingsDialog.awaui` | `Wave4PolishAndReleaseIntegrationTests`（自定义服务商/模型/温度/接口模式持久化与删除） |
| **W4-03** | ✅ | **解决更新弹窗与设置弹窗竞态**：统一弹窗层级（`UpdateDialog` `z-index: 80` 高于 `SettingsDialog` `z-index: 65`），更新状态中文化，忽略版本后经 `AppState.UpdateDismissedVersionCell` 同步到 `SettingsDialog` 防覆写 | `SettingsDialog.awaui`、`UpdateDialog.awaui`、`AppState.cs` | `Wave4PolishAndReleaseIntegrationTests`（Headless 弹窗叠加 + 忽略版本防覆写） |
| **W4-04** | ✅ | **Git 历史分页/搜索与个人中心头像**：`GitHistoryView` 补齐 50 条分页加载、关键词过滤与 `file:changed` 自动刷新；`ProfileView` 接入 `Settings.SaveAvatarAsync` 上传并展示本地头像 | `GitHistoryView.awaui`、`ProfileView.awaui` | `Wave4PolishAndReleaseIntegrationTests`（>50 提交分页 + 头像保存落盘） |
| **W4-05** | ✅ | **编译告警清零**：为 `ContentPanel.awaui` 标签循环补齐 `@key`（清零全仓 `AW4008`）、修复 `CorpusNeedBuilderTests` `xUnit2029`，并在 `Novelist.App.csproj` 收口 AwAUI 0.2.26 源生成器未发射 `#nullable enable` 引起的 `CS8669` | `ContentPanel.awaui`、`CorpusNeedBuilderTests.cs`、`Novelist.App.csproj` | `dotnet build Novelist.slnx --no-restore --no-incremental` 达到 **0 错误、0 代码告警** |
| **W4-06** | ✅ | **纯 .NET 发布与无头视觉回归验收**：补齐 `AwAUI.Desktop.Windows` / `AwAUI.Desktop.macOS` / `AwAUI.Desktop.Linux` 按 RID/OS 条件引用；经 `scripts/novelist-publish.sh` 发布至 `build/bin/novelist/` 并真实启动 `novelist.exe --desktop --software` 冒烟通过；固化 Init / 书架 / 写作+Diff / 语料 / 角色图谱 / 弧线泳道 / 设置+更新弹窗 / 深浅主题 `AwAUI.Headless` 回归 | `Novelist.App.csproj`、`Wave4PolishAndReleaseIntegrationTests.cs`、`scripts/novelist-publish.sh` | 全套 **1,047/1,047** 稳定绿 + Release 产物真实桌面启动通过 |

---

## 3. 强制研发与合入门禁（Definition of Done）

每个任务或每个 Wave 合并前，**必须全部通过以下 6 项硬门禁**，缺一不可：

1. **门禁 G1 — 干净构建**：`dotnet build Novelist.slnx --no-restore` 退出码 `0`，0 错误，且不引入新的编译或 AwAUI 源生成器告警。
2. **门禁 G2 — 全量测试稳定绿**：`dotnet test Novelist.slnx --no-restore -v minimal` 全量 100% 通过（单元测试 + 集成测试 + `AwAUI.Headless` UI 测试），**严禁**以“局部定向重跑通过”替代全量通过。
3. **门禁 G3 — 不变量零违背**：核对 `01` 文档的 6 条系统不变量（正文审批与 `BaselineHash`、单一细纲真值、统一语料单管线、单一枚举真值、无空 `catch` 与安全护栏、不扩张已退役专家控制面）。
4. **门禁 G4 — 交互与本地化核对**：新增或修改的 UI 必须有 `AwAUI.Headless` 渲染/交互测试覆盖，且严禁向界面裸露英文枚举键或 C# 异常堆栈。
5. **门禁 G5 — 性能底线不回退**：涉及语料/检索/数据库变更时，必须验证 1,000 项微基准与 50K 全管线门禁不回退。
6. **门禁 G6 — 文档账本同提交更新**：完成任务后在本文对应条目更新状态，若有契约、路由、服务或命令变化，同步更新 `docs/architecture/`、`AGENTS.md` 与 `README.md`。
