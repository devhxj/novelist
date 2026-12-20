# 语料处理与性能验收

[文档导航](../architecture/README.md) · [操作流程](../architecture/03-ux-information-architecture-and-workflows.md) · [脚本目录](../../scripts/corpus-driven-writing/README.md)

## 三种不同的工作

| 场景 | 输入和执行方式 | 判定目标 |
|---|---|---|
| 作者使用「全书拆章」 | 选中的整本参考书，由代理分段识别标题，宿主校验，作者确认 | 检查章节是否真实、完整，必要时续跑或重新分析 |
| 调度性能测试 | 脚本生成至少 50,000 个字符的合成语料，运行调度器、输入快照构建器、后台工作线程和模拟分析器 | 检查任务是否全部完成、是否重复以及 SQLite 读写延迟和吞吐 |
| 材料化规模测试 | 两本合成参考书，使用预置标题行号、模拟大模型及向量提供方。预热一次，再按默认批大小交替处理两本书，共计时四次 | 检查候选、向量、激活结果、检索和租约是否一致 |

**50K 是自动化测试数据的规模。** 测试脚本不读取作者的小说。实际拆章按[全书区间预算](../architecture/02-module-architecture-and-boundaries.md)执行，不能用性能测试推断模型能否正确识别标题。

## 必跑项

从仓库根目录使用 PowerShell 7。先还原解决方案及独立测试宿主。微基准脚本使用 `--no-restore`，新工作区不能跳过宿主还原。

```powershell
dotnet restore Novelist.slnx
dotnet restore scripts/corpus-driven-writing/CorpusHarnessHost/CorpusHarnessHost.csproj
./scripts/corpus-driven-writing/test-scale-harness.ps1 -Configuration Release -BenchmarkWorkItems 1000
./scripts/corpus-driven-writing/run-scale-harness.ps1 -Configuration Release
```

1. **存储微基准** 在临时数据库直接验证 1,000 项工作项的预算预留、结果记录与提交。脚本同时运行小规模调度冒烟。
2. **调度性能测试** 使用 `FullPipeline`。同一工作区避免同时启动多份该测试，以免覆盖相同的数据库、进度和输出。`JobStore` 仅用于单独定位存储性能问题。

### 调度性能测试的通过条件

以 [run-scale-harness.ps1](../../scripts/corpus-driven-writing/run-scale-harness.ps1) 和 [CorpusHarnessHost](../../scripts/corpus-driven-writing/CorpusHarnessHost) 的实际判定为准。默认参数如下。

| 指标 | 通过条件 |
|---|---|
| 工作负载 | 至少 50,000 个合成字符，多本参考书、多个库和会话绑定 |
| 完整性 | 工作项全部成功，完成记录一致，无重复输出、未清租约、残留预留额度或持久化预算超支 |
| 吞吐 | 每秒至少 20 项 |
| 延迟 | 领取任务 P95 至多 100 ms，任务列表和进度读取 P95 各至多 200 ms，每类至少 30 次测量 |

在 `build/tmp/corpus-driven-writing/` 查看 `scale-50k-progress.json`。结束后检查退出码和 `scale-50k-metrics.json` 中的 `result.passed`，再核对 `pipeline`、任务总数、完成数和延迟。失败时结合 `scale-50k.stderr.log` 与 `scale-50k.stdout.json` 诊断。报告示例见[验收数据](evidence/README.md)。

## 按改动追加验证

- 材料化、索引激活和批处理变更应检查 [ReferenceMaterializationScaleTests](../../tests/Novelist.IntegrationTests/ReferenceMaterializationScaleTests.cs)。全量测试执行功能用例。独立脚本还会启用模拟提供方的吞吐阈值。
- 改动租约、取消或结算逻辑时，运行恢复测试。强制退出后的数据库一致性和实际耗时需要分别核对，过期工作线程不得提交结果。
- 2,000,000 字符仅用于明确要求的长时间诊断，独立记录结果，不阻塞常规验收。只有明确运行该规模并取得对应报告后才能宣称通过。
- 评估检索效果、可用性或模型质量时，先读[评测数据说明](evaluations/README.md)。真实模型请求可能产生费用，人工标注与自动化指标要分开报告。
