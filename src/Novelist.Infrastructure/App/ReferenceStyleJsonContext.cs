using System.Text.Json;
using System.Text.Json.Serialization;
using Novelist.Contracts.App;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 参考风格存储、黄金样本评估与提示词构建使用的源生成 JSON 元数据。
/// 选项与 BridgeJson 保持一致，NativeAOT 发布时不再触发运行时代码生成。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(IReadOnlyList<long>), TypeInfoPropertyName = "LongList")]
[JsonSerializable(typeof(IReadOnlyList<string>), TypeInfoPropertyName = "StringList")]
[JsonSerializable(typeof(ReferenceStyleFeatureVectorPayload))]
[JsonSerializable(typeof(ReferenceStyleGoldenFixtureEvaluator.ReferenceStyleGoldenFixtureDocument), TypeInfoPropertyName = "GoldenFixtureDocument")]
[JsonSerializable(typeof(ReferenceStyleGoldenEvaluationReport))]
[JsonSerializable(typeof(ReferenceStyleLlmRunDiagnostics))]
[JsonSerializable(typeof(ReferenceStylePromptEnvelope))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>), TypeInfoPropertyName = "StringMap")]
internal partial class ReferenceStyleJsonContext : JsonSerializerContext
{
    internal static readonly ReferenceStyleJsonContext Indented = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
}
