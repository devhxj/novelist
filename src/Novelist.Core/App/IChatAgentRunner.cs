namespace Novelist.Core.App;

/// <summary>Owns model iteration and tool dispatch for one main or nested agent turn.</summary>
public interface IChatAgentRunner
{
    Task RunAsync(
        IChatCompletionClient completion,
        ChatCompletionRequest request,
        string agentName,
        int maximumRounds,
        IChatTurnHandler handler,
        CancellationToken cancellationToken);
}

/// <summary>Session-owned side effects. Calls are serialized within a turn.</summary>
public interface IChatTurnHandler
{
    ValueTask OnUpdateAsync(ChatCompletionStreamEvent update, CancellationToken cancellationToken);

    ValueTask<string> InvokeToolAsync(ChatToolCall call, CancellationToken cancellationToken);

    /// <summary>Persist the completed batch before the next model call. Return a replacement history after compression.</summary>
    ValueTask<IReadOnlyList<ChatCompletionMessage>?> OnToolRoundCompletedAsync(
        IReadOnlyList<ChatCompletionMessage> history, CancellationToken cancellationToken);
}
