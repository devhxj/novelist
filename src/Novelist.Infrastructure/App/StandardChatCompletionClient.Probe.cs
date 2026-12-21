using System.Text;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class StandardChatCompletionClient
{
    // 仅向当前草稿地址发送合成对话。不加载工作区，不注册或执行任何真实工具。
    internal async ValueTask ProbeAsync(TestConnectionPayload input, CancellationToken token)
    {
        var url = LlmEndpoint.BuildEndpointUrl(input.BaseUrl, input.EndpointType, input.ModelId, stream: true);
        var model = new ModelInfoPayload(input.ModelId, input.ModelId, 0, 1024, false, [], false);
        var provider = new ResolvedProvider(input.ProviderName, input.EndpointType, url, input.ApiKey, 0, model, null);
        var schema = JsonElement.Parse("""
            {"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false}
            """);
        var first = new ChatCompletionRequest(provider.Key, model.Id, "",
            [new("user", "Call probe once with value ok. After receiving its result, reply only with the exact result text.")],
            [new("probe", "Return a test code.", schema, Strict: true)],
            MaxOutputTokens: 1024, TemperatureOverride: 0, RequireToolCall: true, AllowParallelToolCalls: false);
        var (text, thinking, calls) = await RoundAsync(first);
        if (calls is not [{ Name: "probe" } call] || JsonElement.Parse(call.ArgumentsJson).Str("value") != "ok")
            throw ProviderError("未收到预期的工具调用，请检查模型和 API 格式。", false);

        // 第二轮才提供随机值，避免把普通问候或固定回复误判为回传成功。
        var code = Guid.NewGuid().ToString("N")[..10];
        var second = first with
        {
            RequireToolCall = false,
            Messages = [.. first.Messages, new("assistant", text, thinking, [call]), new("tool", code, ToolCallId: call.Id, ToolName: call.Name)]
        };
        var reply = await RoundAsync(second);
        if (reply.Calls.Count != 0 || reply.Text.Trim() != code)
            throw ProviderError("已收到工具调用，但模型未正确回传检测码。", false);

        async Task<(string Text, string Thinking, List<ChatToolCall> Calls)> RoundAsync(ChatCompletionRequest request)
        {
            var payload = BuildPayload(provider, request, stream: true, titleGeneration: false);
            using var response = await SendAsync(provider, payload, token);
            var output = new StringBuilder();
            var reasoning = new StringBuilder();
            var tools = new List<ChatToolCall>();
            await foreach (var item in ReadStreamAsync(provider, response.Content, token))
            {
                if (item.Kind == ChatCompletionStreamEventKind.Content) output.Append(item.Data);
                if (item.Kind == ChatCompletionStreamEventKind.Thinking) reasoning.Append(item.Data);
                if (item.ToolCall is { } tool) tools.Add(tool);
                if (output.Length + reasoning.Length > 16384)
                    throw ProviderError("工具检测的响应过长。", false);
            }
            return (output.ToString(), reasoning.ToString(), tools);
        }
    }
}
