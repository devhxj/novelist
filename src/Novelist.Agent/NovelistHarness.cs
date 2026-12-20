using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Novelist.Agent;

internal static class NovelistHarness
{
    // All tools are provided by the host. File writes and approvals stay with Novelist.
    public static HarnessAgent Create(IChatClient client, string name, string instructions, ChatOptions options, int iterations)
        => new(client, new HarnessAgentOptions
        {
            Name = name,
            HarnessInstructions = instructions,
            ChatOptions = options,
            MaximumIterationsPerRequest = iterations,
            DisableAgentSkillsProvider = true,
            DisableWebSearch = true,
            DisableToolAutoApproval = true,
            DisableFileMemory = true,
            DisableTodoProvider = true,
            DisableAgentModeProvider = true,
            DisableOpenTelemetry = true
        });

    public static Dictionary<string, object?> ParseArguments(string json)
    {
        JsonElement root;
        try
        {
            root = JsonElement.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("模型工具参数不是合法的 JSON。", ex);
        }
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("模型工具参数必须是对象。");
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!args.TryAdd(property.Name, property.Value)) throw new InvalidOperationException("模型工具参数重复。");
        return args;
    }
}
