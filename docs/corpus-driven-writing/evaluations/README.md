# 评测数据和工具范围

[语料验收](../development-plan.md) · [覆盖度标定](coverage-threshold-calibration.md)

## 选择评测方式

| 问题 | 合适的证据 |
|---|---|
| 工作项有没有遗漏、重复或超时 | [调度与恢复脚本](../../../scripts/corpus-driven-writing/README.md) |
| 细纲命中的素材对作者是否有用 | [人工标注与覆盖度标定](coverage-threshold-calibration.md) |
| 材料判定与人工判断的差异 | 独立的材料化质量评测，需要模型和标注数据 |
| 已有脱敏评测数据能否被正确校验和汇总 | 下列离线报告命令 |

## 离线报告

从仓库根目录在 PowerShell 7 运行。以下两条命令读取合成的契约样例，分别生成 Markdown 和 JSON 报告。使用 `-Output` 时，目录必须位于 `build/tmp/corpus-driven-writing/` 下。

```powershell
$fixtures = 'tests/Novelist.IntegrationTests/Fixtures/corpus-driven-writing'
./scripts/corpus-driven-writing/run-writing-evaluation.ps1 -Fixture "$fixtures/corpus-writing-evaluation-contract.json" -Output build/tmp/corpus-driven-writing/docs-evaluation -Configuration Release
./scripts/corpus-driven-writing/run-usability-study-evaluation.ps1 -Fixture "$fixtures/corpus-writing-usability-contract.json" -Output build/tmp/corpus-driven-writing/docs-study -Configuration Release
```

- [效果评测样例](../../../tests/Novelist.IntegrationTests/Fixtures/corpus-driven-writing/corpus-writing-evaluation-contract.json) 包含三组查询、候选与采用数据。输出 `corpus-writing-evaluation-report.json` 和同名 Markdown。字段与评分校验见 [CorpusDrivenWritingEvaluationReport.cs](../../../src/Novelist.Infrastructure/App/CorpusDrivenWritingEvaluationReport.cs)。
- [走查样例](../../../tests/Novelist.IntegrationTests/Fixtures/corpus-driven-writing/corpus-writing-usability-contract.json) 使用两名模拟参与者，输出 `corpus-writing-usability-report.json` 和同名 Markdown。成功生成报告时 `acceptance_passed` 仍为 `false`。真人数据至少需要五人，其中至少四人在无提示下完成全部规定任务。详见 [CorpusWritingUsabilityStudyReport.cs](../../../src/Novelist.Infrastructure/App/CorpusWritingUsabilityStudyReport.cs)。

这些工具保留固定的数据字段和任务 ID，供已有数据集复算。若要评估当前桌面的可用性，需要依据[实际操作流程](../../architecture/03-ux-information-architecture-and-workflows.md)重新设计任务。不能把契约样例或旧任务的成绩当作当前桌面的使用效果。

## 材料化质量评测

先使用 `run-materialization-quality-fixture-contract.ps1` 验证标注样例。`run-materialization-quality-evaluation.ps1` 会执行模型健康检查并把候选发送给所选模型，运行前核对提供方、内容授权和费用。仓库内的校准与留出数据为种子样例，只适合检查流程。

人工评测应分离校准集与留出集，记录数据修订号、配置和判定条件。提交报告时只保留规范化标识、哈希、统计量和允许的原因码。不要提交原文、提示词、候选正文、参与者身份或自由文本笔记。
