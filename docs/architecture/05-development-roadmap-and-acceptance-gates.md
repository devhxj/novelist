# 05 验收要求

[文档导航](README.md) · [开发环境](../build-setup.md) · [语料性能测试](../corpus-driven-writing/development-plan.md) · [发布流程](../releases/release-process.md)

## 合入前的六项检查

| 项目 | 验收要求 |
|---|---|
| G1 构建 | 从根目录执行 `dotnet restore Novelist.slnx`，再执行 `dotnet build Novelist.slnx --no-restore`。无错误，无新增编译或源生成器告警。 |
| G2 全量测试 | `dotnet test Novelist.slnx --no-restore -v minimal` 全量通过。定向测试用于定位问题，最终检查仍跑整套。 |
| G3 业务与安全 | 核对[六项不变量](01-product-design-and-philosophy.md)。重点检查写入审批、磁盘基线、来源隔离、路径和网络限制。存储变更验证升级失败时的回滚及已有数据可用性。 |
| G4 界面 | UI 改动补充 AwAUI.Headless 渲染或交互测试，核对中文显示、切页、空态和失败反馈，保存相关截图或录屏。 |
| G5 性能 | 涉及语料、检索或数据库时，运行 1,000 项存储微基准和 50K 语料调度性能测试。两者分别判定。2M 仅限明确安排的长时诊断。 |
| G6 文档 | 行为、接口、目录或命令变化时同步更新对应指南、开发约定和中英文入口。把验证范围、结果与未验证事项分开记录。 |

[测试工作流](../../.github/workflows/test.yml) 在 Ubuntu 上还原并运行解决方案测试。它监听推送到 `master`、`dev` 和目标为 `master` 的拉取请求。独立调度性能脚本与 Windows 发布验证需要另外运行。

## 改动与测试的对应关系

| 改动范围 | 重点回归 |
|---|---|
| 文本模型 | [配置与协议测试](../../tests/Novelist.IntegrationTests/LlmConfigurationServiceTests.cs) 检查跨实例更新、地址预览、五种协议、工具回传和配置变更。[请求编码测试](../../tests/Novelist.IntegrationTests/AotJsonTests.cs) 核对 UTF-8 字节、空值、嵌套深度和数值精度。[流式请求测试](../../tests/Novelist.IntegrationTests/StandardChatCompletionClientTokenLimitTests.cs) 检查输出限制、静默超时、取消与慢速消费。 |
| 主对话与子代理 | [ChatSessionServiceTests](../../tests/Novelist.IntegrationTests/ChatSessionServiceTests.cs) 检查多工具顺序、轮次上限、取消、会话隔离、子任务事件和审稿交接。[工具测试](../../tests/Novelist.Tests/MafToolRegistryTests.cs) 检查定义复用、作品隔离和工具权限。[ApprovalCoordinatorTests](../../tests/Novelist.Tests/ApprovalCoordinatorTests.cs) 检查过期审批与并发请求。 |
| 全书拆章 | [代理测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.Agent.cs) 覆盖跨段混合标题、单章、目录、非法行号、取消、同书互斥、配置失效和续跑。[存储测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.cs) 验证来源变化及两种旧库结构的备份、回滚和重试。 |
| 人物与作者画像 | [画像测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.Story.cs) 检查原文证据、截止章、作品隔离和同署名对照。[记忆测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.Memory.cs) 检查改名、审查排除、历史回查和事件承接。[界面测试](../../tests/Novelist.IntegrationTests/Wave2CorpusPipelineIntegrationTests.cs) 通过无头渲染核对人物、事件和作者页。 |
| 画像续跑与发布 | [恢复测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.Recovery.cs) 检查同名候选、编号查询、用量统计、旧版读取、损坏分段重算和发布失败时保留原结果。可单独运行 [128 章离线回归](../corpus-driven-writing/evaluations/README.md#画像离线回归)。 |
| 作者包与创作 | [归纳与存储测试](../../tests/Novelist.IntegrationTests/ReferenceBookTests.AuthorPacks.cs) 核对跨书证据、单书复用、缓存损坏重算、取消后续跑、权限、导入导出和选择继承。[筛选测试](../../tests/Novelist.Tests/AuthorPackBindingTests.cs) 核对单书证据、强度与停用。[创作测试](../../tests/Novelist.IntegrationTests/AuthorPackWritingTests.cs) 覆盖普通聊天、四阶段创作、审批、变更冲突、取消和作者包界面。 |
| 材料化与分析 | [迁移测试](../../tests/Novelist.IntegrationTests/ReferenceMaterializationSchemaTests.cs) 验证两种旧批大小约束的移除、数据保留和清单。[运行存储测试](../../tests/Novelist.IntegrationTests/ReferenceMaterializationRunStoreTests.cs) 检查已有方案与任务、逐章进度的关联。[语料集成测试](../../tests/Novelist.IntegrationTests/Wave2CorpusPipelineIntegrationTests.cs) 覆盖全局参考书、预览恢复、后台处理、进度和外部确认界面。 |
| 向量检索 | [EmbeddingSettingsServiceTests](../../tests/Novelist.IntegrationTests/EmbeddingSettingsServiceTests.cs) 和 [RagIndexServiceTests](../../tests/Novelist.IntegrationTests/RagIndexServiceTests.cs) 检查配置、分段、模型切换、取消和 SQLite 事务失败。使用实际权重的验证见[原生自检](../releases/release-process.md)。 |
| 检索重排 | [RerankTests](../../tests/Novelist.IntegrationTests/RerankTests.cs) 检查同意、数量边界、稳定排序、错误响应、超时与取消。无头界面测试检查两项数量独立保存。故事记忆、全局搜索及参考书测试使用离线服务。可在含本地向量模型的自检目录 `runtime/models/bge-reranker-base-int8/` 下放置两个[重排文件](03-ux-information-architecture-and-workflows.md#检索重排)，运行 `--smoke-test --software` 验证真实重排。 |
| 工作区、审批、Git | [无头测试](../../tests/Novelist.IntegrationTests/AwAuiHeadlessUiTests.cs)、[写作流程](../../tests/Novelist.IntegrationTests/Wave1WritingLoopIntegrationTests.cs)、[设定与导航](../../tests/Novelist.IntegrationTests/Wave3UxAndWorldIntegrationTests.cs)、[旧库迁移](../../tests/Novelist.IntegrationTests/LegacyDataMigrationTests.cs)、[版本历史](../../tests/Novelist.IntegrationTests/Wave4PolishAndReleaseIntegrationTests.cs) |
| 依赖、序列化和分发 | 重新发布 Windows x64 NativeAOT，检查 IL 告警、依赖文件和临时工作区冒烟。涉及分包时验证核心包、完整包和组合包。 |

## 验证范围

- [语料调度报告](../corpus-driven-writing/evidence/README.md) 记录合成任务的吞吐、延迟和完整性。画像和创作回归使用模拟模型，真实文风、因果识别和检索质量需[独立评测](../corpus-driven-writing/evaluations/README.md)。
- [原生自检](../releases/release-process.md#自检) 在临时工作区验证发布产物。Windows 安装、升级、卸载以及 Linux 和 macOS 的运行情况需分别在目标环境验证。
- 外部 agy 回归使用模拟进程。真实登录、模型调用和权限验证需另行授权。
