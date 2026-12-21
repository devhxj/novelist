using System.Text.Json;

namespace Novelist.Core.App;

public interface IChatCompletionClient
{
    // 可变配置的客户端在任务开始时记录配置版本，离线客户端无需配置。
    ValueTask<ModelVersion?> CaptureAsync(string provider, string model, CancellationToken token) =>
        ValueTask.FromResult<ModelVersion?>(null);

    IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
        ChatCompletionRequest request,
        CancellationToken cancellationToken);

    ValueTask<string> GenerateTextAsync(
        ChatCompletionRequest request,
        CancellationToken cancellationToken);
}

/// <summary>续跑键只包含公开配置摘要。密钥摘要仅用于核对当前任务后续请求的凭据。</summary>
public sealed record ModelVersion(string Profile, [property: System.Text.Json.Serialization.JsonIgnore] string Credential)
{
    public override string ToString() => Profile;
}

public sealed record ChatCompletionRequest(
    string ProviderName,
    string ModelId,
    string ReasoningEffort,
    IReadOnlyList<ChatCompletionMessage> Messages,
    IReadOnlyList<ChatToolDefinition>? Tools = null,
    int? MaxOutputTokens = null,
    double? TemperatureOverride = null,
    bool RequireToolCall = false,
    bool AllowParallelToolCalls = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelVersion? Version { get; init; }
}

public sealed record ChatCompletionMessage(
    string Role,
    string Content,
    string? ThinkingContent = null,
    IReadOnlyList<ChatToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record ChatToolDefinition(
    string Name,
    string Description,
    JsonElement ParametersSchema,
    bool Strict = false);

public sealed record ChatToolCall(
    string Id,
    string Name,
    string ArgumentsJson)
{
    // 仅在本轮工具回复时回传服务端的原始上下文，不写入会话，也不交给工具。
    [System.Text.Json.Serialization.JsonIgnore]
    public JsonElement? ProviderContext { get; init; }
}

public sealed record ChatToolExecutionContext(
    long NovelId,
    string SessionId,
    int TurnId,
    string ProviderName = "",
    string ModelId = "",
    string ReasoningEffort = "",
    int CurrentSequence = 0,
    string? EditBaseline = null);

public sealed record ChatToolExecutionResult(
    bool Success,
    JsonElement? Data,
    string Error,
    int? LastSequence = null)
{
    public static ChatToolExecutionResult Succeeded(JsonElement data, int? lastSequence = null)
    {
        return new ChatToolExecutionResult(true, data.Clone(), string.Empty, lastSequence);
    }

    public static ChatToolExecutionResult Failure(string error, int? lastSequence = null)
    {
        return new ChatToolExecutionResult(false, null, error, lastSequence);
    }
}

public interface ISequencedChatToolResult
{
    int LastSequence { get; }
}

public interface IChatToolExecutor
{
    IReadOnlyList<ChatToolDefinition> GetToolDefinitions(long novelId);

    ValueTask<ChatToolExecutionResult> ExecuteAsync(
        ChatToolExecutionContext context,
        ChatToolCall call,
        CancellationToken cancellationToken);
}

public enum ChatCompletionStreamEventKind
{
    Thinking,
    Content,
    Usage,
    ToolCall
}

public sealed record ChatCompletionStreamEvent(
    ChatCompletionStreamEventKind Kind,
    string Data = "",
    JsonElement? Usage = null,
    ChatToolCall? ToolCall = null);
