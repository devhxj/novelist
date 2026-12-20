# 02 项目依赖和运行机制

[文档导航](README.md) · [数据与事件契约](04-data-contracts-and-engineering-standards.md)

## 从启动入口查代码

[Program.cs](../../src/Novelist.App/Program.cs) 初始化日志并区分自检与桌面启动。[AwAuiDesktopApplication](../../src/Novelist.App/Desktop/AwAuiDesktopApplication.cs) 读取窗口设置、选择平台与渲染方式，创建 [DesktopAppRuntime](../../src/Novelist.App/Desktop/DesktopAppRuntime.cs)。新增服务时在这个组合根核对依赖、后台任务的启动和释放顺序。

| 项目 | 职责及便于定位的入口 |
|---|---|
| [Novelist.Contracts](../../src/Novelist.Contracts) | 跨层请求、结果、事件载荷和领域常量 |
| [Novelist.Core](../../src/Novelist.Core) | 服务接口、审批协调器、语料领域逻辑、兼容桥接和事件接口 |
| [Novelist.Infrastructure](../../src/Novelist.Infrastructure) | 文件、SQLite、Git、模型客户端、会话持久化、检索和后台处理 |
| [Novelist.Agent](../../src/Novelist.Agent) | Microsoft Agent Framework 的 Harness、工具适配、章节索引分析器和审稿工作流 |
| [Novelist.App](../../src/Novelist.App) | 组合、窗口、平台对话框、界面状态、组件和事件分发 |

Core 引用 Contracts。Agent 和 Infrastructure 分别依赖 Core 与 Contracts，通过接口协作。App 引用其余四个项目。桌面端直接调用服务并订阅 [InProcessAppEventBus](../../src/Novelist.App/Desktop/InProcessAppEventBus.cs)。Core 仍有兼容分发器和序列化测试，新增桌面功能不需要增加桥接方法。

## 对话与审稿

1. [ChatPanel](../../src/Novelist.App/UI/Components/Chat/ChatPanel.awaui) 发起对话。[FileSystemChatSessionService](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.cs) 组织当前作品、会话和章节上下文，提供主代理或子任务对应的工具集合。
2. [MafChatAgentRunner](../../src/Novelist.Agent/MafChatAgentRunner.cs) 使用 [NovelistHarness](../../src/Novelist.Agent/NovelistHarness.cs) 创建独立运行实例。主对话最多 8 轮模型请求，每个只读子任务最多 50 轮。工具由宿主提供，Harness 自带的技能发现、文件记忆、自动审批和网页搜索等功能关闭。
3. [ChatTurn](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.ChatTurn.cs) 处理流式正文、工具执行和用量，保存工具结果并按需压缩上下文。取消后保留已经执行的工具记录。回放历史只展示结果。
4. `run_subagent` 可启动 `memory` 或 `review`。选择 `memory_review` 时，[MafSubagentWorkflow](../../src/Novelist.Agent/MafSubagentWorkflow.cs) 先检索记忆，再将原任务与最多 16,000 个 UTF-16 代码单元的检索报告交给审稿人。任一步出错或取消都停止，成功时只把最终报告返回主对话。

两个只读子任务可以查故事记忆、读取作品内容、列出章节和查询设定。工具白名单由会话服务约束，禁止联网、写入和递归委派。主代理的工具执行仍经过 [NovelistMafChatToolExecutor](../../src/Novelist.Agent/NovelistMafChatToolExecutor.cs) 和宿主安全检查。

## 全书拆章

[制作页](../../src/Novelist.App/UI/Components/Reference/CorpusAreaView.awaui) 通过 `DesktopAppRuntime.ChapterIndex` 调用 [IReferenceChapterIndexService](../../src/Novelist.Core/App/ReferenceChapterSplitAnalysis.cs)。[SqliteReferenceMaterializationService](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.cs) 检查作品访问范围、文件大小和原文哈希，传入规范化全文。只允许 `agent` 与 `agy` 启动新分析。

