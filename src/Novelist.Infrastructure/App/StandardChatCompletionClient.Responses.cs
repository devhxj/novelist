using System.Text.Json;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class StandardChatCompletionClient
{
    private static Dictionary<string, object?> BuildResponsesPayload(
        ResolvedProvider provider,
        ChatCompletionRequest request,
        bool stream,
        bool titleGeneration)
    {
        var maxOutputTokens = ResolveMaxOutputTokens(provider, request, titleGeneration);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = provider.Model.Id,
            ["input"] = ToResponsesInput(request.Messages),
            ["stream"] = stream,
            ["temperature"] = ResolveTemperature(provider, request),
            ["max_output_tokens"] = maxOutputTokens
        };

        if (request.Tools is { Count: > 0 })
        {
            payload["tools"] = request.Tools.Select(ToResponsesToolDefinition).ToArray();
            payload["tool_choice"] = request.RequireToolCall ? "required" : "auto";
            if (!request.AllowParallelToolCalls) payload["parallel_tool_calls"] = false;
        }

        if (provider.Model.SupportsThinking)
        {
            var reasoningEffort = NormalizeOptionalText(request.ReasoningEffort, nameof(request.ReasoningEffort), 128);

            if (reasoningEffort.Length > 0)
            {
                payload["reasoning"] = new Dictionary<string, object?> { ["effort"] = reasoningEffort };
            }
        }

        return payload;
    }

    private static IReadOnlyList<Dictionary<string, object?>> ToResponsesInput(
        IReadOnlyList<ChatCompletionMessage> messages)
    {
        var input = new List<Dictionary<string, object?>>();
        foreach (var message in messages)
        {
            var role = NormalizeRequiredText(message.Role, nameof(message.Role), 32);
            if (role == "tool")
            {
                input.Add(new Dictionary<string, object?>
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = NormalizeRequiredText(message.ToolCallId, nameof(message.ToolCallId), 512),
                    ["output"] = message.Content ?? string.Empty
                });
                continue;
            }

            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                input.Add(new Dictionary<string, object?>
                {
                    ["role"] = role,
                    ["content"] = message.Content
                });
            }

            if (message.ToolCalls is not { Count: > 0 })
            {
                continue;
            }

            foreach (var call in message.ToolCalls)
            {
                input.Add(new Dictionary<string, object?>
                {
                    ["type"] = "function_call",
                    ["call_id"] = NormalizeRequiredText(call.Id, nameof(call.Id), 512),
                    ["name"] = NormalizeRequiredText(call.Name, nameof(call.Name), 128),
                    ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson
                });
            }
        }

        return input;
    }

    private static Dictionary<string, object?> ToResponsesToolDefinition(ChatToolDefinition tool)
    {
        var definition = new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["name"] = NormalizeRequiredText(tool.Name, nameof(tool.Name), 128),
            ["description"] = NormalizeOptionalText(tool.Description, nameof(tool.Description), 4096),
            ["parameters"] = tool.ParametersSchema.ValueKind == JsonValueKind.Undefined
                ? EmptyObjectSchema
                : tool.ParametersSchema
        };
        if (tool.Strict)
        {
            definition["strict"] = true;
        }

        return definition;
    }

    private sealed class ResponsesStream
    {
        public List<ChatToolCall> Calls { get; } = [];
        public bool Complete { get; private set; }
        public JsonElement? Usage { get; private set; }

        public void Read(JsonElement frame, string apiKey, List<ChatCompletionStreamEvent> events)
        {
            if (frame.Get("error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw ProviderError("模型返回了流式错误。", false);
            var response = frame.Get("response");
            var delta = frame.Str("delta");
            switch (frame.Str("type"))
            {
                case "response.output_text.delta" when delta.Length > 0:
                    events.Add(new(ChatCompletionStreamEventKind.Content, delta));
                    break;
                case "response.reasoning_text.delta" or "response.reasoning_summary_text.delta" when delta.Length > 0:
                    events.Add(new(ChatCompletionStreamEventKind.Thinking, delta));
                    break;
                case "response.output_item.done":
                    var item = frame.Get("item");
                    if (item.Str("type") != "function_call") break;
                    if (item.Str("status") is not ("" or "completed"))
                        throw ProviderError("工具调用未完成。", false);
                    var id = item.Str("call_id") is { Length: > 0 } callId ? callId : item.Str("id");
                    Calls.Add(new(id, item.Str("name"), item.Str("arguments")));
                    break;
                case "response.completed":
                    if (response.ValueKind != JsonValueKind.Object || response.Str("status") is not ("" or "completed") ||
                        response.Get("error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                        throw ProviderError("模型响应未正常完成。", false);
                    if (response.Get("usage") is { ValueKind: JsonValueKind.Object } usage) Usage = usage.Clone();
                    Complete = true;
                    break;
                case "response.incomplete":
                    var reason = response.Get("incomplete_details").Str("reason");
                    throw ProviderError(reason is "max_output_tokens" or "length"
                        ? $"模型输出预算耗尽（{reason}），请降低推理力度或减小输出需求后重试。"
                        : "模型响应不完整，请重试。", false);
                case "response.failed" or "error":
                    var message = frame.Str("type") == "error" ? frame.Str("message") : response.Get("error").Str("message");
                    if (apiKey.Length > 0) message = message.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
                    throw WithBurstProtectionGuidance(ProviderError("模型服务返回失败。" + message, true));
            }
        }
    }
}
