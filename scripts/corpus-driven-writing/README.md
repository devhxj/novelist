# 语料验证脚本

从仓库根目录在 PowerShell 7 中运行。常规必跑项及阈值见[语料性能验收](../../docs/corpus-driven-writing/development-plan.md)。所有工作文件按默认配置写入 `build/tmp/corpus-driven-writing/` 或系统临时目录。

## 常规检查

```powershell
dotnet restore Novelist.slnx
dotnet restore scripts/corpus-driven-writing/CorpusHarnessHost/CorpusHarnessHost.csproj
./scripts/corpus-driven-writing/test-scale-harness.ps1 -Configuration Release -BenchmarkWorkItems 1000
./scripts/corpus-driven-writing/run-scale-harness.ps1 -Configuration Release
```

`test-scale-harness.ps1` 运行隔离冒烟与存储微基准。`run-scale-harness.ps1` 默认使用 `FullPipeline` 和 50,000 个合成字符，覆盖调度、快照构建、工作线程和模拟分析器。查看 `scale-50k-progress.json` 和最终的 `scale-50k-metrics.json`。仅测存储时才选 `-Mode JobStore`，并用 `-Output` 另存指标。

## 追加检查

| 脚本 | 何时运行 |
|---|---|
| [run-recovery-harness.ps1](run-recovery-harness.ps1) | 验证预算预留、模型返回、结果记录、结算中和提交后五个中断点。另测暂停、取消与过期租约的实际耗时。 |
| [run-m2-quantitative-acceptance.ps1](run-m2-quantitative-acceptance.ps1) | 顺序运行恢复和调度测试并汇总。`-SkipScale` 只执行恢复部分。 |
| [run-materialization-scale-gate.ps1](run-materialization-scale-gate.ps1) | 运行材料化规模集成测试，同时检查模拟提供方的吞吐量至少为每秒 20 个候选。 |
| [run-materialization-quality-fixture-contract.ps1](run-materialization-quality-fixture-contract.ps1) | 离线验证校准与留出样例的字段和约束。 |
| [run-materialization-quality-evaluation.ps1](run-materialization-quality-evaluation.ps1) | 使用配置的模型进行质量评测，会发送样例并可能收费。 |
| [run-writing-evaluation.ps1](run-writing-evaluation.ps1)、[run-usability-study-evaluation.ps1](run-usability-study-evaluation.ps1) | 生成脱敏数据集的离线报告，参数和解释见[评测说明](../../docs/corpus-driven-writing/evaluations/README.md)。 |

```powershell
./scripts/corpus-driven-writing/run-recovery-harness.ps1 -Rounds 2 -RuntimeSamples 30 -Configuration Release
./scripts/corpus-driven-writing/run-materialization-scale-gate.ps1 -Configuration Release
./scripts/corpus-driven-writing/run-materialization-quality-fixture-contract.ps1 -Configuration Release
```

## 仅在明确需要时执行的 2M 长时诊断

分别运行调度或材料化诊断。调度脚本的 `-Output` 只改最终报告位置，工作数据库和进度文件仍沿用默认名称，不要与常规测试并发运行。

```powershell
./scripts/corpus-driven-writing/run-scale-harness.ps1 -Configuration Release -MinimumCharacters 2000000 -Output build/tmp/corpus-driven-writing/scale-2m-metrics.json
./scripts/corpus-driven-writing/run-materialization-scale-gate.ps1 -Configuration Release -ScaleCharacters 2000000
```
