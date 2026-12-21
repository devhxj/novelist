namespace Novelist.Core.App;

public static class BuiltinOnnxEmbeddingModel
{
    public const string ProviderKey = "onnx";
    public const string ProviderType = "onnx";
    public const string ModelId = "bge-small-zh-v1.5";
    // 仅识别旧版持久化配置，不参与本地模型选择和推理。
    public const string M3ModelId = "bge-m3";
    public const int M3Dimensions = 1024;

    public static bool IsM3(string? modelId) =>
        modelId?.Trim().ToLowerInvariant() is M3ModelId or "baai/bge-m3" or "tiansz/bge-m3-onnx";

    public const string DisplayName = "BGE Small ZH v1.5 int8";
    public const int Dimensions = 512;
    public const int MaxSequenceLength = 512;
    public const bool NormalizeEmbeddings = true;
    public const string PoolingStrategy = "cls";
    public const string QueryInputKind = "query";
    public const string DocumentInputKind = "document";
    public const string QueryInstruction = "为这个句子生成表示以用于检索相关文章：";
}
