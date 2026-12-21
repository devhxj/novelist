using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Infrastructure.App;

public sealed partial class StandardChatCompletionClient : IChatCompletionClient
{
    private const int ErrorBodyLimitBytes = 64 * 1024;
    private const int SseLineLimitChars = 2 * 1024 * 1024;
    // 按供应商键错开请求起点，避免拆章和画像的并行批次同时发出。
    private const int MinProviderStartGapMs = 2_000;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProviderStartGates = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ProviderLastRequestStart = new(StringComparer.Ordinal);

    private static readonly JsonElement EmptyObjectSchema = AotJson.SerializeToElement(
        new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>()
        });

    private readonly ILlmConfigurationService _configuration;
    private readonly HttpClient _httpClient;

    public StandardChatCompletionClient(
        ILlmConfigurationService configuration,
        HttpClient? httpClient = null)
    {
        _configuration = configuration;
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async ValueTask<ModelVersion?> CaptureAsync(string provider, string model, CancellationToken token)
    {
        var current = await ResolveProviderAsync(new(provider, model, "", []), token);
        return current.Version;
    }

    // 字段名称和顺序决定已有进度的复用键。密钥摘要只参与运行中的版本比较。
    internal sealed record ModelProfile(
        string Provider, string Model, string Url, string Type, double Temperature, int Window, int Limit,
        bool Tools, bool Thinking, IReadOnlyList<string>? Levels, bool Vision);

    private static ModelVersion Snapshot(ProviderViewPayload provider, ModelInfoPayload model, string type)
    {
        var profile = new ModelProfile(provider.Key, model.Id, provider.BaseUrl, type, provider.Temperature,
            model.ContextWindow, model.MaxOutputTokens, model.SupportsTools, model.SupportsThinking,
            model.ReasoningLevels, model.SupportsVision);
        var json = JsonSerializer.SerializeToUtf8Bytes(profile, FileSystemCompactJsonContext.Default.ModelProfile);
        static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
        return new(Hash(json), Hash(Encoding.UTF8.GetBytes(provider.ApiKey)));
    }

    public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
        ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ValidateMaxOutputTokens(request);
        await ModelRequestArbiter.YieldToForegroundAsync(cancellationToken);
        ModelRequestArbiter.Enter();
        try
        {
            var provider = await ResolveProviderAsync(request, cancellationToken, stream: true);
            var payload = BuildPayload(provider, request, stream: true, titleGeneration: false);
            using var response = await SendAsync(provider, payload, cancellationToken);
            await foreach (var item in ReadStreamAsync(provider, response.Content, cancellationToken))
                yield return item;
        }
        finally
        {
            ModelRequestArbiter.Exit();
        }
    }

    public async ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        ValidateMaxOutputTokens(request);
        await ModelRequestArbiter.YieldToForegroundAsync(cancellationToken);
        ModelRequestArbiter.Enter();
        try
        {
            var provider = await ResolveProviderAsync(request, cancellationToken);
            var payload = BuildPayload(provider, request, stream: false, titleGeneration: true);
            using var response = await SendAsync(provider, payload, cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            byte[] body;
            try { body = await ReadContentLimitedAsync(response.Content, timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw ProviderError("读取模型回复超时，请检查网络和服务商。", true);
            }
            return ReadReply(provider.EndpointType, body);
        }
        finally
        {
            ModelRequestArbiter.Exit();
        }
    }

    // 测试连接与实际生成共用响应契约，网关返回 HTTP 200 仍可能携带业务错误。
    internal static string ReadReply(string type, byte[] body)
    {
        try
        {
            var root = JsonElement.Parse(body);
            if (root.Get("error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                root.Str("type") == "error" || root.Str("status") is "failed" or "incomplete" or "cancelled")
                throw ProviderError("模型返回错误或未完成响应，请检查接口和模型。", false);
            var text = type switch
            {
                LlmEndpoint.Chat => root.Items("choices").FirstOrDefault().Get("message").Str("content"),
                LlmEndpoint.Responses => root.Str("output_text") is { Length: > 0 } value ? value :
                    string.Concat(root.Items("output").SelectMany(item => item.Items("content")).Select(p => p.Str("text"))),
                _ => NativeApi.ReadText(type, root)
            };
            return string.IsNullOrWhiteSpace(text)
                ? throw ProviderError("未收到有效的模型回复，请核对 Base URL 和 API 格式。", false) : text;
        }
        catch (JsonException)
        {
            throw ProviderError("模型未返回有效的 JSON，请核对 Base URL 和 API 格式。", false);
        }
    }

    private async ValueTask<HttpResponseMessage> SendAsync(
        ResolvedProvider provider, Dictionary<string, object?> payload, CancellationToken token)
    {
        await PaceProviderStartAsync(provider.Key, token);
        // 限流等待期间也可能停用模型或轮换密钥。草稿检测使用用户刚填写的参数。
        if (provider.Version is { } expected &&
            await CaptureAsync(provider.Key, provider.Model.Id, token) != expected)
            throw new InvalidOperationException("模型配置已变化，任务已停止。请核对服务商、地址和模型后重新启动。");
        using var request = CreateHttpRequest(provider, payload);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var body = await ReadContentLimitedAsync(response.Content, deadline.Token);
                throw WithBurstProtectionGuidance(ProviderError(
                    FormatProviderError(response.StatusCode, body, provider.ApiKey), Retryable(response.StatusCode)));
            }
        }
        catch (HttpRequestException ex)
        {
            throw ProviderError($"模型请求失败，{ex.Message}", true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw ProviderError("等待模型响应超时，请检查网络和服务商。", true);
        }
    }

    private static async Task PaceProviderStartAsync(string providerKey, CancellationToken cancellationToken)
    {
        var gate = ProviderStartGates.GetOrAdd(providerKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var lastStart = ProviderLastRequestStart.TryGetValue(providerKey, out var value)
                ? value
                : DateTimeOffset.MinValue;
            var waitUntil = lastStart.AddMilliseconds(MinProviderStartGapMs);
            var delay = waitUntil - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            ProviderLastRequestStart[providerKey] = DateTimeOffset.UtcNow;
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<ResolvedProvider> ResolveProviderAsync(
        ChatCompletionRequest request,
        CancellationToken cancellationToken, bool stream = false)
    {
        var providerName = NormalizeProviderName(request.ProviderName);
        var modelId = NormalizeRequiredText(request.ModelId, nameof(request.ModelId), maxLength: 256);
        var config = await _configuration.GetConfigAsync(cancellationToken);
        var provider = config.Providers.SingleOrDefault(item =>
            string.Equals(item.Key, providerName, StringComparison.Ordinal));
        if (provider is { Enabled: false }) throw ProviderError("此供应商已停用。", retryable: false);
        if (provider is null || string.IsNullOrWhiteSpace(provider.ApiKey))
        {
            throw ProviderError($"模型供应商未配置 API Key: {providerName}", retryable: false);
        }

        var model = provider.BuiltinModels.Concat(provider.CustomModels)
            .SingleOrDefault(item => string.Equals(item.Id, modelId, StringComparison.Ordinal));
        if (model is null)
        {
            throw ProviderError($"模型未找到: {providerName}/{modelId}", retryable: false);
        }

        var endpointType = LlmEndpoint.NormalizeEndpointType(provider.EndpointType);
        var endpointUrl = LlmEndpoint.BuildEndpointUrl(provider.BaseUrl, endpointType, modelId, stream);
        // 用同一次读取的配置完成版本校验和请求构造，防止任务运行中切到另一个网关。
        var version = Snapshot(provider, model, endpointType);
        if (request.Version is { } expected && version != expected)
            throw new InvalidOperationException("模型配置已变化，任务已停止。请核对服务商、地址和模型后重新启动。");
        return new ResolvedProvider(
            providerName,
            endpointType,
            endpointUrl,
            provider.ApiKey.Trim(),
            provider.Temperature,
            model, version);
    }

    private static Dictionary<string, object?> BuildPayload(
        ResolvedProvider provider,
        ChatCompletionRequest request,
        bool stream,
        bool titleGeneration)
    {
        if (!provider.Model.SupportsTools)
        {
            if (request.RequireToolCall)
                throw ProviderError("当前模型未启用工具调用，请切换模型或修改高级配置。", retryable: false);
            // 切到纯文本模型时只投影可读对话，不改变已存工具记录，也不把工具结果转成指令。
            request = request with
            {
                Tools = null,
                Messages = request.Messages.Where(m => m.Role != "tool" && !string.IsNullOrWhiteSpace(m.Content))
                    .Select(m => new ChatCompletionMessage(m.Role, m.Content)).ToArray()
            };
        }
        if (provider.Model.ReasoningLevels is { Count: > 0 } levels && !levels.Contains(request.ReasoningEffort))
            request = request with { ReasoningEffort = levels[0] };
        if (LlmEndpoint.IsNative(provider.EndpointType))
        {
            var body = NativeApi.Payload(provider.EndpointType, request, stream,
                ResolveMaxOutputTokens(provider, request, titleGeneration), ResolveTemperature(provider, request));
            if (provider.EndpointType == LlmEndpoint.Messages && provider.Key == "deepseek" && request.RequireToolCall)
                body["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
            return body;
        }
        if (provider.EndpointType == LlmEndpoint.Responses)
        {
            return BuildResponsesPayload(provider, request, stream, titleGeneration);
        }

        return ChatPayload(provider, request, stream, titleGeneration);
    }

    private static HttpRequestMessage CreateHttpRequest(
        ResolvedProvider provider,
        Dictionary<string, object?> payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, provider.EndpointUrl)
        {
            Content = new StringContent(
                AotJson.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };
        if (payload.GetValueOrDefault("stream") is true || provider.EndpointUrl.Query == "?alt=sse")
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        LlmHeaders.Apply(request, provider.EndpointType, provider.ApiKey);
        return request;
    }

    private static async ValueTask<byte[]> ReadContentLimitedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        await using var target = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (target.Length + read > ErrorBodyLimitBytes)
            {
                throw ProviderError("服务商响应过大，已拒绝处理。", retryable: false);
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return target.ToArray();
    }

    private static string FormatProviderError(HttpStatusCode statusCode, byte[] body, string apiKey)
    {
        var code = (int)statusCode;
        var message = statusCode switch
        {
            HttpStatusCode.Unauthorized => $"API Key 无效或未配置 ({code})",
            HttpStatusCode.Forbidden => $"无权访问该端点 ({code})",
            HttpStatusCode.NotFound => $"该端点不支持当前请求 ({code})",
            (HttpStatusCode)429 => $"请求过于频繁，请稍后重试 ({code})",
            _ => $"[{code}] {SanitizeBody(body, apiKey)}"
        };
        return message;
    }

    private static string SanitizeBody(byte[] body, string apiKey)
    {
        var text = Encoding.UTF8.GetString(body).Trim();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            text = text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        }

        return text.Length == 0 ? "服务商返回错误，但响应体为空。" : text;
    }

    private static bool Retryable(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is 408 or 429 || code is >= 500 and < 600;
    }

    private static BridgeRequestException ProviderError(string message, bool retryable)
    {
        return new BridgeRequestException(
            BridgeErrorCodes.LlmProviderError,
            message,
            retryable: retryable);
    }

    private const string BurstProtectionGuidance =
        "服务商触发了请求频率保护：请等待 1-2 分钟后再点重试，连续快速重试会延长保护窗口。";

    private static bool IsBurstProtectionMessage(string message)
    {
        return message.Contains("request burst", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("system protection", StringComparison.OrdinalIgnoreCase);
    }

    // 命中供应商的突发保护时禁止自动重试，避免反复触发冷却。
    private static BridgeRequestException WithBurstProtectionGuidance(BridgeRequestException failure)
    {
        if (!failure.Retryable || !IsBurstProtectionMessage(failure.Message))
        {
            return failure;
        }

        return new BridgeRequestException(
            failure.Code,
            $"{BurstProtectionGuidance}（服务商原话：{failure.Message}）",
            failure.Details,
            retryable: false);
    }

    private static string NormalizeProviderName(string? value)
    {
        var providerName = NormalizeRequiredText(value, nameof(value), 128).ToLowerInvariant();
        if (providerName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new ArgumentException("Provider name may only contain letters, digits, hyphen, underscore, and dot.", nameof(value));
        }

        return providerName;
    }

    private static string NormalizeRequiredText(string? value, string name, int maxLength)
    {
        var normalized = NormalizeOptionalText(value, name, maxLength);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Value must be a non-empty string.", name);
        }

        return normalized;
    }

    private static string NormalizeOptionalText(string? value, string name, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(name, normalized.Length, $"Value must be at most {maxLength} characters.");
        }

        if (normalized.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Value must not contain unsupported control characters.", name);
        }

        return normalized;
    }

    private sealed record ResolvedProvider(
        string Key,
        string EndpointType,
        Uri EndpointUrl,
        string ApiKey,
        double Temperature,
        ModelInfoPayload Model,
        ModelVersion? Version);

    private static int ResolveMaxOutputTokens(
        ResolvedProvider provider,
        ChatCompletionRequest request,
        bool titleGeneration)
    {
        ValidateMaxOutputTokens(request);

        var modelLimit = provider.Model.MaxOutputTokens > 0
            ? provider.Model.MaxOutputTokens
            : 4096;
        if (request.MaxOutputTokens is { } requestLimit)
        {
            return Math.Min(requestLimit, modelLimit);
        }

        return titleGeneration ? 64 : modelLimit;
    }

    private static double ResolveTemperature(ResolvedProvider provider, ChatCompletionRequest request)
    {
        var temperature = request.TemperatureOverride ?? provider.Temperature;
        if (double.IsNaN(temperature) || double.IsInfinity(temperature) || temperature < 0 || temperature > 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.TemperatureOverride),
                temperature,
                "Temperature must be between 0 and 2.");
        }

        return temperature;
    }

    private static void ValidateMaxOutputTokens(ChatCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.MaxOutputTokens),
                request.MaxOutputTokens,
                message: null);
        }
    }
}
