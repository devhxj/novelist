using System.Text.Json;
using System.Text.Json.Serialization;

namespace Novelist.Infrastructure.App;

/// <summary>
/// LLM/嵌入 HTTP 客户端请求与响应负载的源生成 JSON 元数据。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(RerankService.RerankRequest))]
[JsonSerializable(typeof(RerankService.RerankResponse))]
[JsonSerializable(typeof(StandardEmbeddingClient.EmbeddingRequestBody))]
[JsonSerializable(typeof(StandardEmbeddingClient.EmbeddingResponseBody))]
[JsonSerializable(typeof(DeepSeekWebSearchService.AnthropicSearchResponse))]
internal partial class HttpClientJsonContext : JsonSerializerContext
{
}
