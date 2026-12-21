using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Infrastructure.App;

public sealed class FileSystemLlmConfigurationService : ILlmConfigurationService
{
    private const int MaxProviderKeyLength = 128;
    private const int MaxDisplayNameLength = 200;
    private const int MaxUrlLength = 2_048;
    private const int MaxApiKeyLength = 4_096;
    private const int MaxModelIdLength = 256;
    private const int MaxModelNameLength = 256;
    private const int MaxTokenLimit = 4_000_000;
    private const int ResponseReadLimitBytes = 64 * 1024;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly byte[] AppKey =
    [
        0x7a, 0x3f, 0x71, 0xe2, 0x5c, 0x9d, 0x0b, 0x46,
        0x1a, 0x5f, 0x33, 0xc8, 0x6e, 0x22, 0x4d, 0x0f,
        0x85, 0xce, 0x1c, 0x29, 0x3f, 0xa7, 0x80, 0xf4,
        0x2e, 0x9c, 0x17, 0xd5, 0x4a, 0x8e, 0xd2, 0x06
    ];

    private readonly AppInitializationOptions _options;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private ConfigSnapshot? _cache;

    private sealed class ConfigSnapshot(byte[] content, LlmConfigViewPayload view)
    {
        public byte[] Content { get; } = content;
        public LlmConfigViewPayload View { get; } = view;

        // 同一份密文只排序一次。配置被替换时，模型列表和视图一起失效。
        public Lazy<IReadOnlyList<AvailableModelPayload>> Models { get; } = new(() => BuildModels(view));
    }

