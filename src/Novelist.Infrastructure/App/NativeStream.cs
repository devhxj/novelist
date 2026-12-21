using System.Text;
using System.Text.Json;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

/// <summary>单次请求的增量解码。等到结束标记才提交工具，防止中断的参数触发执行。</summary>
internal sealed class NativeStream(string format)
{
    private readonly List<ChatToolCall> _calls = [];
    private readonly List<JsonElement> _thoughts = [];
    // 多个工具的参数增量可能交错到达，按响应中的序号独立拼接。
    private readonly Dictionary<int, Block> _blocks = [];
    private readonly SortedDictionary<int, ChatToolCall> _ordered = [];
    private int _input;
    private int _output;
    public bool Complete { get; private set; }

    public void Read(JsonElement frame, List<ChatCompletionStreamEvent> events)
    {
        if (frame.Str("type") == "error" || frame.Str("event_type") is "error" or "interaction.failed" ||
            frame.Get("error").ValueKind == JsonValueKind.Object)
            throw new InvalidOperationException("模型服务返回流式错误，请检查接口和模型配置。");
        switch (format)
        {
            case LlmEndpoint.Messages: ReadMessages(frame, events); break;
            case LlmEndpoint.Gemini: ReadGemini(frame, events); break;
            default: ReadInteraction(frame, events); break;
        }
    }

    private void ReadMessages(JsonElement frame, List<ChatCompletionStreamEvent> events)
    {
        var delta = frame.Get("delta");
        switch (frame.Str("type"))
        {
            case "message_start":
                _input = Count(frame.Get("message").Get("usage"), "input_tokens");
                break;
            case "content_block_start":
                Start(frame, frame.Get("content_block"));
                break;
            case "content_block_delta":
                if (delta.Str("text") is { Length: > 0 } text) events.Add(new(ChatCompletionStreamEventKind.Content, text));
                if (delta.Str("thinking") is { Length: > 0 } thinking) events.Add(new(ChatCompletionStreamEventKind.Thinking, thinking));
                if (delta.Str("type") == "input_json_delta") Append(frame, delta.Str("partial_json"));
                break;
            case "content_block_stop":
                Stop(frame, "tool_use", "input");
                break;
            case "message_delta":
                if (delta.Str("stop_reason") is not ("" or "end_turn" or "tool_use" or "stop_sequence"))
                    throw new InvalidOperationException("Messages 响应未正常结束，请检查输出限制和工具配置。");
                _output = Count(frame.Get("usage"), "output_tokens");
                break;
            case "message_stop":
                Complete = true;
                break;
        }
    }

    private void ReadGemini(JsonElement frame, List<ChatCompletionStreamEvent> events)
    {
        var candidate = frame.FirstItem("candidates");
        foreach (var part in candidate.Get("content").Items("parts"))
        {
            if (part.Str("text") is { Length: > 0 } text)
                events.Add(new(part.Get("thought").ValueKind == JsonValueKind.True
                    ? ChatCompletionStreamEventKind.Thinking : ChatCompletionStreamEventKind.Content, text));
            if (part.Get("functionCall") is { ValueKind: JsonValueKind.Object } call)
            {
                var id = call.Str("id");
                var signature = part.Get("thoughtSignature");
                _calls.Add(Call(id.Length == 0 ? $"local_{Guid.NewGuid():N}" : id, call.Str("name"), call.Get("args"),
                    signature.ValueKind == JsonValueKind.String ? signature.Clone() : null));
            }
        }
        if (frame.Get("usageMetadata") is { ValueKind: JsonValueKind.Object } usage)
        {
            _input = Count(usage, "promptTokenCount");
            _output = Math.Max(Count(usage, "candidatesTokenCount"), Count(usage, "totalTokenCount") - _input);
        }
        if (candidate.Str("finishReason") is { Length: > 0 } reason)
        {
            if (reason != "STOP") throw new InvalidOperationException("Google 模型未正常结束，请检查输出限制和工具参数。");
            Complete = true;
        }
    }

