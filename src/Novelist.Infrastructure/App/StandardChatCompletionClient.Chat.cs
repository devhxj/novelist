using System.Text;
using System.Text.Json;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class StandardChatCompletionClient
{
    private static Dictionary<string, object?> ChatPayload(
        ResolvedProvider provider, ChatCompletionRequest request, bool stream, bool titleGeneration)
    {
        var messages = request.Messages.Select(message =>
        {
            var item = new Dictionary<string, object?>
            {
                ["role"] = NormalizeRequiredText(message.Role, nameof(message.Role), 32)
            };

            if (message.Role == "tool")
            {
                item["content"] = message.Content ?? string.Empty;
                item["tool_call_id"] = NormalizeRequiredText(message.ToolCallId, nameof(message.ToolCallId), 512);
                return item;
            }

            item["content"] = message.Content ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(message.ThinkingContent))
            {
                item["reasoning_content"] = message.ThinkingContent;
            }

            if (message.ToolCalls is { Count: > 0 })
            {
                item["tool_calls"] = message.ToolCalls.Select(ToOpenAiToolCall).ToArray();
            }

            return item;
        }).ToArray();

        var maxOutputTokens = ResolveMaxOutputTokens(provider, request, titleGeneration);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = provider.Model.Id,
            ["messages"] = messages,
            ["stream"] = stream,
            ["temperature"] = ResolveTemperature(provider, request),
            ["max_tokens"] = maxOutputTokens
        };

        if (stream)
        {
            payload["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true };
        }

        // DeepSeek 标准接口的强制调用需要关闭思考，严格模式只适用于 beta 地址。
        var deepSeek = provider.Key == "deepseek";
        var strict = !deepSeek || provider.EndpointUrl.AbsolutePath.StartsWith("/beta/", StringComparison.Ordinal);
        if (request.Tools is { Count: > 0 })
        {
            payload["tools"] = request.Tools.Select(t => ToOpenAiToolDefinition(strict ? t : t with { Strict = false })).ToArray();
            payload["tool_choice"] = request.RequireToolCall ? "required" : "auto";
            if (!request.AllowParallelToolCalls && !deepSeek) payload["parallel_tool_calls"] = false;
        }

        if (deepSeek && (request.RequireToolCall || !provider.Model.SupportsThinking || titleGeneration))
        {
            payload["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
        }
        else if (provider.Model.SupportsThinking)
        {
            if (deepSeek)
                payload["thinking"] = new Dictionary<string, object?> { ["type"] = "enabled" };
            var reasoningEffort = NormalizeOptionalText(request.ReasoningEffort, nameof(request.ReasoningEffort), 128);

            if (reasoningEffort.Length > 0)
            {
                payload["reasoning_effort"] = reasoningEffort;
            }
        }

        return payload;
    }

    private sealed class ChatStream
    {
        private readonly Dictionary<int, StreamingToolCall> _calls = [];

        public void Read(JsonElement root, List<ChatCompletionStreamEvent> events)
        {
            if (root.Get("error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw ProviderError("聊天请求返回错误，请检查模型和网关。", false);
            if (root.Get("usage") is { ValueKind: JsonValueKind.Object } usage)
                events.Add(new(ChatCompletionStreamEventKind.Usage, Usage: usage.Clone()));
            var choice = root.FirstItem("choices");
            var finish = choice.Str("finish_reason");
            if (finish is not ("" or "stop" or "tool_calls"))
                throw ProviderError(finish == "length" ? "模型输出预算耗尽。" : "聊天响应未正常结束。", false);
            var delta = choice.Get("delta");
            if (delta.Str("reasoning_content") is { Length: > 0 } thinking)
                events.Add(new(ChatCompletionStreamEventKind.Thinking, thinking));
            if (delta.Str("content") is { Length: > 0 } text)
                events.Add(new(ChatCompletionStreamEventKind.Content, text));

            if (delta.Get("tool_calls") is not { ValueKind: JsonValueKind.Array } calls) return;
            foreach (var item in calls.EnumerateArray())
            {
                var index = item.Get("index");
                var i = index.ValueKind == JsonValueKind.Undefined ? 0 :
                    index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var n) && n >= 0
                        ? n : throw ProviderError("工具调用序号无效。", false);
                if (!_calls.TryGetValue(i, out var call)) _calls[i] = call = new();
                var function = item.Get("function");
                if (item.Str("id") is { Length: > 0 } id)
                {
                    if (call.Id.Length > 0 && call.Id != id) throw ProviderError("工具调用编号冲突。", false);
                    call.Id = id;
                }
                if (function.Str("name") is { Length: > 0 } name)
                {
                    if (call.Name.Length > 0 && call.Name != name) throw ProviderError("工具调用名称冲突。", false);
                    call.Name = name;
                }
                var fragment = function.Str("arguments");
                if (call.Arguments.Length + fragment.Length > SseLineLimitChars)
                    throw ProviderError("工具参数超出长度限制。", false);
                call.Arguments.Append(fragment);
            }
        }

        public IEnumerable<ChatToolCall> Finish() => _calls.OrderBy(pair => pair.Key)
            .Select(pair => new ChatToolCall(pair.Value.Id, pair.Value.Name, pair.Value.Arguments.ToString()));
    }

    private sealed class StreamingToolCall
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Arguments { get; } = new();
    }

    private static Dictionary<string, object?> ToOpenAiToolDefinition(ChatToolDefinition tool)
    {
        var function = new Dictionary<string, object?>
        {
            ["name"] = NormalizeRequiredText(tool.Name, nameof(tool.Name), 128),
            ["description"] = NormalizeOptionalText(tool.Description, nameof(tool.Description), 4096),
            ["parameters"] = tool.ParametersSchema.ValueKind == JsonValueKind.Undefined
                ? EmptyObjectSchema
                : tool.ParametersSchema
        };
        if (tool.Strict)
        {
            function["strict"] = true;
        }

        return new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = function
        };
    }

    private static Dictionary<string, object?> ToOpenAiToolCall(ChatToolCall call)
    {
        return new Dictionary<string, object?>
        {
            ["id"] = NormalizeRequiredText(call.Id, nameof(call.Id), 512),
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = NormalizeRequiredText(call.Name, nameof(call.Name), 128),
                ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson
            }
        };
    }
}
