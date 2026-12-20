using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.Agent;

/// <summary>One isolated Harness per run. Nested invocations have their own history, tools and budget.</summary>
public sealed class MafChatAgentRunner : IChatAgentRunner
{
    public async Task RunAsync(IChatCompletionClient completion, ChatCompletionRequest request,
        string agentName, int maximumRounds, IChatTurnHandler handler, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumRounds, 1);
        cancellationToken.ThrowIfCancellationRequested();
        using var client = new TurnClient(completion, request, handler, maximumRounds, agentName);
        var options = new ChatOptions
        {
            Tools = request.Tools?.Select(t => (AITool)new SessionTool(t, handler)).ToList(),
            AllowMultipleToolCalls = request.AllowParallelToolCalls,
            MaxOutputTokens = request.MaxOutputTokens
        };
        // Allow the client to checkpoint the last batch and report exhaustion before another provider call.
        var agent = NovelistHarness.Create(client, agentName, string.Empty, options, maximumRounds + 1);
        var messages = request.Messages.Select(m => new ChatMessage(new ChatRole(m.Role), m.Content)
        {
            RawRepresentation = m
        });
        await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var content in update.Contents)
            {
                // Tool phases come from the executor, including approval and nested-agent events.
                if (content is FunctionResultContent { Exception: { } failure })
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                if (content.RawRepresentation is ChatCompletionStreamEvent delta)
                    await handler.OnUpdateAsync(delta, cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!client.Finished) throw new InvalidOperationException("对话在工具执行期间意外结束。");
    }

    private sealed class SessionTool(ChatToolDefinition definition, IChatTurnHandler handler) : AIFunction
    {
        public override string Name => definition.Name;
        public override string Description => definition.Description;
        public override JsonElement JsonSchema => definition.ParametersSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = FunctionInvokingChatClient.CurrentContext?.CallContent;
            if (content?.RawRepresentation is not ChatToolCall call || call.Id != content.CallId || call.Name != Name)
                throw new InvalidOperationException("工具调用与本轮请求不匹配。");
            return await handler.InvokeToolAsync(call, cancellationToken);
        }
    }

    private sealed class TurnClient(IChatCompletionClient completion, ChatCompletionRequest request,
        IChatTurnHandler handler, int maximumRounds, string agentName) : IChatClient
    {
        private int _round;
        private int _mappedCount;
        private IReadOnlyList<ChatCompletionMessage> _providerHistory = [];
        private readonly Dictionary<string, ChatToolCall> _pending = new(StringComparer.Ordinal);
        public bool Finished { get; private set; }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { } // The composition root owns the shared completion client.

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var history = messages.ToList();
            _providerHistory = MapHistory(history);
            _mappedCount = history.Count;
            if (_round > 0)
            {
                // Keep a compressed prefix even after further tool calls in the same turn.
                _providerHistory = await handler.OnToolRoundCompletedAsync(_providerHistory, cancellationToken)
                    ?? _providerHistory;
            }
            if (++_round > maximumRounds)
                throw new BridgeRequestException(BridgeErrorCodes.LlmProviderError,
                    agentName == "main" ? "工具调用轮次过多，已中止。" : "子 Agent 工具调用轮次过多，已中止。");

            var calls = new List<AIContent>();
            var next = request with { Messages = _providerHistory };
            await foreach (var item in completion.StreamChatAsync(next, cancellationToken).WithCancellation(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Kind == ChatCompletionStreamEventKind.ToolCall)
                {
                    if (item.ToolCall is not { } call || string.IsNullOrWhiteSpace(call.Id) ||
                        request.Tools?.Any(t => t.Name == call.Name) != true || !_pending.TryAdd(call.Id, call))
                        throw new InvalidOperationException("模型返回了未授权的工具或重复的工具调用编号。");
                    calls.Add(new FunctionCallContent(call.Id, call.Name, NovelistHarness.ParseArguments(call.ArgumentsJson))
                        { RawRepresentation = call });
                    continue;
                }

                AIContent content = item.Kind switch
                {
                    ChatCompletionStreamEventKind.Thinking => new TextReasoningContent(item.Data),
                    ChatCompletionStreamEventKind.Content => new TextContent(item.Data),
                    ChatCompletionStreamEventKind.Usage => new UsageContent(MapUsage(item.Usage)),
                    _ => throw new InvalidOperationException("无法识别模型返回的事件。")
                };
                content.RawRepresentation = item;
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            }

            // Dispatch only after the provider finished the complete batch and every call was validated.
            Finished = calls.Count == 0;
            yield return new ChatResponseUpdate(ChatRole.Assistant, calls)
            {
                FinishReason = Finished ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls
            };
        }

        private IReadOnlyList<ChatCompletionMessage> MapHistory(List<ChatMessage> history)
        {
            var messages = new List<ChatCompletionMessage>(_providerHistory);
            foreach (var message in history.Skip(_mappedCount))
            {
                if (message.RawRepresentation is ChatCompletionMessage original)
                {
                    messages.Add(original);
                    continue;
                }
                if (message.Role == ChatRole.Tool)
                {
                    foreach (var result in message.Contents.OfType<FunctionResultContent>())
                    {
                        if (result.Exception is not null)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(result.Exception);
                        if (!_pending.Remove(result.CallId, out var call) || result.Result is not string json)
                            throw new InvalidOperationException("无法匹配工具执行结果。");
                        messages.Add(new("tool", json, ToolCallId: call.Id, ToolName: call.Name));
                    }
                    continue;
                }

                var batch = new List<ChatToolCall>();
                foreach (var function in message.Contents.OfType<FunctionCallContent>())
                {
                    if (function.RawRepresentation is not ChatToolCall call)
                        throw new InvalidOperationException("缺少模型的原始工具调用。");
                    batch.Add(call);
                }
                var reasoning = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(t => t.Text));
                messages.Add(new(message.Role.Value, message.Text, reasoning.Length > 0 ? reasoning : null,
                    batch.Count > 0 ? batch : null));
            }
            if (_pending.Count > 0) throw new InvalidOperationException("工具结果不完整。");
            return messages;
        }

        private static UsageDetails MapUsage(JsonElement? usage)
        {
            long? Count(string key) => usage is { ValueKind: JsonValueKind.Object } raw &&
                raw.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var value)
                    ? value : null;
            return new UsageDetails
            {
                InputTokenCount = Count("input_tokens") ?? Count("prompt_tokens"),
                OutputTokenCount = Count("output_tokens") ?? Count("completion_tokens"),
                TotalTokenCount = Count("total_tokens")
            };
        }
    }
}
