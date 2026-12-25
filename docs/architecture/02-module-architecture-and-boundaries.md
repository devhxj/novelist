# 02 项目依赖和运行机制

[文档导航](README.md) · [数据与事件契约](04-data-contracts-and-engineering-standards.md)

## 从启动入口查代码

[Program.cs](../../src/Novelist.App/Program.cs) 初始化日志并区分自检与桌面启动。[AwAuiDesktopApplication](../../src/Novelist.App/Desktop/AwAuiDesktopApplication.cs) 读取窗口设置、选择平台与渲染方式，创建 [DesktopAppRuntime](../../src/Novelist.App/Desktop/DesktopAppRuntime.cs)。新增服务时在这个组合根核对依赖、后台任务的启动和释放顺序。

| 项目 | 职责及便于定位的入口 |
|---|---|
| [Novelist.Contracts](../../src/Novelist.Contracts) | 跨层请求、结果、事件载荷和领域常量 |
| [Novelist.Core](../../src/Novelist.Core) | 服务接口、审批协调器、语料领域逻辑、兼容桥接和事件接口 |
| [Novelist.Infrastructure](../../src/Novelist.Infrastructure) | 文件、SQLite、Git、模型客户端、会话持久化、检索和后台处理 |
| [Novelist.Agent](../../src/Novelist.Agent) | Microsoft Agent Framework 的 Harness、工具适配、章节索引分析、画像提取与证据审查、审稿工作流 |
| [Novelist.App](../../src/Novelist.App) | 组合、窗口、平台对话框、界面状态、组件和事件分发 |

Core 引用 Contracts。Agent 和 Infrastructure 分别依赖 Core 与 Contracts，通过接口协作。App 引用其余四个项目。桌面端直接调用服务并订阅 [InProcessAppEventBus](../../src/Novelist.App/Desktop/InProcessAppEventBus.cs)。Core 仍有兼容分发器和序列化测试，新增桌面功能不需要增加桥接方法。

## 文本模型与请求地址

[ModelSelection](../../src/Novelist.App/UI/State/ModelSelection.cs) 读取已启用且配置完整的模型，按已保存的 `SelectedModelKey` 定位选择。仅在第一个 `/` 处分隔供应商和模型 ID。选择落盘后才允许启动拆章，所选模型不可用时由用户重新选择。

[配置服务](../../src/Novelist.Infrastructure/App/FileSystemLlmConfigurationService.cs) 加密保存供应商、地址、协议、模型和能力。首次使用只预设 DeepSeek。已保存的卡片缺少 Base URL 时保持停用，保留密钥和模型。每次读取都解析当前数据目录并核对完整密文，内容相同才复用只读配置和已排序的可用模型列表。[LlmEndpoint](../../src/Novelist.Core/App/LlmEndpoint.cs) 统一构造界面预览、模型列表、测试连接、聊天、风格提取和搜索的请求地址。协议由用户选择，域名不参与判断。