| 步骤 | 具体行为 |
|---|---|
| 分段 | [ReferenceChapterIndexAnalyzer](../../src/Novelist.Agent/ReferenceChapterIndexAnalyzer.cs) 先计算全文区间。每段至多 384 个非空行，按 16,000 个 UTF-16 代码单元的行首预算分段。每行预览至多 80 个，前后各补至多 3 行。超过 512 段时在调用模型前提示按卷导入。 |
| 内部执行 | 每个区间有独立 Harness 会话，最多 5 轮，每轮输出上限 8,192 tokens，提供方设置可进一步限制。`read_lines` 可读取全书连续 1 至 32 行，单次至多 4,096 个字符。`submit_headings` 只接受本段内严格递增的标题行号。 |
| 恢复 | [ChapterIndexStore](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.Checkpoints.cs) 对同一本书的内部任务互斥。按来源、模型、推理配置和算法版本复用校验通过的分段。模型运行期间不持有 SQLite 写事务。中断保留已完成段，强制重跑清除分段进度。 |
| 外部执行 | 经作者单独确认后，[AgyChapterAgent](../../src/Novelist.Infrastructure/App/AgyChapterAgent.cs) 在独立临时目录中启动本机 CLI，按段通过标准输入传入带行号的预览，要求沙箱并限制命令、文件、网页与 MCP 工具。每段 CLI 限时 120 秒，宿主限时 135 秒。取消时尝试结束进程树。外部路径不复用内部检查点。 |
| 校验和提交 | 宿主按原文还原标题、正文区间与哈希，检查越界、重复、空章和来源变化。全书校验成功后在同一事务写入预览和边界并清理内部检查点。确认时再次检查原文。 |

章节索引由桌面端启动。兼容桥接只允许确认已有方案，不提供分析启动或外部执行入口。分段遍历保证覆盖全文，语义识别仍可能漏掉标题，必须保留作者核对步骤。

## 从参考书到可检索材料

- **登记与确认**　`SqliteReferenceAnchorService` 登记来源。确认方案后的入队操作检查大模型和向量模型可用性。`SqliteReferenceMaterializationRunStore` 保存方案、运行、章节进度和候选。
- **材料化**　`ReferenceMaterializationWorker` 处理章节，生成、判定和向量化材料。激活成功后衔接特征分析。制作页可查看进度、失败状态和需要复核的候选。
- **进一步分析**　`SqliteReferenceCorpusAnalysisScheduler` 调度，`ReferenceCorpusAnalysisWorker` 处理特征观察和技法标本。`ReferenceCorpusTechniqueVectorMaintenanceLoop` 负责相关向量维护。工作入队时通过通知唤醒后台服务。[CoordinatedAppInitializationService](../../src/Novelist.App/Desktop/CoordinatedAppInitializationService.cs) 在切换数据目录前停止这些服务，初始化完成后再启动。
- **消费**　`ChapterCorpusCoverageService` 和聊天检索共用可用材料查询。[SqliteReferenceCorpusAnalysisService 的语料包实现](../../src/Novelist.Infrastructure/App/SqliteReferenceCorpusPackageService.cs) 处理观察与标本 JSONL。工作区可见性和当前作品范围贯穿读写。

## 作品检索与版本历史

设置、检索和索引共用 `HybridEmbeddingClient`。[SqliteRagIndexService](../../src/Novelist.Infrastructure/App/SqliteRagIndexService.cs) 管理作品文本片段和 sqlite-vec 向量，同时服务于全书搜索与故事记忆。模型、维度、路径或服务端点变化时需要重建。索引发布将正文片段、向量、配置摘要和就绪状态放在同一事务中，失败时回滚。参考书材料化有独立的运行与向量索引。

[LocalOnnxEmbeddingClient](../../src/Novelist.Infrastructure/App/LocalOnnxEmbeddingClient.cs) 为 BGE Small 使用 WordPiece，为 BGE-M3 读取 XLM-R 的 `tokenizer.json`。只使用稠密向量。桌面关闭时先停止后台工作，再释放共享模型资源。

`GitVersionControlService` 使用 LibGit2Sharp 管理每部作品的本地历史。`GitHistoryView` 和文件审批共用差异显示组件。前者提供只读浏览，后者与审批协调器交互。
