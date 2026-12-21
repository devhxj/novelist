using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Agent;

/// <summary>将模型响应交给 Harness，每轮只接受一次已注册的工具调用。</summary>
internal sealed class ReferenceToolChatClient(
    IChatCompletionClient completion, StoryAnalysisModel model,
    string task, int toolCount, Func<CancellationToken, ValueTask>? ensureCurrent = null,
    Action<long?>? recordUsage = null) : IChatClient
{
    // 拆章、画像和写法归纳使用同一套模型键解析规则，模型名本身可以含斜杠。
    internal static async ValueTask<StoryAnalysisModel> SelectModelAsync(
        IAppSettingsService settings, IChatCompletionClient completion, CancellationToken cancellationToken)
    {
        var config = await settings.GetSettingsAsync(cancellationToken);
        var (provider, model) = LlmModelKey.Split(config.SelectedModelKey);
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            throw new ReferenceMaterializationException(ReferenceMaterializationErrorCodes.LlmNotConfigured,
                "尚未选择文本模型。请在「语料 → 制作」选择支持工具调用的模型。");
        var selected = new StoryAnalysisModel(provider.Trim().ToLowerInvariant(), model.Trim(), config.ReasoningEffort ?? "");
        return selected with { Version = await completion.CaptureAsync(selected.Provider, selected.Model, cancellationToken) };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { } // 底层客户端由桌面运行时统一释放。

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tools = options?.Tools?.OfType<ReferenceTool>()
            .Select(t => new ChatToolDefinition(t.Name, t.Description, t.JsonSchema, Strict: true)).ToArray();
        if (tools is null || tools.Length != toolCount)
            throw new InvalidOperationException($"{task}工具未完整注册。");

        var history = new List<ChatCompletionMessage>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
            history.Add(new("system", options.Instructions));
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                    history.Add(new("tool", result.Result?.ToString() ?? "Invalid tool arguments.", ToolCallId: result.CallId));
                continue;
            }

            var calls = message.Contents.OfType<FunctionCallContent>()
                .Select(f => f.RawRepresentation as ChatToolCall ?? throw new InvalidOperationException($"{task}工具历史不完整。"))
                .ToArray();
            var thinking = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(t => t.Text));
            history.Add(new(message.Role.Value, message.Text, thinking, calls.Length == 0 ? null : calls));
        }

        var request = new ChatCompletionRequest(model.Provider, model.Model, model.Reasoning, history, tools,
            MaxOutputTokens: options!.MaxOutputTokens, TemperatureOverride: 0, RequireToolCall: true,
            AllowParallelToolCalls: false) { Version = model.Version };
        ChatToolCall? call = null;
        long? tokens = null;
        var size = 0;
        if (ensureCurrent is not null) await ensureCurrent(cancellationToken);
        await foreach (var item in completion.StreamChatAsync(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            size += item.Data.Length + (item.ToolCall?.ArgumentsJson.Length ?? 0);
            if (size > 65_536)
                throw new InvalidOperationException($"{task}响应超出长度限制。");
            switch (item.Kind)
            {
                case ChatCompletionStreamEventKind.Usage when item.Usage is { ValueKind: JsonValueKind.Object } usage:
                    // 流式用量按请求累计，重复的末帧只统计一次。
                    if (TotalTokens(usage) is long total) tokens = Math.Max(tokens ?? 0, total);
                    break;
                case ChatCompletionStreamEventKind.Thinking:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(item.Data)]);
                    break;
                case ChatCompletionStreamEventKind.Content:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, item.Data);
                    break;
                case ChatCompletionStreamEventKind.ToolCall:
                    if (call is not null || item.ToolCall is not { } next ||
                        !tools.Any(t => t.Name == next.Name) || string.IsNullOrWhiteSpace(next.Id))
                        throw new InvalidOperationException($"每轮必须且只能调用一个{task}工具。");
                    call = next;
                    break;
            }
        }

        // 等响应结束再交给 Harness，防止执行首个调用后才发现模型又提交了第二个。
        if (call is null) throw new InvalidOperationException($"模型未调用{task}工具，请检查所选模型是否支持工具调用。");
        var arguments = NovelistHarness.ParseArguments(call.ArgumentsJson);
        recordUsage?.Invoke(tokens);
        yield return new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent(call.Id, call.Name, arguments) { RawRepresentation = call }])
        {
            FinishReason = ChatFinishReason.ToolCalls
        };
    }

    private static long? TotalTokens(JsonElement usage)
    {
        long? Read(string key) => usage.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var value) && value >= 0 ? value : null;
        return Read("total_tokens") ?? (Read("input_tokens") + Read("output_tokens")) ??
            (Read("prompt_tokens") + Read("completion_tokens"));
    }
}

internal sealed class ReferenceTool(string name, string description, string schema,
    Func<AIFunctionArguments, string> invoke) : AIFunction
{
    public override string Name => name;
    public override string Description => description;
    public override JsonElement JsonSchema { get; } = JsonElement.Parse(schema);

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<object?>(invoke(arguments));
    }
}
