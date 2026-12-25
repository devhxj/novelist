# 评测数据和工具范围

[语料验收](../development-plan.md) · [覆盖度标定](coverage-threshold-calibration.md)

## 选择评测方式

| 问题 | 合适的证据 |
|---|---|
| 工作项有没有遗漏、重复或超时 | [调度与恢复脚本](../../../scripts/corpus-driven-writing/README.md) |
| 重名、长时间离场和后文揭示会不会影响已读章节的查询 | [画像离线回归](#画像离线回归) |
| 细纲命中的素材对作者是否有用 | [人工标注与覆盖度标定](coverage-threshold-calibration.md) |
| 材料判定与人工判断的差异 | 独立的材料化质量评测，需要模型和标注数据 |
| 已有脱敏评测数据能否被正确校验和汇总 | 下列离线报告命令 |

## 画像离线回归

从仓库根目录运行以下命令。测试使用合成正文、预置标题行、模拟模型响应、实际 Harness 会话和临时 SQLite 库，无需配置在线模型。

```powershell
dotnet test tests/Novelist.IntegrationTests/Novelist.IntegrationTests.csproj --filter 'FullyQualifiedName~NamesakesAcross128Chapters'
```

[128 章用例](../../../tests/Novelist.IntegrationTests/ReferenceBookTests.Recovery.cs) 为两位「阿七」分别保存船夫与药师的经历。截止到第 126 章，用「沈舟」查不到船夫。第 127 章揭示真名后，才可按真名查回首章经历。末章重提白帆和渡口时，用例先检查分析请求的前情中同时出现首章事件位置和第 127 章事件，再验证末章能回溯至首章。用例还核对聊天中的同名候选、作者写法覆盖章数和 256 次模拟模型请求。

这里验证程序如何选择前情，以及给定模型输出后能否保存、关联和查询正确的记录。要测模型能否认出同名异人、判断因果和归纳写法，仍需用有权处理的正文和独立标注进行评测。

## 作者包回归与创作效果

```powershell
dotnet test Novelist.slnx --filter 'FullyQualifiedName~AuthorPack'
```

离线用例检查证据归纳、缓存复用、包版本与权限、选择继承、创作交接和写入审批。

评估创作效果时，将同一作者的部分授权作品留出，不参与建包。用相同的模型、细纲、前文和生成预算，分别关闭和启用作者包，多次生成后打乱顺序供评阅者盲评。分别记录人物行为是否符合本书设定、剧情是否承接、写法是否符合情境以及是否误用了参考书原句或专名。不要把请求数、参考强度或自动化测试通过率当作风格相似度。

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
