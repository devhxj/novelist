using System.Text.Json;
using Novelist.Contracts.App;

namespace Novelist.App.UI.Components.Chat;

public sealed class ChatUiMessage
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int TurnId { get; set; }
    public string Role { get; set; } = "assistant"; // "user" | "assistant" | "system"
    public string? SystemKind { get; set; } // "compression" | "interrupted"
    private ChoiceParseResult? _parsed;
    public string Content
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _parsed = null;
        }
    } = string.Empty;
    public ChoiceParseResult ParsedContent => _parsed ??= ChoiceBlockParser.Parse(Content);
    public string Thinking { get; set; } = string.Empty;
    public string? Error { get; set; }
    public List<ChatToolItem> ToolCalls { get; } = [];
    public List<ChatSubagentItem> Subagents { get; } = [];
    public List<ChatCorpusUsageItemPayload> CorpusUsage { get; } = [];
}

public sealed class ChatToolItem
{
    public Guid? ApprovalId { get; set; }
    public string ToolId { get; init; } = string.Empty;
    public string ToolName { get; init; } = string.Empty;
    public string Phase { get; set; } = "executing";
    public string DisplayText { get; set; } = string.Empty;
    public bool? Success { get; set; }
    public string ApprovalType { get; set; } = string.Empty; // "file_edit" | "delete" | ""
    public string ApprovalDetail { get; set; } = string.Empty;
    public string FeedbackInput { get; set; } = string.Empty;
    public bool ApprovalResolved { get; set; }
}

