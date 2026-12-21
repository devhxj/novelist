# 语料处理与性能验收

[文档导航](../architecture/README.md) · [操作流程](../architecture/03-ux-information-architecture-and-workflows.md) · [脚本目录](../../scripts/corpus-driven-writing/README.md)

## 必跑项

从仓库根目录在 PowerShell 7 中运行。50K 指调度测试生成的合成字符数，测试不读取用户书稿。[全书拆章](../architecture/02-module-architecture-and-boundaries.md#全书拆章) 按整本参考书分段执行。

```powershell
dotnet restore Novelist.slnx
dotnet restore scripts/corpus-driven-writing/CorpusHarnessHost/CorpusHarnessHost.csproj
./scripts/corpus-driven-writing/test-scale-harness.ps1 -Configuration Release -BenchmarkWorkItems 1000
./scripts/corpus-driven-writing/run-scale-harness.ps1 -Configuration Release
```

1. **存储微基准** 在临时数据库直接验证 1,000 个工作项的预算预留、结果记录与提交。脚本同时运行小规模调度冒烟。
2. **调度性能测试** 使用 `FullPipeline`，覆盖调度器、快照构建、工作线程和模拟分析器。同一工作区避免同时启动多份该测试，以免覆盖相同的数据库、进度和输出。`JobStore` 只测存储性能，请用 `-Output` 单独保存结果。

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
- 2,000,000 字符仅用于明确要求的长时间诊断，独立记录结果，不阻塞常规验收。
- 评估检索效果、可用性或模型质量时，先读[评测数据说明](evaluations/README.md)。真实模型请求可能产生费用，人工标注与自动化指标要分开报告。
