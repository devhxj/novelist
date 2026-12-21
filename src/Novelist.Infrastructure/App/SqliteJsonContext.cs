using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

/// <summary>
/// SQLite 参考语料、素材化与风格档案存储使用的源生成 JSON 元数据。
/// 选项与 Web 默认值一致，保证既有数据库中的 camelCase 负载可继续读写。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(ReviewedStoryNotes))]
[JsonSerializable(typeof(List<SqliteReferenceAdvancedMaterialService.EvidenceRef>), TypeInfoPropertyName = "AdvancedMaterialEvidenceList")]
[JsonSerializable(typeof(SqliteReferenceAdvancedMaterialService.EvidenceRef), TypeInfoPropertyName = "AdvancedMaterialEvidenceRef")]
[JsonSerializable(typeof(SqliteReferenceAdvancedMaterialStrategyService.EvidenceRef), TypeInfoPropertyName = "AdvancedMaterialStrategyEvidenceRef")]
[JsonSerializable(typeof(List<SqliteReferenceAdvancedMaterialStrategyService.EvidenceRef>), TypeInfoPropertyName = "AdvancedMaterialStrategyEvidenceList")]
[JsonSerializable(typeof(IReadOnlyList<string>), TypeInfoPropertyName = "StringList")]
[JsonSerializable(typeof(IReadOnlyList<long>), TypeInfoPropertyName = "LongList")]
[JsonSerializable(typeof(IReadOnlyList<float>), TypeInfoPropertyName = "FloatList")]
[JsonSerializable(typeof(IReadOnlyList<int>), TypeInfoPropertyName = "IntList")]
[JsonSerializable(typeof(float[]), TypeInfoPropertyName = "FloatArray")]
[JsonSerializable(typeof(SqliteReferenceCorpusAnalysisScheduler.AnalysisJobListCursor), TypeInfoPropertyName = "AnalysisJobListCursor")]
[JsonSerializable(typeof(SqliteReferenceCorpusService.ReferenceCorpusCandidateCursor), TypeInfoPropertyName = "ReferenceCorpusCandidateCursor")]
[JsonSerializable(typeof(ReferenceCorpusQueryContextPayload), TypeInfoPropertyName = "ReferenceCorpusQueryContext")]
[JsonSerializable(typeof(ReferenceCorpusRetrievalFeedbackPayload), TypeInfoPropertyName = "ReferenceCorpusRetrievalFeedback")]
[JsonSerializable(typeof(ReferenceCorpusScopePayload), TypeInfoPropertyName = "ReferenceCorpusScope")]
[JsonSerializable(typeof(IReadOnlyDictionary<string, double>), TypeInfoPropertyName = "DoubleMap")]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>), TypeInfoPropertyName = "StringMap")]
[JsonSerializable(typeof(ReferenceCorpusFrozenModelSelection), TypeInfoPropertyName = "FrozenModelSelection")]
[JsonSerializable(typeof(ReferenceCorpusFrozenTokenPolicy), TypeInfoPropertyName = "FrozenTokenPolicy")]
[JsonSerializable(typeof(ReferenceStyleFeatureVectorPayload), TypeInfoPropertyName = "StyleFeatureVector")]
[JsonSerializable(typeof(Dictionary<string, object?>), TypeInfoPropertyName = "ObjectMap")]
[JsonSerializable(typeof(ReferenceCorpusFeatureCompletionPayload))]
[JsonSerializable(typeof(ReferenceCorpusTechniqueCompletionPayload))]
[JsonSerializable(typeof(ReferenceCorpusFrozenFeatureWorkItem))]
[JsonSerializable(typeof(ReferenceCorpusFrozenTechniqueWorkItem))]
[JsonSerializable(typeof(ReferenceCorpusFeatureObservationCandidate))]
[JsonSerializable(typeof(ReferenceCorpusFeatureObservationRejectedItem))]
[JsonSerializable(typeof(ReferenceCorpusFeatureFamilyValidationResult))]
[JsonSerializable(typeof(ReferenceCorpusTechniqueObservationEvidence))]
[JsonSerializable(typeof(ReferenceCorpusTechniqueSpecimenCandidate))]
[JsonSerializable(typeof(List<ReferenceCorpusTechniqueObservationEvidence>))]
[JsonSerializable(typeof(ReferenceCorpusTechniqueObservationEvidence[]))]
[JsonSerializable(typeof(ReferenceMaterializationChapterDiagnosticLog))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string[][]))]
[JsonSerializable(typeof((string NodeId, string TextHash)[]))]
internal sealed partial class SqliteJsonContext : JsonSerializerContext;

/// <summary>
/// 统一从源生成上下文解析 <see cref="JsonTypeInfo"/>，避免 NativeAOT 下的反射序列化与运行时元数据生成。
/// </summary>
internal static class SqliteJson
{
    public static JsonTypeInfo<T> TypeInfo<T>() => SqliteJsonContext.Default.Options.GetTypeInfo<T>();

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, TypeInfo<T>());

    public static byte[] SerializeToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, TypeInfo<T>());

    public static JsonNode? SerializeToNode<T>(T value) => JsonSerializer.SerializeToNode(value, TypeInfo<T>());

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, TypeInfo<T>());

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) => JsonSerializer.Deserialize(utf8Json, TypeInfo<T>());
}
