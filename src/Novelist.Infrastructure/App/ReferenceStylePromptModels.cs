using System.Text.Json.Serialization;
using Novelist.Contracts.App;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 发送给风格分析模型的提示词载荷，保持与既有匿名对象一致的 snake_case 形状。
/// </summary>
internal sealed record ReferenceStylePromptEnvelope(
    [property: JsonPropertyName("profile_id")] long ProfileId,
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("requested_feature_keys")] IReadOnlyList<string> RequestedFeatureKeys,
    [property: JsonPropertyName("taxonomy")] IReadOnlyList<ReferenceStylePromptTaxonomyEntry> Taxonomy,
    [property: JsonPropertyName("windows")] IReadOnlyList<ReferenceStylePromptWindow> Windows);

internal sealed record ReferenceStylePromptTaxonomyEntry(
    [property: JsonPropertyName("feature_key")] string FeatureKey,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("allowed_labels")] IReadOnlyList<string> AllowedLabels,
    [property: JsonPropertyName("compatible_beat_duties")] IReadOnlyList<string> CompatibleBeatDuties);

internal sealed record ReferenceStylePromptWindow(
    [property: JsonPropertyName("window_id")] string WindowId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("source_segment_id")] string SourceSegmentId,
    [property: JsonPropertyName("material_id")] string? MaterialId,
    [property: JsonPropertyName("start_offset")] int StartOffset,
    [property: JsonPropertyName("end_offset")] int EndOffset,
    [property: JsonPropertyName("text_hash")] string TextHash,
    [property: JsonPropertyName("text")] string Text);

/// <summary>
/// 参考风格分析运行记录中的结构化诊断，替代处理函数中的 object 字典以支持源生成序列化。
/// </summary>
internal sealed record ReferenceStyleLlmRunDiagnostics(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<string> Diagnostics,
    [property: JsonPropertyName("rejected_labels")] IReadOnlyList<ReferenceStyleLlmAnalysisRejectedLabelPayload> RejectedLabels,
    [property: JsonPropertyName("accepted_evidence_count")] int AcceptedEvidenceCount);
