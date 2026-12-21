using System.Text;
using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class FileSystemChatSessionService
{
    private sealed class ChatTurn(
        FileSystemChatSessionService owner,
        ChatToolExecutionContext context,
        AvailableModelPayload model,
        bool compressed,
        SubagentRunRequest? subagent = null,
        AuthorWritingGuide? guide = null,
        Func<CancellationToken, ValueTask>? checkInputs = null) : IChatTurnHandler
    {
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private readonly List<ExecutedChatToolCall> _outputs = [];
        private JsonElement? _usage;
        private bool _compressed = compressed;
        public int Sequence { get; private set; } = context.CurrentSequence;

        public async Task<string> RunAsync(IReadOnlyList<ChatCompletionMessage> messages, CancellationToken cancellationToken)
        {
            if (checkInputs is not null) await checkInputs(cancellationToken);
            var tools = !model.SupportsTools ? [] : subagent is null
                ? owner._toolExecutor?.GetToolDefinitions(context.NovelId) ?? []
                : owner.GetSubagentToolDefinitions(context.NovelId, subagent.AgentType);
            var writing = subagent?.AgentType.StartsWith("author_", StringComparison.Ordinal) == true;
            var request = new ChatCompletionRequest(context.ProviderName, context.ModelId, context.ReasoningEffort,
                WithGuide(messages, guide), tools, MaxOutputTokens: writing ? 8192 : null) { Version = owner._turnVersion.Value };
            try
            {
                await owner._agentRunner.RunAsync(owner._completion, request, subagent?.AgentType ?? "main",
                    writing ? 5 : subagent is null ? MaxToolLoopCount : MaxSubagentLoopCount, this, cancellationToken);
            }
            finally
            {
                // 后续调用取消时，前面已经执行的工具仍可能改过文件，必须保留执行记录。
                if (_outputs.Count != 0) await FlushExecutedToolsAsync();
            }
            cancellationToken.ThrowIfCancellationRequested();
            var text = _text.ToString();
            if (subagent is null)
            {
                await owner.PersistAssistantMessageAsync(context.SessionId, context.TurnId, text,
                    _thinking.ToString(), _usage, cancellationToken);
            }
            else if (text.Length > 0 || _thinking.Length > 0)
            {
                await owner.SaveSubagentReplyAsync(subagent, text, _thinking.ToString(), cancellationToken);
            }
            return text;
        }

        public async ValueTask OnUpdateAsync(ChatCompletionStreamEvent update, CancellationToken cancellationToken)
        {
            int type;
            switch (update.Kind)
            {
                case ChatCompletionStreamEventKind.Thinking:
                    _thinking.Append(update.Data);
                    type = 0;
                    break;
                case ChatCompletionStreamEventKind.Content:
                    _text.Append(update.Data);
                    type = 2;
                    break;
                case ChatCompletionStreamEventKind.Usage:
                    if (update.Usage is not { } raw) return;
                    _usage = BuildUsagePayload(raw, model);
                    type = 4;
                    break;
                default:
                    throw new InvalidOperationException("工具调用必须通过执行器处理。");
            }
            Sequence = await owner.EmitAgentEventAsync(context.SessionId, context.TurnId, Sequence, type,
                type == 4 ? null : update.Data, type == 4 ? _usage : null, null, subagent?.ToolId, cancellationToken,
                subagent?.AgentType);
        }

        public async ValueTask<string> InvokeToolAsync(ChatToolCall call, CancellationToken cancellationToken)
        {
            if (checkInputs is not null) await checkInputs(cancellationToken);
            var output = await owner.ExecuteToolCallAsync(context.NovelId, context.SessionId, context.TurnId,
                context.ProviderName, context.ModelId, context.ReasoningEffort, Sequence, call,
                subagent is null ? null : SubagentAllowedTools(subagent.AgentType),
                subagent?.ToolId, subagent?.AgentType ?? "main", cancellationToken);
            Sequence = output.Seq;
            _outputs.Add(output);
            return FormatToolResultJson(output.Result);
        }

        private async ValueTask FlushExecutedToolsAsync()
        {
            var executed = _outputs.ToArray();
            _outputs.Clear();
            if (subagent is null)
                await owner.PersistToolRoundAsync(context.SessionId, context.TurnId,
                    _text.ToString(), _thinking.ToString(), _usage, executed, CancellationToken.None);
            else
                await owner.PersistSubagentToolRoundAsync(subagent, _text.ToString(), _thinking.ToString(),
                    executed, CancellationToken.None);

            _text.Clear();
            _thinking.Clear();
        }

        public async ValueTask<IReadOnlyList<ChatCompletionMessage>?> OnToolRoundCompletedAsync(
            IReadOnlyList<ChatCompletionMessage> history, CancellationToken cancellationToken)
        {
            if (_outputs.Count == 0) throw new InvalidOperationException("本轮缺少工具执行记录。");
            await FlushExecutedToolsAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (checkInputs is not null) await checkInputs(cancellationToken);
            if (_compressed || !ShouldAutoCompress(_usage)) return null;
            var result = subagent is null
                ? await owner.CompressSessionContextAsync(context.SessionId, context.NovelId, context.TurnId,
                    context.ProviderName, context.ModelId, context.ReasoningEffort, Sequence, null, cancellationToken)
                : await owner.CompressSubagentContextAsync(subagent, history, Sequence, cancellationToken);
            _compressed = true;
            Sequence = result.Seq;
            return WithGuide(result.Messages, guide);
        }
    }
}
