using System.Text.Json.Serialization;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 离线评测报告与命令行摘要使用的源生成 JSON 元数据。
/// 使用默认命名策略与缩进输出，保持既有报告文件的 PascalCase 字段与可读格式。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReferenceMaterializationV1BaselineReportResult))]
[JsonSerializable(typeof(ReferenceMaterializationV1BaselineSplitReport))]
[JsonSerializable(typeof(ReferenceMaterializationV1BaselineCommandSummary))]
[JsonSerializable(typeof(ReferenceMaterializationQualityReportResult))]
[JsonSerializable(typeof(ReferenceMaterializationQualitySplitReport))]
[JsonSerializable(typeof(ReferenceMaterializationQualityCommandSummary))]
[JsonSerializable(typeof(CorpusWritingUsabilityStudyFixture))]
[JsonSerializable(typeof(CorpusWritingUsabilityStudyReportResult))]
[JsonSerializable(typeof(CorpusWritingUsabilityStudyCommandSummary))]
[JsonSerializable(typeof(CorpusWritingEvaluationFixture))]
[JsonSerializable(typeof(CorpusDrivenWritingEvaluationReportResult))]
[JsonSerializable(typeof(CorpusWritingEvaluationCommandSummary))]
internal partial class ReportingJsonContext : JsonSerializerContext
{
}