    public FileSystemLlmConfigurationService(
        AppInitializationOptions? options = null,
        HttpClient? httpClient = null)
    {
        _options = options ?? new AppInitializationOptions();
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    public async ValueTask<LlmConfigViewPayload> GetConfigAsync(CancellationToken cancellationToken) =>
        (await LoadAsync(cancellationToken)).View;

    public async ValueTask<IReadOnlyList<AvailableModelPayload>> GetModelsAsync(CancellationToken cancellationToken) =>
        (await LoadAsync(cancellationToken)).Models.Value;

    private async ValueTask<ConfigSnapshot> LoadAsync(CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var path = await StorePathAsync(cancellationToken);
            if (!File.Exists(path))
            {
                _cache = null;
                return new([], BuildConfigView(new()));
            }

            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, useAsync: true);
            var length = checked((int)file.Length);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var encrypted = buffer.AsMemory(0, length);
                await file.ReadExactlyAsync(encrypted, cancellationToken);
                return ReadConfig(encrypted.Span);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    private ConfigSnapshot ReadConfig(ReadOnlySpan<byte> encrypted)
    {
        // 其他实例也能替换配置文件。每次核对完整密文，内容一致才复用只读视图。
        if (_cache is { } cached && encrypted.SequenceEqual(cached.Content))
            return cached;

        _cache = null;
        var user = JsonSerializer.Deserialize(Decrypt(encrypted), FileSystemJsonContext.Default.UserLlmConfig)
            ?? throw new InvalidOperationException("LLM config is empty or malformed.");
        NormalizeUserConfig(user);
        return _cache = new(encrypted.ToArray(), BuildConfigView(user));
    }

    public async ValueTask SaveConfigAsync(LlmConfigViewPayload input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var user = ToUserConfig(input);
            await SaveUserConfigAsync(user, cancellationToken);
            _cache = null;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private static IReadOnlyList<AvailableModelPayload> BuildModels(LlmConfigViewPayload config)
    {
        return config.Providers
            .Where(p => p.Enabled && !string.IsNullOrWhiteSpace(p.ApiKey) && !string.IsNullOrWhiteSpace(p.BaseUrl))
            .SelectMany(provider => provider.BuiltinModels.Concat(provider.CustomModels).Select(model => new AvailableModelPayload(
                LlmModelKey.Format(provider.Key, model.Id),
                provider.Name,
                model.Name,
                model.ContextWindow,
                model.MaxOutputTokens,
                model.SupportsThinking && !LlmEndpoint.IsNative(provider.EndpointType),
                model.ReasoningLevels ?? [],
                model.SupportsVision) { SupportsTools = model.SupportsTools }))
            .OrderBy(model => model.ProviderName, StringComparer.Ordinal)
            .ThenBy(model => model.ModelName, StringComparer.Ordinal)
            .ToList().AsReadOnly();
    }

    public ValueTask<IReadOnlyList<ModelInfoPayload>> DiscoverModelsAsync(
        string baseUrl, string apiKey, CancellationToken cancellationToken)
        => DiscoverModelsAsync(baseUrl, apiKey, LlmEndpoint.Chat, cancellationToken);

    public async ValueTask<IReadOnlyList<ModelInfoPayload>> DiscoverModelsAsync(
        string baseUrl, string apiKey, string endpointType, CancellationToken cancellationToken)
    {
        var type = LlmEndpoint.NormalizeEndpointType(endpointType);
        var key = NormalizeApiKey(apiKey);
        var modelsUrl = LlmEndpoint.BuildModelsUrl(baseUrl, type);

        using var request = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
        LlmHeaders.Apply(request, type, key);

        var body = await SendAsync(request, key, cancellationToken, 2 * 1024 * 1024);

        if (LooksLikeHtml(body))
        {
            throw ProviderError("该端点不支持自动发现（服务端返回了网页而非 JSON）", retryable: false);
        }

        if (LlmEndpoint.IsNative(type)) return NativeApi.ReadModels(body, type);

        DiscoverModelsResponse? result;
        try
        {
            result = JsonSerializer.Deserialize(body, FileSystemJsonContext.Default.DiscoverModelsResponse);
        }
        catch (JsonException ex)
        {
            throw ProviderError($"解析模型列表失败（该端点可能不支持 /models）: {ex.Message}", retryable: false);
        }

        return (result?.Data ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .Select(item => new ModelInfoPayload(
                item.Id.Trim(),
                ModelIdToName(item.Id.Trim()),
                Math.Max(0, item.ContextLength),
                0,
                item.SupportsReasoning ?? false,
                null,
                item.SupportsImageIn ?? item.SupportsVideoIn ?? false) { SupportsTools = false })
            .ToArray();
    }

    public async ValueTask TestToolsAsync(TestConnectionPayload input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var validated = input with
        {
            ProviderName = NormalizeProviderKey(input.ProviderName, nameof(input.ProviderName)),
            ModelId = NormalizeRequiredText(input.ModelId, nameof(input.ModelId), MaxModelIdLength, false),
            EndpointType = LlmEndpoint.NormalizeEndpointType(input.EndpointType),
            ApiKey = NormalizeApiKey(input.ApiKey)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await new StandardChatCompletionClient(this, _httpClient).ProbeAsync(validated, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProviderError("工具检测超时，请检查服务商连接。", true);
        }
    }

    public async ValueTask TestConnectionAsync(TestConnectionPayload input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var providerKey = NormalizeProviderKey(input.ProviderName, nameof(input.ProviderName));
        var apiKey = NormalizeApiKey(input.ApiKey);
        var modelId = NormalizeRequiredText(input.ModelId, nameof(input.ModelId), MaxModelIdLength, allowLineBreaks: false);

        var endpointType = LlmEndpoint.NormalizeEndpointType(input.EndpointType);
        var endpointUrl = LlmEndpoint.BuildEndpointUrl(input.BaseUrl, endpointType, modelId);

        var payload = LlmEndpoint.IsNative(endpointType)
            ? NativeApi.Payload(endpointType, new(providerKey, modelId, "", [new("user", "hi")]), false, 16, 0)
            : endpointType == LlmEndpoint.Responses
            ? new Dictionary<string, object?>
            {
                ["model"] = modelId,
                ["input"] = "hi",
                ["max_output_tokens"] = 16
            }
            : new Dictionary<string, object?>
            {
                ["model"] = modelId,
                ["messages"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["content"] = "hi"
                    }
                },
                ["max_tokens"] = 16
            };
        if (providerKey == "deepseek" && endpointType == LlmEndpoint.Chat)
            payload["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
        request.Content = AotJson.CreateContent(payload);

        LlmHeaders.Apply(request, endpointType, apiKey);
        var body = await SendAsync(request, apiKey, cancellationToken);
        _ = StandardChatCompletionClient.ReadReply(endpointType, body);
    }

    private async ValueTask SaveUserConfigAsync(
        UserLlmConfigDocument config,
        CancellationToken cancellationToken)
    {
        var path = await StorePathAsync(cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plain = JsonSerializer.SerializeToUtf8Bytes(config, FileSystemJsonContext.Default.UserLlmConfig);
        var encrypted = Encrypt(plain);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            await File.WriteAllBytesAsync(tempPath, encrypted, cancellationToken);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static readonly ModelInfoPayload[] DeepSeekModels =
    [
        new("deepseek-v4-flash", "DeepSeek Flash", 1_000_000, 384_000, true, Array.AsReadOnly<string>(["high", "max"]), false),
        new("deepseek-v4-pro", "DeepSeek V4 Pro", 1_000_000, 384_000, true, Array.AsReadOnly<string>(["high", "max"]), false)
    ];

    private static LlmConfigViewPayload BuildConfigView(UserLlmConfigDocument user)
    {
        // 只为新卡片预填地址。已保存的卡片即使地址为空，也不会自动换到其他主机。
        var preset = user.Providers.SingleOrDefault(p => p.Key == "deepseek") ??
            new UserProviderDocument { Key = "deepseek", BaseUrl = "https://api.deepseek.com" };
        var providers = new List<ProviderViewPayload> { View(preset) };
        providers.AddRange(user.Providers.Where(p => p.Key != "deepseek").Select(View));
        return new(providers.AsReadOnly());
    }

    private static ProviderViewPayload View(UserProviderDocument provider)
    {
        var builtin = provider.Key == "deepseek";
        var type = LlmEndpoint.NormalizeEndpointType(provider.EndpointType);
        var baseUrl = LlmEndpoint.NormalizeBaseUrl(provider.BaseUrl, requireValue: false);
        var name = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.Key : provider.DisplayName;
        // 预设模型按固定顺序展示，保存过的同 ID 模型覆盖默认能力。
        var models = builtin ? DeepSeekModels.ToArray() : [];
        var custom = new List<ModelInfoPayload>(provider.Models.Count);
        foreach (var model in provider.Models)
        {
            var index = builtin ? Array.FindIndex(models, m => m.Id == model.Id) : -1;
            if (index >= 0) models[index] = model;
            else custom.Add(model);
        }
        return new ProviderViewPayload(
            provider.Key, builtin ? "DeepSeek" : name, baseUrl, type, BuildEndpointUrlOrEmpty(baseUrl, type),
            provider.ApiKey, builtin ? "https://platform.deepseek.com" : "", "", provider.Temperature ?? 0.7,
            builtin ? "builtin" : "custom", Array.AsReadOnly(models), custom.AsReadOnly())
        {
            Enabled = provider.Enabled && baseUrl.Length > 0
        };
    }

    private static UserLlmConfigDocument ToUserConfig(LlmConfigViewPayload view)
    {
        var providers = new List<UserProviderDocument>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in view.Providers ?? [])
        {
            var key = NormalizeProviderKey(provider.Key, nameof(provider.Key));
            var apiKey = (provider.ApiKey ?? string.Empty).Trim();
            if (apiKey.Length > MaxApiKeyLength || apiKey.Any(ch => IsDisallowedControl(ch, allowLineBreaks: false)))
            {
                throw new ArgumentException("API key is invalid.", nameof(provider.ApiKey));
            }

            _ = NormalizeSource(provider.Source);
            if (!keys.Add(key)) throw new ArgumentException("供应商标识重复。");
            var isBuiltin = key == "deepseek";
            var displayName = isBuiltin
                ? "DeepSeek"
                : NormalizeRequiredText(provider.Name, nameof(provider.Name), MaxDisplayNameLength, allowLineBreaks: false);
            var baseUrl = LlmEndpoint.NormalizeBaseUrl(provider.BaseUrl, requireValue: provider.Enabled, MaxUrlLength);
            var endpointType = LlmEndpoint.NormalizeEndpointType(provider.EndpointType);
            var temperature = ValidateTemperature(provider.Temperature, nameof(provider.Temperature));
            // 内置模型可修改展示名和能力。旧配置没有这些项时沿用默认值。
            var builtin = (provider.BuiltinModels ?? []).Where(m => isBuiltin && DeepSeekModels.Any(b => b.Id == m.Id));
            var models = NormalizeModels(builtin.Concat(provider.CustomModels ?? []).ToArray());

            providers.Add(new UserProviderDocument
            {
                Key = key,
                Enabled = provider.Enabled,
                DisplayName = displayName,
                BaseUrl = baseUrl,
                EndpointType = endpointType,
                ApiKey = apiKey,
                Temperature = temperature,
                Models = models
            });
        }

        return new UserLlmConfigDocument { Providers = providers };
    }

    private async ValueTask<byte[]> SendAsync(
        HttpRequestMessage request, string apiKey, CancellationToken cancellationToken, int limit = ResponseReadLimitBytes)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = await ReadContentLimitedAsync(response.Content, timeout.Token, limit);
            EnsureSuccess(response.StatusCode, body, apiKey);
            return body;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProviderError("请求超时，请检查服务商地址和网络连接。", retryable: true);
        }
        catch (HttpRequestException ex)
        {
            throw ProviderError($"请求失败: {ex.Message}", retryable: true);
        }
    }

    private static void EnsureSuccess(HttpStatusCode statusCode, byte[] body, string apiKey)
    {
        if ((int)statusCode is >= 200 and < 300)
        {
            return;
        }

        var retryable = statusCode is HttpStatusCode.RequestTimeout or
            (HttpStatusCode)429 or
            >= HttpStatusCode.InternalServerError;
        var code = (int)statusCode;
        var message = statusCode switch
        {
            HttpStatusCode.Unauthorized => $"API Key 无效或未配置 ({code})",
            HttpStatusCode.Forbidden when LooksLikeHtml(body) => $"服务端拒绝访问，可能被防火墙拦截，该端点不支持自动发现 ({code})",
            HttpStatusCode.Forbidden => $"无权访问该端点 ({code})",
            HttpStatusCode.NotFound => $"该端点不支持当前请求 ({code})",
            (HttpStatusCode)429 => $"请求过于频繁，请稍后重试 ({code})",
            _ => $"[{code}] {SanitizeProviderBody(body, apiKey)}"
        };

        throw ProviderError(message, retryable);
    }

    private static async ValueTask<byte[]> ReadContentLimitedAsync(
        HttpContent content,
        CancellationToken cancellationToken, int limit = ResponseReadLimitBytes)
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

            if (target.Length + read > limit)
            {
                throw ProviderError("服务商响应过大，已拒绝处理。", retryable: false);
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return target.ToArray();
    }

    private async ValueTask<string> StorePathAsync(CancellationToken cancellationToken)
    {
        return Path.Combine(await AppDataDirectoryResolver.ResolveAsync(_options, cancellationToken), "llm", "config.enc");
    }

    private static byte[] Encrypt(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(AppKey, TagSize);
        aes.Encrypt(nonce, plain, ciphertext, tag);

        var result = new byte[nonce.Length + ciphertext.Length + tag.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(ciphertext, 0, result, nonce.Length, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length + ciphertext.Length, tag.Length);
        return result;
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> data)
    {
        if (data.Length < NonceSize + TagSize)
        {
            throw new InvalidOperationException("LLM config ciphertext is too short.");
        }

        var nonce = data[..NonceSize];
        var ciphertext = data[NonceSize..^TagSize];
        var tag = data[^TagSize..];
        var plain = new byte[ciphertext.Length];
        using var aes = new AesGcm(AppKey, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plain);
        return plain;
    }

    private static string BuildEndpointUrlOrEmpty(string baseUrl, string endpointType)
    {
        return string.IsNullOrWhiteSpace(baseUrl)
            ? string.Empty
            : LlmEndpoint.BuildEndpointUrl(baseUrl, endpointType).ToString();
    }

    private static string NormalizeProviderKey(string? value, string name)
    {
        var normalized = NormalizeRequiredText(value, name, MaxProviderKeyLength, allowLineBreaks: false).ToLowerInvariant();
        if (normalized.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new ArgumentException("Provider key may only contain letters, digits, hyphen, underscore, and dot.", name);
        }

        return normalized;
    }

    private static string NormalizeSource(string? value)
    {
        var source = NormalizeRequiredText(value, nameof(value), MaxDisplayNameLength, allowLineBreaks: false);
        if (source is not ("builtin" or "custom"))
        {
            throw new ArgumentException("Provider source must be builtin or custom.", nameof(value));
        }

        return source;
    }

    private static string NormalizeApiKey(string? value)
    {
        var normalized = NormalizeRequiredText(value, nameof(value), MaxApiKeyLength, allowLineBreaks: false);
        return normalized;
    }

    private static IReadOnlyList<ModelInfoPayload> NormalizeModels(
        IReadOnlyList<ModelInfoPayload>? models)
    {
        var result = new List<ModelInfoPayload>(models?.Count ?? 0);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models ?? [])
        {
            var id = NormalizeRequiredText(model.Id, nameof(model.Id), MaxModelIdLength, allowLineBreaks: false);
            if (!ids.Add(id))
            {
                continue;
            }

            result.Add(new ModelInfoPayload(
                id,
                NormalizeRequiredText(model.Name, nameof(model.Name), MaxModelNameLength, allowLineBreaks: false),
                ValidateTokenLimit(model.ContextWindow, nameof(model.ContextWindow), allowZero: true),
                ValidateTokenLimit(model.MaxOutputTokens, nameof(model.MaxOutputTokens), allowZero: true),
                model.SupportsThinking,
                model.ReasoningLevels?.Select(level =>
                    NormalizeRequiredText(level, nameof(model.ReasoningLevels), MaxDisplayNameLength, allowLineBreaks: false)).ToList().AsReadOnly(),
                model.SupportsVision) { SupportsTools = model.SupportsTools });
        }

        return result;
    }

    private static int ValidateTokenLimit(int value, string name, bool allowZero)
    {
        if ((!allowZero && value <= 0) || (allowZero && value < 0) || value > MaxTokenLimit)
        {
            throw new ArgumentOutOfRangeException(name, value, $"Token limit must be between {(allowZero ? 0 : 1)} and {MaxTokenLimit}.");
        }

        return value;
    }

    private static double ValidateTemperature(double value, string name)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(name, value, "Temperature must be between 0 and 2.");
        }

        return Math.Round(value, 2);
    }

    private static string NormalizeRequiredText(
        string? value,
        string name,
        int maxLength,
        bool allowLineBreaks)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Value must be a non-empty string.", name);
        }

