using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Map = System.Collections.Generic.Dictionary<string, object?>;

namespace Novelist.Infrastructure.App;

/// <summary>在 HTTP 边界转换文本和工具协议。工具执行仍由宿主统一审批。</summary>
internal static class NativeApi
{
    public static Map Payload(string type, ChatCompletionRequest request, bool stream, int limit, double temperature)
    {
        var system = string.Join("\n\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content));
        var history = request.Messages.Where(m => m.Role != "system").ToArray();
        var tools = request.Tools ?? [];
        Map Tool(ChatToolDefinition tool, string schema)
        {
            var spec = new Map { ["name"] = tool.Name, ["description"] = tool.Description };
            spec[schema] = tool.ParametersSchema.ValueKind == JsonValueKind.Object
                ? tool.ParametersSchema : JsonElement.Parse("""{"type":"object","properties":{}}""");
            return spec;
        }

        if (type == LlmEndpoint.Messages)
        {
            var body = new Map
            {
                ["model"] = request.ModelId, ["stream"] = stream, ["max_tokens"] = limit,
                ["temperature"] = temperature,
                ["messages"] = Turns(history, anthropic: true)
            };
            if (system.Length > 0) body["system"] = system;
            if (tools.Count > 0)
            {
                body["tools"] = tools.Select(t => Tool(t, "input_schema"));
                body["tool_choice"] = new Map
                {
                    ["type"] = request.RequireToolCall ? "any" : "auto",
                    ["disable_parallel_tool_use"] = !request.AllowParallelToolCalls
                };
            }
            return body;
        }

        if (type == LlmEndpoint.Gemini)
        {
            var body = new Map
            {
                ["contents"] = Turns(history, anthropic: false),
                ["generationConfig"] = new Map { ["maxOutputTokens"] = limit, ["temperature"] = temperature }
            };
            if (system.Length > 0) body["systemInstruction"] = new Map { ["parts"] = new[] { new Map { ["text"] = system } } };
            if (tools.Count > 0)
            {
                body["tools"] = new[] { new Map { ["functionDeclarations"] = tools.Select(t => Tool(t, "parametersJsonSchema")) } };
                if (request.RequireToolCall)
                    body["toolConfig"] = new Map { ["functionCallingConfig"] = new Map { ["mode"] = "ANY" } };
            }
            return body;
        }

        // Interactions 使用无状态历史，避免在供应商侧创建可继续访问的会话。
        var config = new Map { ["max_output_tokens"] = limit, ["temperature"] = temperature };
        var result = new Map
        {
            ["model"] = request.ModelId, ["stream"] = stream, ["store"] = false,
            ["input"] = Steps(history), ["generation_config"] = config
        };
        if (system.Length > 0) result["system_instruction"] = system;
        if (tools.Count > 0)
        {
            result["tools"] = tools.Select(t =>
            {
                var spec = Tool(t, "parameters");
                spec["type"] = "function";
                return spec;
            });
            if (request.RequireToolCall) config["tool_choice"] = "any";
        }
        return result;
    }

    private static List<Map> Turns(ChatCompletionMessage[] history, bool anthropic)
    {
        var turns = new List<Map>();
        var names = new Dictionary<string, string>();
        var parts = new List<Map>();
        string? previous = null;
        foreach (var message in history)
        {
            var role = message.Role == "assistant" ? (anthropic ? "assistant" : "model") : "user";
            if (role != previous)
            {
                parts = [];
                turns.Add(new Map { ["role"] = role, [anthropic ? "content" : "parts"] = parts });
                previous = role;
            }
            if (message.Role == "tool")
            {
                var id = message.ToolCallId ?? "";
                if (anthropic)
                    parts.Add(new Map { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = message.Content });
                else
                {
                    var reply = new Map { ["name"] = names.GetValueOrDefault(id, message.ToolName ?? ""),
                        ["response"] = new Map { ["result"] = message.Content } };
                    if (!id.StartsWith("local_", StringComparison.Ordinal)) reply["id"] = id;
                    parts.Add(new Map { ["functionResponse"] = reply });
                }
                continue;
            }
            if (!string.IsNullOrEmpty(message.Content))
                parts.Add(anthropic ? Text(message.Content) : new Map { ["text"] = message.Content });
            foreach (var call in message.ToolCalls ?? [])
            {
                names[call.Id] = call.Name;
                var args = JsonElement.Parse(call.ArgumentsJson);
                if (anthropic)
                {
                    parts.Add(new Map { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = args });
                    continue;
                }
                var function = new Map { ["name"] = call.Name, ["args"] = args };
                if (!call.Id.StartsWith("local_", StringComparison.Ordinal)) function["id"] = call.Id;
                var part = new Map { ["functionCall"] = function };
                if (call.ProviderContext is { ValueKind: JsonValueKind.String } signature) part["thoughtSignature"] = signature;
                parts.Add(part);
            }
        }
        return turns;
    }

    private static IEnumerable<object> Steps(ChatCompletionMessage[] history)
    {
        var names = new Dictionary<string, string>();
        foreach (var message in history)
        {
            if (message.Role == "tool")
            {
                var id = message.ToolCallId ?? "";
                yield return new Map { ["type"] = "function_result", ["call_id"] = id,
                    ["name"] = names.GetValueOrDefault(id, message.ToolName ?? ""), ["result"] = new[] { Text(message.Content) } };
                continue;
            }
            if (!string.IsNullOrEmpty(message.Content))
                yield return new Map { ["type"] = message.Role == "assistant" ? "model_output" : "user_input",
                    ["content"] = new[] { Text(message.Content) } };
            foreach (var call in message.ToolCalls ?? [])
            {
                names[call.Id] = call.Name;
                if (call.ProviderContext is { ValueKind: JsonValueKind.Array } context)
                    foreach (var step in context.EnumerateArray()) yield return step;
                yield return new Map { ["type"] = "function_call", ["id"] = call.Id, ["name"] = call.Name,
                    ["arguments"] = JsonElement.Parse(call.ArgumentsJson) };
            }
        }
    }

    private static Map Text(string text) => new() { ["type"] = "text", ["text"] = text };

    internal static JsonElement Get(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;
    internal static string Str(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.String } text ? text.GetString() ?? "" : "";
    internal static JsonElement FirstItem(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0 ? array[0] : default;
    internal static IEnumerable<JsonElement> Items(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static IReadOnlyList<ModelInfoPayload> ReadModels(byte[] body, string type)
    {
        var root = JsonElement.Parse(body);
        if (type == LlmEndpoint.Messages)
            return root.Items("data").Where(m => m.Str("id") != "").Select(m => new ModelInfoPayload(m.Str("id"),
                m.Str("display_name") is { Length: > 0 } name ? name : m.Str("id"), 0, 0, false, [], false) { SupportsTools = false }).ToArray();
        static int Limit(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? Math.Clamp(n, 0, 4_000_000) : 0;
        return root.Items("models").Where(m => m.Str("name").StartsWith("models/", StringComparison.Ordinal))
            .Select(m => new ModelInfoPayload(m.Str("name")[7..],
                m.Str("displayName") is { Length: > 0 } name ? name : m.Str("name")[7..],
                Limit(m.Get("inputTokenLimit")), Limit(m.Get("outputTokenLimit")), false, [], false) { SupportsTools = false }).ToArray();
    }

    public static string ReadText(string type, JsonElement root)
    {
        var blocks = type switch
        {
            LlmEndpoint.Messages => root.Items("content"),
            LlmEndpoint.Gemini => root.FirstItem("candidates").Get("content").Items("parts"),
            _ => root.Items("steps").Where(s => s.Str("type") == "model_output").SelectMany(s => s.Items("content"))
        };
        var text = string.Concat(blocks.Where(p => p.Get("thought").ValueKind != JsonValueKind.True).Select(p => p.Str("text")));
        return text;
    }
}
