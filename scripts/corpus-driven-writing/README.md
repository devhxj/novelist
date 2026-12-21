# 语料验证脚本

从仓库根目录在 PowerShell 7 中运行。先按[常规检查](../../docs/corpus-driven-writing/development-plan.md#必跑项)还原测试宿主，运行存储微基准和调度测试。默认输出到 `build/tmp/corpus-driven-writing/` 或系统临时目录。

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