    private void ReadInteraction(JsonElement frame, List<ChatCompletionStreamEvent> events)
    {
        var delta = frame.Get("delta");
        switch (frame.Str("event_type"))
        {
            case "step.start":
                Start(frame, frame.Get("step"));
                break;
            case "step.delta":
                if (delta.Str("type") == "text" && delta.Str("text") is { Length: > 0 } text)
                    events.Add(new(ChatCompletionStreamEventKind.Content, text));
                if (delta.Str("type") == "arguments_delta") Append(frame, delta.Str("arguments"));
                if (delta.Str("type") == "thought_signature" && delta.Str("signature") is { Length: > 0 } signature)
                    _thoughts.Add(AotJson.SerializeToElement(new Dictionary<string, object?>
                        { ["type"] = "thought", ["signature"] = signature }));
                break;
            case "step.stop":
                Stop(frame, "function_call", "arguments");
                break;
            case "interaction.completed":
                var interaction = frame.Get("interaction");
                if (interaction.Str("status") is not ("completed" or "requires_action"))
                    throw new InvalidOperationException("Google Interactions 未完成。");
                var usage = interaction.Get("usage");
                _input = Count(usage, "total_input_tokens");
                _output = Math.Max(Count(usage, "total_output_tokens"), Count(usage, "total_tokens") - _input);
                Complete = true;
                break;
        }
    }

    private sealed record Block(JsonElement Data, JsonElement? Context)
    {
        public StringBuilder Arguments { get; } = new();
    }

    private static int Index(JsonElement frame) =>
        frame.Get("index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var i) && i >= 0
            ? i : throw new InvalidOperationException("模型响应缺少有效的内容序号。");

    private void Start(JsonElement frame, JsonElement data)
    {
        var index = Index(frame);
        JsonElement? context = null;
        if (data.Str("type") == "function_call" && _thoughts.Count > 0)
        {
            context = AotJson.SerializeToElement(new Dictionary<string, object?> { ["items"] = _thoughts }).Get("items");
            _thoughts.Clear();
        }
        var saved = data.Str("type") is "tool_use" or "function_call" ? data.Clone() : default;
        if (_ordered.ContainsKey(index) || !_blocks.TryAdd(index, new(saved, context)))
            throw new InvalidOperationException("模型返回了重复的内容序号。");
    }

    private void Append(JsonElement frame, string fragment)
    {
        if (!_blocks.TryGetValue(Index(frame), out var block) || block.Data.Str("type") is not ("tool_use" or "function_call"))
            throw new InvalidOperationException("工具参数缺少对应的调用。");
        if (block.Arguments.Length + fragment.Length > 2 * 1024 * 1024)
            throw new InvalidOperationException("工具参数超出长度限制。");
        block.Arguments.Append(fragment);
    }

    private void Stop(JsonElement frame, string kind, string field)
    {
        var index = Index(frame);
        if (!_blocks.Remove(index, out var block))
            throw new InvalidOperationException("模型响应缺少对应的内容块。");
        var data = block.Data;
        if (data.Str("type") != kind) return;
        var args = block.Arguments.Length > 0 ? JsonElement.Parse(block.Arguments.ToString()) : data.Get(field);
        _ordered.Add(index, Call(data.Str("id"), data.Str("name"), args, block.Context));
    }

    private static ChatToolCall Call(string id, string name, JsonElement args, JsonElement? context)
    {
        if (id.Length == 0 || name.Length == 0 || args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            throw new InvalidOperationException("模型返回的工具参数不完整。");
        var json = args.ValueKind == JsonValueKind.Object ? args.GetRawText() : "{}";
        return new(id, name, json) { ProviderContext = context };
    }

    public IEnumerable<ChatCompletionStreamEvent> Finish()
    {
        if (!Complete || _blocks.Count > 0)
            throw new InvalidOperationException("模型返回的数据流中断，请重试。");
        if (_input > 0 || _output > 0)
            yield return new(ChatCompletionStreamEventKind.Usage, Usage: AotJson.SerializeToElement(new Dictionary<string, object?>
                { ["input_tokens"] = _input, ["output_tokens"] = _output, ["total_tokens"] = (long)_input + _output }));
        foreach (var call in _calls.Concat(_ordered.Values)) yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: call);
    }

    private static int Count(JsonElement usage, string key) =>
        usage.Get(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) && n > 0 ? n : 0;
}
