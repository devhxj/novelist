using System.Globalization;

namespace Novelist.Core.App;

/// <summary>设置预览和模型请求共用地址规则。服务商名称与域名不参与协议选择。</summary>
public static class LlmEndpoint
{
    public const string Chat = "chat";
    public const string Responses = "responses";
    public const string Messages = "anthropic";
    public const string Gemini = "gemini";
    public const string Interactions = "interactions";

    public static bool IsNative(string type) => type is Messages or Gemini or Interactions;

    private const string ChatPath = "/chat/completions";
    private const string ResponsesPath = "/responses";
    private const string ModelsPath = "/models";

    public static string NormalizeEndpointType(string? value, string fallback = Chat)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            normalized = fallback;
        }

        return normalized switch
        {
            "chat" or "chat_completions" or "chat-completions" => Chat,
            "res" or "response" or "responses" => Responses,
            "anthropic" or "messages" => Messages,
            "gemini" or "generatecontent" => Gemini,
            "interactions" => Interactions,
            _ => throw new ArgumentException("未知的 API 格式。", nameof(value))
        };
    }

    public static string NormalizeBaseUrl(string? raw, bool requireValue, int maxLength = 2_048)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            if (requireValue)
            {
                throw new ArgumentException("请填写 Base URL。");
            }

            return string.Empty;
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(raw), value.Length, $"Base URL must be at most {maxLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("请填写有效的 HTTP 或 HTTPS 地址。");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Base URL 不能包含账号、密码、查询参数或片段。");
        }

        // 存储层只规范化 URL，保留网关路径。仅在构造请求时识别当前协议的接口名。
        return uri.AbsoluteUri.TrimEnd('/');
    }

    public static Uri BuildEndpointUrl(string baseUrl, string endpointType, string? model = null, bool stream = false)
    {
        var root = ApiRoot(baseUrl, endpointType);
        var path = NormalizeEndpointType(endpointType) switch
        {
            Responses => ResponsesPath,
            Messages => "/messages",
            Interactions => "/interactions",
            Gemini when model is null => ModelsPath,
            Gemini => $"/models/{ModelSegment(model)}:" + (stream ? "streamGenerateContent?alt=sse" : "generateContent"),
            _ => ChatPath
        };
        return new Uri(root + path, UriKind.Absolute);
    }

    public static Uri BuildModelsUrl(string baseUrl, string type = Chat) => new(ApiRoot(baseUrl, type) + ModelsPath);

    private static string ApiRoot(string baseUrl, string type)
    {
        var root = NormalizeBaseUrl(baseUrl, requireValue: true);
        var path = new Uri(root).AbsolutePath;
        var format = NormalizeEndpointType(type);
        var suffix = format switch
        {
            Chat => ChatPath,
            Responses => ResponsesPath,
            Messages => "/messages",
            Interactions => "/interactions",
            _ => null
        };
        // 已填完整接口时只移除一次后缀，保留其前缀，即使前缀是裸主机也不再补版本。
        if (suffix is not null && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return root[..^suffix.Length];
        // 直接填写裸主机时才补协议默认版本。
        if (path != "/") return root;
        return format switch
        {
            Messages => root + "/v1",
            Gemini or Interactions => root + "/v1beta",
            _ => root
        };
    }

    private static string ModelSegment(string model)
    {
        var id = model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model;
        if (id is "" or "." or ".." || id.Contains('/') || id.Contains('\\'))
            throw new ArgumentException("Google generateContent 需要单个模型 ID。");
        return Uri.EscapeDataString(id);
    }

    public static Uri BuildSearchUrl(string baseUrl, string type)
    {
        // DeepSeek 的搜索工具使用 Messages 接口。已选 Messages 时直接复用配置。
        return NormalizeEndpointType(type) == Messages
            ? BuildEndpointUrl(baseUrl, Messages)
            : new Uri(ApiRoot(baseUrl, type) + "/anthropic/v1/messages");
    }
}