        if (normalized.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(name, normalized.Length, $"Value must be at most {maxLength} characters.");
        }

        if (normalized.Any(ch => IsDisallowedControl(ch, allowLineBreaks)))
        {
            throw new ArgumentException("Value must not contain unsupported control characters.", name);
        }

        return normalized;
    }

    private static bool IsDisallowedControl(char value, bool allowLineBreaks)
    {
        return char.IsControl(value) &&
            (!allowLineBreaks || value is not ('\r' or '\n' or '\t'));
    }

    private static bool LooksLikeHtml(byte[] body)
    {
        foreach (var value in body)
        {
            if (char.IsWhiteSpace((char)value))
            {
                continue;
            }

            return value is not ((byte)'{' or (byte)'[');
        }

        return false;
    }

    private static string SanitizeProviderBody(byte[] body, string apiKey)
    {
        if (LooksLikeHtml(body))
        {
            return "服务端返回了网页，该端点可能不支持当前请求";
        }

        var text = Encoding.UTF8.GetString(body).Trim();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            text = text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        }

        return text.Length == 0 ? "服务商返回错误，但响应体为空。" : text;
    }

    private static string ModelIdToName(string id)
    {
        var value = id.Replace("-", " ", StringComparison.Ordinal);
        return value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static BridgeRequestException ProviderError(string message, bool retryable)
    {
        return new BridgeRequestException(BridgeErrorCodes.LlmProviderError, message, retryable: retryable);
    }

    private static void NormalizeUserConfig(UserLlmConfigDocument config)
    {
        foreach (var provider in config.Providers)
        {
            _ = NormalizeProviderKey(provider.Key, nameof(provider.Key));
            if (!string.IsNullOrWhiteSpace(provider.DisplayName))
            {
                _ = NormalizeRequiredText(provider.DisplayName, nameof(provider.DisplayName), MaxDisplayNameLength, allowLineBreaks: false);
            }

            _ = LlmEndpoint.NormalizeBaseUrl(provider.BaseUrl, requireValue: false, MaxUrlLength);
            _ = LlmEndpoint.NormalizeEndpointType(provider.EndpointType);
            if (provider.ApiKey.Length > 0) _ = NormalizeApiKey(provider.ApiKey);
            if (provider.Temperature is not null)
            {
                _ = ValidateTemperature(provider.Temperature.Value, nameof(provider.Temperature));
            }

            provider.Models = NormalizeModels(provider.Models);
        }
    }

    internal sealed class UserLlmConfigDocument
    {
        [JsonPropertyName("providers")]
        public List<UserProviderDocument> Providers { get; set; } = [];
    }

    internal sealed class UserProviderDocument
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("base_url")]
        public string BaseUrl { get; set; } = string.Empty;

        [JsonPropertyName("endpoint_type")]
        public string EndpointType { get; set; } = string.Empty;

        [JsonPropertyName("api_key")]
        public string ApiKey { get; set; } = string.Empty;

        [JsonPropertyName("temperature")]
        public double? Temperature { get; set; }

        [JsonPropertyName("models")]
        public IReadOnlyList<ModelInfoPayload> Models { get; set; } = [];
    }

    internal sealed class DiscoverModelsResponse
    {
        [JsonPropertyName("data")]
        public IReadOnlyList<DiscoveredModelItem> Data { get; set; } = [];
    }

    internal sealed class DiscoveredModelItem
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("context_length")]
        public int ContextLength { get; set; }

        [JsonPropertyName("supports_image_in")]
        public bool? SupportsImageIn { get; set; }

        [JsonPropertyName("supports_video_in")]
        public bool? SupportsVideoIn { get; set; }

        [JsonPropertyName("supports_reasoning")]
        public bool? SupportsReasoning { get; set; }
    }
}
