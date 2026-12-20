using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Novelist.Core.App;

namespace Novelist.Agent;

/// <summary>Adapts the configured provider to a tool-only, single-call-per-turn Harness session.</summary>
internal sealed class ChapterIndexChatClient(
    IChatCompletionClient completion, string provider, string model, string reasoningEffort) : IChatClient
{
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { } // The desktop runtime owns the underlying client.

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tools = options?.Tools?.OfType<ChapterIndexTool>()
            .Select(t => new ChatToolDefinition(t.Name, t.Description, t.JsonSchema, Strict: true)).ToArray();
        if (tools is not { Length: 2 })
            throw new InvalidOperationException("拆章工具未完整注册。");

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
                .Select(f => f.RawRepresentation as ChatToolCall ?? throw new InvalidOperationException("拆章工具历史不完整。"))
                .ToArray();
            var thinking = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(t => t.Text));
            history.Add(new(message.Role.Value, message.Text, thinking, calls.Length == 0 ? null : calls));
        }

        var request = new ChatCompletionRequest(provider, model, reasoningEffort, history, tools,
            MaxOutputTokens: options!.MaxOutputTokens, TemperatureOverride: 0, RequireToolCall: true,
            AllowParallelToolCalls: false);
        ChatToolCall? call = null;
        var size = 0;
        await foreach (var item in completion.StreamChatAsync(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            size += item.Data.Length + (item.ToolCall?.ArgumentsJson.Length ?? 0);
            if (size > 65536)
                throw new InvalidOperationException("拆章响应超出长度限制。");
            switch (item.Kind)
            {
                case ChatCompletionStreamEventKind.Thinking:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(item.Data)]);
                    break;
                case ChatCompletionStreamEventKind.Content:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, item.Data);
                    break;
                case ChatCompletionStreamEventKind.ToolCall:
                    if (call is not null || item.ToolCall is not { } next ||
                        !tools.Any(t => t.Name == next.Name) || string.IsNullOrWhiteSpace(next.Id))
                        throw new InvalidOperationException("每轮必须且只能调用一个拆章工具。");
                    call = next;
                    break;
            }
        }

        // Wait for the complete response before executing anything, including a terminal submission.
        if (call is null) throw new InvalidOperationException("模型未调用拆章工具，请检查所选模型是否支持工具调用。");
        var arguments = NovelistHarness.ParseArguments(call.ArgumentsJson);
        yield return new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent(call.Id, call.Name, arguments) { RawRepresentation = call }])
        {
            FinishReason = ChatFinishReason.ToolCalls
        };
    }
}

internal sealed class ChapterIndexTool(string name, string description, string schema,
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