[模型客户端](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.cs) 统一校验配置和非流式回复。对话、拆章、画像和作者包在任务开始时记录模型配置版本。按供应商键将请求起点错开至少 2 秒，等待结束后再次核对该模型的配置和凭据，变化时停止发送。详见[版本与复用](04-data-contracts-and-engineering-standards.md#文本模型版本)。

[动态请求编码](../../src/Novelist.Infrastructure/App/AotJson.cs) 将聊天、连接测试、风格提取和搜索的请求体直接写为 UTF-8。语料特征和技法分析的提示词保留中文原文，省略值为 `null` 的字典字段，保留数组里的 `null`。[在线向量客户端](../../src/Novelist.Infrastructure/App/StandardEmbeddingClient.cs) 每批输入只编码一次，重试时复用同一份请求体。

[流式读取](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.Stream.cs) 对 [Chat Completions](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.Chat.cs)、[Responses](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.Responses.cs) 和 [其余三种协议](../../src/Novelist.Infrastructure/App/NativeStream.cs) 统一检查完成事件和工具参数。每次等待读取完整 SSE 行的时限为 120 秒，处理已收到的事件不占用这段时间。解析每帧后释放 JSON 缓冲区，单独保存后续事件需要的用量、签名和工具内容。正文增量即时显示，整批工具调用通过校验后交给宿主审批和执行。签名只在本轮工具历史中传递。[检测工具](../../src/Novelist.Infrastructure/App/StandardChatCompletionClient.Probe.cs) 使用独立的合成对话，不接入工作区工具。

## 对话与审稿

1. [ChatPanel](../../src/Novelist.App/UI/Components/Chat/ChatPanel.awaui) 发起对话。[FileSystemChatSessionService](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.cs) 组织当前作品、会话和章节上下文，提供主代理或子任务对应的工具集合。
2. [MafChatAgentRunner](../../src/Novelist.Agent/MafChatAgentRunner.cs) 使用 [NovelistHarness](../../src/Novelist.Agent/NovelistHarness.cs) 创建独立运行实例。主对话最多 8 轮模型请求，记忆和审稿各最多 50 轮。工具由宿主提供，Harness 自带的技能发现、文件记忆、自动审批和网页搜索等功能关闭。
3. [ChatTurn](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.ChatTurn.cs) 处理流式正文、工具执行和用量，保存工具结果并按需压缩上下文。取消后保留已经执行的工具记录。回放历史只展示结果。
4. `run_subagent` 可启动 `memory` 或 `review`。选择 `memory_review` 时，[MafSubagentWorkflow](../../src/Novelist.Agent/MafSubagentWorkflow.cs) 先检索记忆，再将原任务与最多 16,000 个 UTF-16 代码单元的检索报告交给审稿人。任一步出错或取消都停止，成功时只把最终报告返回主对话。

两个只读子任务可以查故事记忆、读取作品内容、列出章节和查询设定。工具白名单由会话服务约束，禁止联网、写入和递归委派。[工具执行器](../../src/Novelist.Agent/NovelistMafChatToolExecutor.cs) 只缓存工具名称、说明和参数结构。执行时按名称创建工具，绑定本次作品、会话和审批上下文。

## 全书拆章

[制作页](../../src/Novelist.App/UI/Components/Reference/CorpusAreaView.awaui) 通过 `DesktopAppRuntime.ChapterIndex` 调用 [IReferenceChapterIndexService](../../src/Novelist.Core/App/ReferenceChapterSplitAnalysis.cs)。[SqliteReferenceMaterializationService](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.cs) 检查作品访问范围、文件大小和原文哈希，传入规范化全文。只允许 `agent` 与 `agy` 启动新分析。

| 步骤 | 具体行为 |
|---|---|
| 分段 | [ReferenceChapterIndexAnalyzer](../../src/Novelist.Agent/ReferenceChapterIndexAnalyzer.cs) 先计算全文区间。每段至多 384 个非空行，按 16,000 个 UTF-16 代码单元的行首预算分段。每行预览至多 80 个代码单元，前后各补至多 3 行。超过 512 段时在调用模型前提示按卷导入。 |
| 内部执行 | 每个区间有独立 Harness 会话，最多 5 轮，每轮输出上限 8,192 tokens，提供方设置可进一步限制。`read_lines` 可读取全书连续 1 至 32 行，单次至多 4,096 个字符。`submit_headings` 只接受本段内严格递增的标题行号。 |
| 恢复 | [ChapterIndexStore](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.Checkpoints.cs) 对同一本书的内部任务互斥。按来源、模型配置摘要、推理强度和算法版本复用校验通过的分段。模型运行期间不持有 SQLite 写事务。中断保留已完成段，强制重跑清除分段进度。 |
| 外部执行 | 经作者单独确认后，[AgyChapterAgent](../../src/Novelist.Infrastructure/App/AgyChapterAgent.cs) 在独立临时目录中启动本机 CLI，按段通过标准输入传入带行号的预览，要求沙箱并限制命令、文件、网页与 MCP 工具。每段 CLI 限时 120 秒，宿主限时 135 秒。取消时尝试结束进程树。外部路径不复用内部检查点。 |
| 校验和提交 | 宿主按原文还原标题、正文区间与哈希，检查越界、重复、空章和来源变化。全书校验成功后在同一事务写入预览和边界并清理内部检查点。确认时再次检查原文。 |

章节索引由桌面端启动。兼容桥接只允许确认已有方案，不提供分析启动或外部执行入口。分段遍历保证覆盖全文，语义识别仍可能漏掉标题，必须保留作者核对步骤。

## 人物与作者画像

[画像服务](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationService.Story.cs) 按确认后的章节顺序处理全文。每段最多 12,000 个 UTF-16 代码单元，优先在换行处切分。每段依次完成以下操作。

1. [提取](../../src/Novelist.Agent/ReferenceStoryAnalyzer.cs) 通过 `submit_story_notes` 一次提交人物、事件和写法，每类至多 8 条。[宿主](../../src/Novelist.Infrastructure/App/StoryProfileBuilder.cs) 校验字段和引文的唯一位置。前置事件只能引用此前已审查的记录。
2. [审查](../../src/Novelist.Infrastructure/App/ReviewedStoryNotes.cs) 有候选时，由同一模型的独立 Harness 会话用 `submit_story_review` 一次提交全部判断。缺失、重复或多余的判断都会阻止该段保存。只保留通过项和其余各类的计数。
3. [人物索引](../../src/Novelist.Core/App/StoryCharacterIndex.cs) 按可见证据分配书内编号。称呼和身份短语共同区分同名者。别名揭示后可以合并经历，原编号仍有效。按截止章重放时不读取后面的记录，关系按方向取最近变化。

[前情摘要](../../src/Novelist.Infrastructure/App/StoryProfileBuilder.Memory.cs) 优先选本段提及的人物，预算 4,096 个代码单元。提取和审查各最多 3 轮。可用 `recall_story` 回查已审查的人物或事件，用 `read_story_evidence` 读取证据所在段内的原文。推测动机不加入后续事实摘要。

摘要最多选 5 条事件。最近 3 条进入候选，其余位置优先选与本段相关的旧事，缺额按时间倒序补齐。只为通过审查的起因、行动、后果和引文建立临时[词项索引](../../src/Novelist.Infrastructure/App/ReferenceTermIndex.cs)。中文取相邻双字，每条事件内去重，出现于过半事件的词不参与匹配。旧事至少命中两个不同词，按逆文档频率加权，同分取较近的事件。摘要放不下时优先保留首位人物、最新事件和匹配的旧事。因果关系仍由分析和独立审查判定。

[作者画像](../../src/Novelist.Core/App/ReferenceStoryProfiles.cs) 按特征和标签统计覆盖章节数。同署名对照只比较不同原文的共同写法。主聊天和审稿可用 [get_reference_story_profile](../../src/Novelist.Agent/NovelistMafReferenceTools.cs) 查记录，每页最多 6 条，返回章节和偏移，省略引文。记忆子代理没有此工具。

## 作者包与创作代理

### 从画像提炼写法

[构建服务](../../src/Novelist.Infrastructure/App/AuthorPackService.Build.cs) 按来源 ID 排序，读取 1 至 16 部同署名、原文哈希不同的已发布画像。每次模型请求前重查工作区和来源版本。可复用的书跳过模型请求，见[摘要与版本](04-data-contracts-and-engineering-standards.md#作者包与选择)。

[归纳代理](../../src/Novelist.Agent/AuthorPackAnalyzer.cs) 按原文顺序分页，每页最多 96 条，初次提炼约 14,000 个 UTF-16 代码单元，摘要合并约 18,000 个。每页最多提出 16 条写法，由独立会话审查非空候选。跨书合并只发送已审查写法和书序号。宿主还原证据位置，拒绝证据越界、遗漏整本书或含完整已知引文的结果。专名和手法是否适用仍需人工核对。

### 从写法到正文

[筛选](../../src/Novelist.Contracts/App/AuthorPackPayloads.cs) 同时检查参考来源和强度。[检索](../../src/Novelist.Infrastructure/App/AuthorPackRetrieval.cs) 在各维度内按场景相关性、证据覆盖书数排序，同一名次按强度优先。最多取前 10 条，文本预算约 3,600 个代码单元。优先使用本地 BGE 和 sqlite-vec 计算相似度。不可用时，在已选写法中用当前要求和细纲匹配使用场景与手法，忽略全部候选共有的词。没有有效匹配时沿用证据和强度排序。写法筛选不调用远程向量服务。

普通聊天每轮重新解析选择，写法只加入本次请求。已有作者包选择时跳过常规自动语料引用，选择失效时提示用户。

[整章创作](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.AuthorWriting.cs) 用四个独立 Harness 会话依次规划、起草、审查和修订。每步最多 5 轮，单次请求输出上限 8,192 tokens，阶段结果最多 32,000 个代码单元。四步共用标题、已保存正文、细纲和作品快照，这些材料与要求合计上限 48,000 个代码单元。规划与审查可调用本书只读工具，起草和修订没有工具。关闭风格审查仅在审查阶段省略写法。

[会话服务](../../src/Novelist.Infrastructure/App/FileSystemChatSessionService.ChatTurn.cs) 在阶段开始、工具调用前、工具轮结束及提交前核对工作区、作者包版本与选择、章节身份、正文和细纲。最终只提交一次 `edit`，并沿用创作开始时的正文基线。

## 从参考书到可检索材料

- **登记与确认**　`SqliteReferenceAnchorService` 登记来源。确认方案后的入队操作检查大模型和向量模型可用性。`SqliteReferenceMaterializationRunStore` 保存方案、运行、章节进度和候选。
- **材料化**　`ReferenceMaterializationWorker` 处理章节，生成、判定和向量化材料。同批章节和向量索引共用一次数据库路径解析与表结构检查，各操作使用独立连接和事务。下一批重新读取工作区路径。桌面端激活材料后，由用户单独确认是否进行逐句分析。制作页可查看进度、失败状态和需要复核的候选。
- **摘录定位**　[整章提取](../../src/Novelist.Infrastructure/App/SqliteReferenceMaterializationRunStore.Extraction.cs) 核对当前拆章方案、章节边界和正文哈希。只接收在本章可唯一定位的连续摘录，保存章节点内的 UTF-16 起止偏移。跨轮重复时依次比较置信度和质量分，同分保留先到者。待判定和已复核的候选保留原有决定及证据。旧版句段证据仍可读取。
- **进一步分析**　`SqliteReferenceCorpusAnalysisScheduler` 调度，`ReferenceCorpusAnalysisWorker` 处理特征观察和技法标本。`ReferenceCorpusTechniqueVectorMaintenanceLoop` 负责相关向量维护。工作入队时通过通知唤醒后台服务。[CoordinatedAppInitializationService](../../src/Novelist.App/Desktop/CoordinatedAppInitializationService.cs) 在切换数据目录前停止这些服务，初始化完成后再启动。
- **消费**　`ChapterCorpusCoverageService` 和聊天检索共用可用材料查询。[SqliteReferenceCorpusAnalysisService 的语料包实现](../../src/Novelist.Infrastructure/App/SqliteReferenceCorpusPackageService.cs) 处理观察与标本 JSONL。工作区可见性和当前作品范围贯穿读写。

## 作品检索与版本历史

桌面运行时共享一个 [RerankService](../../src/Novelist.Infrastructure/App/RerankService.cs)。[SearchReranking](../../src/Novelist.Infrastructure/App/SearchReranking.cs) 分别应用候选数和返回数。故事记忆和全局搜索先过滤作品范围与原始相关度，参考书素材先融合去重。重排前复核配置，配置变化或评分失败时沿用原顺序，调用方取消则终止。原文始终来自本地候选，同分时保留原有顺序。关闭时各入口沿用原本的数量和排序。

本地重排首次加载时校验模型和分词器的 SHA-256，复用 ONNX 会话。在线重排需单独同意，复用公网地址检查，禁止自动跳转。请求中 `top_n` 取实际候选数以校验整组索引及分数，最终在本地截取结果。

设置、检索和索引共用 `HybridEmbeddingClient`。[SqliteRagIndexService](../../src/Novelist.Infrastructure/App/SqliteRagIndexService.cs) 管理作品文本片段和 sqlite-vec 向量，同时服务于全书搜索与故事记忆。模型、维度、路径或服务端点变化时需要重建。索引发布将正文片段、向量、配置摘要和就绪状态放在同一事务中，失败时回滚。参考书材料化有独立的运行与向量索引。

[LocalOnnxEmbeddingClient](../../src/Novelist.Infrastructure/App/LocalOnnxEmbeddingClient.cs) 使用 WordPiece 和 `vocab.txt` 为 BGE Small 生成 512 维稠密向量。内置模型每批最多处理 16 段，动态输入只补齐到批内最长序列。从连续的三维输出中只复制每段的 `[CLS]` 向量，再做归一化。进程可用的逻辑处理器超过 12 个时，内置模型的算子线程数限制为 6。桌面关闭时先停止后台工作，再释放共享模型资源。

`GitVersionControlService` 使用 LibGit2Sharp 管理每部作品的本地历史。`GitHistoryView` 和文件审批共用差异显示组件。前者提供只读浏览，后者与审批协调器交互。
