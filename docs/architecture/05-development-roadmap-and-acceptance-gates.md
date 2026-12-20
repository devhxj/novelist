# 05 验收与后续验证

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
| 主对话与子代理 | [ChatSessionServiceTests](../../tests/Novelist.IntegrationTests/ChatSessionServiceTests.cs) 检查多工具顺序、轮次上限、取消、会话隔离、子任务事件和审稿交接。[ApprovalCoordinatorTests](../../tests/Novelist.Tests/ApprovalCoordinatorTests.cs) 检查过期审批与并发请求。 |
| 全书拆章 | [代理测试](../../tests/Novelist.IntegrationTests/ReferenceMaterializationChapterSplitTests.Agent.cs) 覆盖跨段混合标题、单章、目录、非法行号、取消、同书互斥、配置失效和续跑。[存储测试](../../tests/Novelist.IntegrationTests/ReferenceMaterializationChapterSplitTests.cs) 验证来源变化及两种旧库结构的备份、回滚和重试。 |
| 材料化与分析 | [运行存储测试](../../tests/Novelist.IntegrationTests/ReferenceMaterializationRunStoreTests.cs) 检查已有方案与任务、逐章进度的关联。[语料集成测试](../../tests/Novelist.IntegrationTests/Wave2CorpusPipelineIntegrationTests.cs) 覆盖全局参考书、预览恢复、后台处理、进度和外部确认界面。 |
| 向量检索 | [EmbeddingSettingsServiceTests](../../tests/Novelist.IntegrationTests/EmbeddingSettingsServiceTests.cs) 和 [RagIndexServiceTests](../../tests/Novelist.IntegrationTests/RagIndexServiceTests.cs) 检查配置、分段、模型切换、取消和 SQLite 事务失败。使用实际权重的验证见[原生自检](../releases/release-process.md)。 |
| 工作区、审批、Git | [无头测试](../../tests/Novelist.IntegrationTests/AwAuiHeadlessUiTests.cs)、[写作流程](../../tests/Novelist.IntegrationTests/Wave1WritingLoopIntegrationTests.cs)、[设定与导航](../../tests/Novelist.IntegrationTests/Wave3UxAndWorldIntegrationTests.cs)、[迁移和历史](../../tests/Novelist.IntegrationTests/Wave4PolishAndReleaseIntegrationTests.cs) |
| 依赖、序列化和分发 | 重新发布 Windows x64 NativeAOT，检查 IL 告警、依赖文件和临时工作区冒烟。涉及分包时验证核心包、完整包和组合包。 |

## 最近一次本地验收

2026-12-20，Windows x64，.NET 11。构建无警告、无错误。单元测试 233 项、集成测试 857 项，全部通过。1,000 项微基准与[调度性能测试](../corpus-driven-writing/evidence/README.md)通过。全书拆章和审稿的模型交互使用模拟客户端。

NativeAOT 发布通过默认渲染和软件渲染自检。已验证便携核心包独立启动和组合包文件一致性。本次便携核心包为 17.28 MiB，包含 Small 和 ONNX 运行库的完整包为 36.48 MiB。安装程序已编译。此记录只描述本次验证，后续改动按实际输出刷新。

## 仍需单独验证

- 在干净的 Windows 环境实际安装、升级及卸载，核对现有工作区。
- 在有合法授权的运行环境验证 agy 登录、外部模型响应和权限。当前测试覆盖模拟进程和用户确认。
- 在相应系统验证 Linux 和 macOS 的发布产物。Windows 自检不能证明其他平台已通过。
- 用有权处理的标注数据评测覆盖度和召回质量。模拟任务吞吐、离线模型样例及报告格式测试各有自己的验证范围。