public sealed class ChatSubagentItem
{
    public string SubTaskId { get; init; } = string.Empty;
    public string AgentType { get; set; } = "subagent";
    public string Thinking { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool Completed { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public List<ChatToolItem> ToolCalls { get; } = [];

    public string DisplayTitle => AgentType switch
    {
        "memory" => "记忆检索员",
        "review" => "章节审稿人",
        "author_plan" => "场景规划",
        "author_draft" => "正文起草",
        "author_review" => "一致性审查",
        "author_revision" => "正文修订",
        _ => $"子任务 ({SubTaskId})"
    };

    public string Status => Cancelled ? "已停止" : Error is not null ? "失败" : Completed ? "已完成" : "推演中";
}

/// <summary>
/// 历史会话完整回放与事件辅助（W1-03 / W1-05 / W1-06）：
/// 保留主回合、语料用量卡、工具调用记录、子 Agent 摘要、压缩分隔与中断提示。
/// </summary>
public static class ChatHistoryReplayer
{
    public static List<ChatUiMessage> Replay(IReadOnlyList<SessionMessagePayload> rawMessages)
    {
        var result = new List<ChatUiMessage>();
        if (rawMessages is null || rawMessages.Count == 0)
        {
            return result;
        }

        var assistantByTurn = new Dictionary<int, ChatUiMessage>();

        ChatUiMessage GetOrCreateAssistantForTurn(int turnId, string fallbackId)
        {
            if (turnId > 0 && assistantByTurn.TryGetValue(turnId, out var existing))
            {
                return existing;
            }

            var created = new ChatUiMessage
            {
                Id = fallbackId,
                TurnId = turnId,
                Role = "assistant"
            };
            result.Add(created);
            if (turnId > 0)
            {
                assistantByTurn[turnId] = created;
            }

            return created;
        }

        foreach (var m in rawMessages)
        {
            if (!m.ToFrontend)
            {
                continue;
            }

            // 1. 语料注入用量事件（role=system, event_type=corpus_usage）
            if (string.Equals(m.EventType, "corpus_usage", StringComparison.OrdinalIgnoreCase))
            {
                var items = ParseCorpusUsage(m.ExtraMetadata);
                if (items.Count > 0)
                {
                    var target = GetOrCreateAssistantForTurn(m.TurnId, $"corpus-{m.Id}");
                    target.CorpusUsage.AddRange(items);
                }

                continue;
            }

            // 2. 上下文压缩分隔线
            if (string.Equals(m.EventType, "compression", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new ChatUiMessage
                {
                    Id = $"comp-{m.Id}",
                    TurnId = m.TurnId,
                    Role = "system",
                    SystemKind = "compression",
                    Content = string.IsNullOrWhiteSpace(m.Content) ? "上下文已压缩" : m.Content
                });
                continue;
            }

            // 3. 用户主动停止 / 系统中断提示
            if (string.Equals(m.EventType, "user_stopped", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.EventType, "system_interrupted", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new ChatUiMessage
                {
                    Id = $"int-{m.Id}",
                    TurnId = m.TurnId,
                    Role = "system",
                    SystemKind = "interrupted",
                    Content = string.IsNullOrWhiteSpace(m.Content)
                        ? (m.EventType == "user_stopped" ? "本轮生成已由用户停止" : "本轮生成被中断")
                        : m.Content
                });
                continue;
            }

            // 4. 子 Agent 消息归集到对应主回合的 Subagents 卡片，不作为顶层气泡泄漏
            var isSubagent = !string.IsNullOrWhiteSpace(m.SubTaskId) ||
                             (!string.IsNullOrWhiteSpace(m.AgentType) &&
                              !string.Equals(m.AgentType, "main", StringComparison.OrdinalIgnoreCase));
            if (isSubagent)
            {
                if (string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var parent = GetOrCreateAssistantForTurn(m.TurnId, $"turn-{m.TurnId}-{m.Id}");
                    var subId = string.IsNullOrWhiteSpace(m.SubTaskId) ? $"sub-{m.Id}" : m.SubTaskId;
                    var sub = parent.Subagents.FirstOrDefault(s => s.SubTaskId == subId);
                    if (sub is null)
                    {
                        sub = new ChatSubagentItem
                        {
                            SubTaskId = subId,
                            AgentType = string.IsNullOrWhiteSpace(m.AgentType) ? "subagent" : m.AgentType,
                            Completed = true
                        };
                        parent.Subagents.Add(sub);
                    }

                    if (m.EventType == "subagent_stopped")
                    {
                        sub.Cancelled = true;
                        sub.Completed = false;
                        continue;
                    }
                    if (m.EventType == "subagent_error")
                    {
                        sub.Error = m.Content;
                        continue;
                    }
                    sub.ToolCalls.AddRange(ParseToolDisplays(m.ExtraMetadata));
                    if (!string.IsNullOrWhiteSpace(m.ThinkingContent))
                    {
                        sub.Thinking += m.ThinkingContent;
                    }

                    if (!string.IsNullOrWhiteSpace(m.Content))
                    {
                        sub.Content = string.IsNullOrEmpty(sub.Content)
                            ? m.Content
                            : $"{sub.Content}\n\n{m.Content}";
                    }
                }

                continue;
            }

            // 5. 主回合用户消息
            if (string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new ChatUiMessage
                {
                    Id = m.Id.ToString(),
                    TurnId = m.TurnId,
                    Role = "user",
                    Content = m.Content
                });
                continue;
            }

            // 6. 主回合助手消息（合并同一 TurnId 先前挂载的 corpus_usage 与工具显示记录）
            if (string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                var target = GetOrCreateAssistantForTurn(m.TurnId, m.Id.ToString());
                if (!string.IsNullOrWhiteSpace(m.ThinkingContent))
                {
                    target.Thinking = string.IsNullOrEmpty(target.Thinking)
                        ? m.ThinkingContent
                        : $"{target.Thinking}\n{m.ThinkingContent}";
                }

                if (!string.IsNullOrWhiteSpace(m.Content))
                {
                    target.Content = string.IsNullOrEmpty(target.Content)
                        ? m.Content
                        : $"{target.Content}\n\n{m.Content}";
                }

                foreach (var tool in ParseToolDisplays(m.ExtraMetadata))
                {
                    if (!target.ToolCalls.Any(t => t.ToolId == tool.ToolId))
                    {
                        target.ToolCalls.Add(tool);
                    }
                }
            }
        }

        return result;
    }

    internal static string GetApprovalType(IReadOnlyDictionary<string, object?> metadata)
        => metadata.GetValueOrDefault("approval_type") switch
        {
            string type => type,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            _ => string.Empty
        };

    public static (string ApprovalType, string Detail) ExtractApprovalSummary(IReadOnlyDictionary<string, object?>? metadata)
    {
        if (metadata is null)
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            var approvalType = GetApprovalType(metadata);
            if (metadata.GetValueOrDefault("payload") is not JsonElement { ValueKind: JsonValueKind.Object } payload)
            {
                return (approvalType, string.Empty);
            }

            if (string.Equals(approvalType, "file_edit", StringComparison.OrdinalIgnoreCase))
            {
                var path = payload.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty;
                var reason = payload.TryGetProperty("reason", out var r) ? r.GetString() ?? string.Empty : string.Empty;
                var detail = string.IsNullOrWhiteSpace(reason) ? $"目标文件：{path}" : $"目标文件：{path} · {reason}";
                return ("file_edit", detail);
            }

            if (string.Equals(approvalType, "delete", StringComparison.OrdinalIgnoreCase))
            {
                var table = payload.TryGetProperty("table", out var tb) ? tb.GetString() ?? string.Empty : string.Empty;
                var id = payload.TryGetProperty("id", out var idProp) ? idProp.ToString() : string.Empty;
                var summary = payload.TryGetProperty("deleted", out var del) ? del.GetString() ?? string.Empty : string.Empty;
                var tableCn = table switch
                {
                    "characters" => "角色",
                    "character_relations" => "角色关系",
                    "locations" => "地点",
                    "location_relations" => "地点关系",
                    "story_arcs" => "故事弧线",
                    "arc_nodes" => "弧线节点",
                    "timeline_entries" => "伏笔/时间线",
                    "reader_perspectives" => "读者认知",
                    "preferences" => "创作偏好",
                    _ => table
                };
                var detail = $"将删除 [{tableCn}] 记录 #{id}" + (string.IsNullOrWhiteSpace(summary) ? string.Empty : $"：{summary}");
                return ("delete", detail);
            }

            return (approvalType, string.Empty);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static List<ChatCorpusUsageItemPayload> ParseCorpusUsage(string? extraMetadata)
    {
        var list = new List<ChatCorpusUsageItemPayload>();
        if (string.IsNullOrWhiteSpace(extraMetadata))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(extraMetadata);
            if (!doc.RootElement.TryGetProperty("materials", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in arr.EnumerateArray())
            {
                var materialId = item.TryGetProperty("material_id", out var mid) ? mid.GetString() ?? string.Empty : string.Empty;
                var anchorId = item.TryGetProperty("anchor_id", out var aid) && aid.TryGetInt64(out var aVal) ? aVal : 0L;
                var anchorTitle = item.TryGetProperty("anchor_title", out var at) ? at.GetString() ?? string.Empty : string.Empty;
                var preview = item.TryGetProperty("text_preview", out var tp) ? tp.GetString() ?? string.Empty : string.Empty;
                var tags = new List<string>();
                if (item.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tagsEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        {
                            tags.Add(t.GetString()!);
                        }
                    }
                }

                list.Add(new ChatCorpusUsageItemPayload(materialId, anchorId, anchorTitle, preview, tags));
            }
        }
        catch (JsonException)
        {
            // 畸形元数据容错跳过。
        }

        return list;
    }

    private static List<ChatToolItem> ParseToolDisplays(string? extraMetadata)
    {
        var list = new List<ChatToolItem>();
        if (string.IsNullOrWhiteSpace(extraMetadata))
        {
            return list;
        }

        try
        {
            using var doc = JsonDocument.Parse(extraMetadata);
            if (!doc.RootElement.TryGetProperty("tool_displays", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var idx = 0;
            foreach (var item in arr.EnumerateArray())
            {
                idx++;
                var toolId = item.TryGetProperty("tool_id", out var tid) ? tid.GetString() ?? $"hist-{idx}" : $"hist-{idx}";
                var toolName = item.TryGetProperty("tool_name", out var tn) ? tn.GetString() ?? "tool" : "tool";
                var display = item.TryGetProperty("display_text", out var dt) ? dt.GetString() ?? toolName : toolName;
                var success = item.TryGetProperty("success", out var sc) && sc.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? sc.GetBoolean()
                    : !(item.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String && phase.ValueEquals("failed"));
                list.Add(new ChatToolItem
                {
                    ToolId = toolId,
                    ToolName = toolName,
                    Phase = success == false ? "failed" : "completed",
                    DisplayText = display,
                    Success = success,
                    ApprovalResolved = true
                });
            }
        }
        catch (JsonException)
        {
            // 畸形元数据容错跳过。
        }

        return list;
    }
}
