using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class StandardChatCompletionClient
{
    private async IAsyncEnumerable<ChatCompletionStreamEvent> ReadStreamAsync(
        ResolvedProvider provider, HttpContent content, [EnumeratorCancellation] CancellationToken token)
    {
        var type = provider.EndpointType;
        var chat = type == LlmEndpoint.Chat ? new ChatStream() : null;
        var responses = type == LlmEndpoint.Responses ? new ResponsesStream() : null;
        var native = LlmEndpoint.IsNative(type) ? new NativeStream(type) : null;
        var events = new List<ChatCompletionStreamEvent>(3);
        await using var stream = await content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192);
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = reader.ReadLineAsync(reads.Token);
            // 缓冲区里已有整行时直接读取。只给真正等待数据的操作计时，消费事件的时间不计入超时。
            var line = read.IsCompleted ? await read : await WaitForLineAsync(read, reads, token);
            if (line is null) throw ProviderError("模型响应在完成前中断，请重试。", true);
            if (line.Length > SseLineLimitChars) throw ProviderError("模型返回的 SSE 行过长。", false);
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line.AsMemory(5).Trim();
            if (data.Span.SequenceEqual("[DONE]"))
            {
                if (chat is null) throw ProviderError("模型未返回协议要求的结束事件。", true);
                break;
            }

            // 每帧解析后立即归还 JSON 缓冲区。跨帧保存的用量、签名和工具内容须单独复制。
            events.Clear();
            using (var document = ParseFrame(data))
            {
                var frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object) throw ProviderError("模型响应格式无效。", false);
                if (chat is not null) chat.Read(frame, events);
                else if (responses is not null) responses.Read(frame, provider.ApiKey, events);
                else native!.Read(frame, events);
            }
            foreach (var item in events) yield return item;
            if (native?.Complete == true || responses?.Complete == true) break;
        }

        // 断流或任一参数无效时，整批工具调用都不能交给宿主。
        token.ThrowIfCancellationRequested();
        var calls = chat?.Finish().ToList() ?? responses?.Calls ?? [];
        if (native is not null)
        {
            foreach (var item in native.Finish())
            {
                if (item.ToolCall is { } call) calls.Add(call);
                else yield return item;
            }
        }
        if (calls.Count > 0 && !provider.Model.SupportsTools)
            throw ProviderError("当前模型已关闭工具调用。", false);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name) || string.IsNullOrWhiteSpace(call.Id) || !ids.Add(call.Id))
                throw ProviderError("模型返回了不完整或重复的工具调用。", false);
            try
            {
                if (JsonElement.Parse(call.ArgumentsJson).ValueKind != JsonValueKind.Object)
                    throw ProviderError("工具参数必须是 JSON 对象。", false);
            }
            catch (JsonException) { throw ProviderError("模型未返回完整的工具参数。", false); }
        }
        foreach (var call in calls) yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: call);
        if (responses?.Usage is { } usage) yield return new(ChatCompletionStreamEventKind.Usage, Usage: usage);
    }

    private static JsonDocument ParseFrame(ReadOnlyMemory<char> data)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { throw ProviderError("模型返回了不完整的流式数据。", false); }
    }

    internal TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(120);

    private async ValueTask<string?> WaitForLineAsync(
        ValueTask<string?> read, CancellationTokenSource reads, CancellationToken token)
    {
        try
        {
            return await read.AsTask().WaitAsync(StreamIdleTimeout, reads.Token);
        }
        catch (TimeoutException)
        {
            // WaitAsync 只结束等待，仍需取消底层读取。
            reads.Cancel();
            token.ThrowIfCancellationRequested();
            throw ProviderError($"等待模型回复超过 {(int)StreamIdleTimeout.TotalSeconds} 秒没有任何数据，请重试。", true);
        }
    }
}
