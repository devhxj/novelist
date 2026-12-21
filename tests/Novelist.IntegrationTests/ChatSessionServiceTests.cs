using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Novelist.Agent;
using Novelist.App.UI.Components.Chat;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class ChatSessionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ChatCreatesSessionPersistsMessagesUpdatesSettingsAndEmitsOrderedEvents()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var completion = new ScriptedChatCompletionClient(
            [
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Thinking, "先构思"),
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "雾起"),
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "旧城。"),
                new ChatCompletionStreamEvent(
                    ChatCompletionStreamEventKind.Usage,
                    string.Empty,
                    JsonSerializer.SerializeToElement(new { total_tokens = 7 }))
            ],
            title: "雾中旧城");
        var service = CreateService(options, novelService, settings, completion, events);

        var result = await service.ChatAsync(
            new ChatInputPayload(
                SessionId: "",
                NovelId: novel.Id,
                Message: "写一个开场",
                ProviderName: "test",
                ModelId: "model-a",
                ReasoningEffort: "high"),
            CancellationToken.None);

        Assert.StartsWith($"sess_{novel.Id}_", result.SessionId, StringComparison.Ordinal);
        Assert.Equal(1, result.TurnId);
        Assert.Equal("雾起旧城。", result.FinalText);

        var storedSettings = await settings.GetSettingsAsync(CancellationToken.None);
        Assert.Equal(result.SessionId, storedSettings.LastSessionId);

        var sessions = await service.GetSessionsAsync(new GetSessionsPayload(novel.Id, 1, 20, ""), CancellationToken.None);
        var meta = Assert.Single(sessions.Items);
        Assert.Equal(result.SessionId, meta.SessionId);
        Assert.Equal("雾中旧城", meta.Title);
        Assert.Equal(1, sessions.Total);
        Assert.Equal(1, sessions.TotalPages);

        var detail = await service.GetSessionAsync(result.SessionId, CancellationToken.None);
        Assert.Equal(novel.Id, detail.NovelId);
        Assert.Equal("model-a", detail.Model);
        Assert.Equal("high", detail.ReasoningEffort);
        Assert.Equal(1, detail.LastTurnId);
        Assert.NotNull(detail.Usage);
        Assert.Equal(7, detail.Usage.Value.GetProperty("total_tokens").GetInt32());

        var messages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        Assert.Collection(
            messages,
            user =>
            {
                Assert.Equal("user", user.Role);
                Assert.Equal("写一个开场", user.Content);
                Assert.True(user.ToFrontend);
                Assert.True(user.ToApi);
            },
            assistant =>
            {
                Assert.Equal("assistant", assistant.Role);
                Assert.Equal("雾起旧城。", assistant.Content);
                Assert.Equal("先构思", assistant.ThinkingContent);
                Assert.True(assistant.ToFrontend);
                Assert.True(assistant.ToApi);
            });

        Assert.Equal(
            ["chat:session_created", "chat:started", "agent:1", "agent:1", "agent:1", "agent:1", "chat:title_updated"],
            events.Events.Select(item => item.Name).ToArray());
        Assert.Equal(1, events.Events[1].Payload.GetProperty("turn_id").GetInt32());
        Assert.All(events.Events.Where(e => e.Name == "agent:1"), e =>
            Assert.Equal(result.SessionId, e.Payload.GetProperty("session_id").GetString()));
        Assert.Equal(1, events.Events[2].Payload.GetProperty("seq").GetInt32());
        Assert.Equal(0, events.Events[2].Payload.GetProperty("type").GetInt32());
        Assert.Equal(2, events.Events[3].Payload.GetProperty("type").GetInt32());
        Assert.Equal(4, events.Events[5].Payload.GetProperty("type").GetInt32());

        Assert.Single(completion.Requests);
        Assert.Equal("test", completion.Requests[0].ProviderName);
        Assert.Equal("model-a", completion.Requests[0].ModelId);
        Assert.Contains(completion.Requests[0].Messages, message =>
            message.Role == "user" && message.Content == "写一个开场");
    }

    [Fact]
    public async Task ChatCommitsPendingUserAndAiWorkspaceChanges()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var versionControl = new GitVersionControlService(options);
        var novelService = new FileSystemNovelService(options, settings, versionControl);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("版本对话", "", ""), CancellationToken.None);
        var workspace = Path.Combine(options.DefaultDataDirectory, "novels", novel.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await File.WriteAllTextAsync(Path.Combine(workspace, "novelist.md"), "user changed before chat");
        var completion = new WorkspaceMutatingCompletionClient(
            Path.Combine(workspace, "novelist.md"),
            "ai changed during chat");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            new RecordingBridgeEventSink(),
            versionControl: versionControl);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "继续", "test", "model-a", ""),
            CancellationToken.None);

        Assert.Equal(1, result.TurnId);
        var log = await versionControl.GetLogAsync(novel.Id, null, 10, CancellationToken.None);
        Assert.Contains(log, commit => commit.Message == "turn 1: user manual changes");
        Assert.Contains(log, commit => commit.Message == "turn 1: AI changes");
    }

    [Fact]
    public async Task ChatInjectsInitialSystemSkillContextAndSlashSkillPrompt()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "旧城疑案", "悬疑"), CancellationToken.None);
        var content = new FileSystemChapterContentService(options, novelService);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, "novelist.md", "## 当前进展\n林岚正在调查旧城门。"),
            CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(options.DefaultDataDirectory, "novels", novel.Id.ToString(), "skills"));
        await File.WriteAllTextAsync(
            Path.Combine(options.DefaultDataDirectory, "novels", novel.Id.ToString(), "skills", "always-style.md"),
            """
            ---
            name: always-style
            description: 常驻风格
            mode: always
            ---

            保持冷峻克制的叙述风格。
            """);
        await File.WriteAllTextAsync(
            Path.Combine(options.DefaultDataDirectory, "novels", novel.Id.ToString(), "skills", "scene-tool.md"),
            """
            ---
            name: scene-tool
            description: 场景推进方法
            mode: auto
            ---

            用场景目标推进剧情。
            """);
        Directory.CreateDirectory(Path.Combine(options.DefaultDataDirectory, "skills"));
        await File.WriteAllTextAsync(
            Path.Combine(options.DefaultDataDirectory, "skills", "manual-review.md"),
            """
            ---
            name: manual-review
            description: 手动审稿指令
            mode: manual
            ---

            逐条检查动机、线索和章末钩子。
            """);

        var completion = new ScriptedChatCompletionClient(
            [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "收到。")],
            title: "技能上下文");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            new RecordingBridgeEventSink(),
            chapterContent: content);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "/manual-review 请审一下第一章", "test", "model-a", ""),
            CancellationToken.None);

        var request = Assert.Single(completion.Requests);
        Assert.Contains(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("【常驻技能】", StringComparison.Ordinal) &&
            message.Content.Contains("保持冷峻克制", StringComparison.Ordinal));
        var catalog = Assert.Single(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("<available_skills>", StringComparison.Ordinal));
        Assert.Contains("scene-tool: 场景推进方法", catalog.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("manual-review", catalog.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("always-style", catalog.Content, StringComparison.Ordinal);
        Assert.Contains(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("书名：长夜档案", StringComparison.Ordinal) &&
            message.Content.Contains("林岚正在调查旧城门", StringComparison.Ordinal));

        var userMessages = request.Messages.Where(message => message.Role == "user").ToArray();
        Assert.Equal(2, userMessages.Length);
        Assert.Contains("用户启用了快捷指令「manual-review」", userMessages[0].Content, StringComparison.Ordinal);
        Assert.Contains("逐条检查动机", userMessages[0].Content, StringComparison.Ordinal);
        Assert.Equal("/manual-review 请审一下第一章", userMessages[1].Content);

        var frontendMessages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        Assert.DoesNotContain(frontendMessages, message =>
            message.Content.Contains("逐条检查动机", StringComparison.Ordinal));
        Assert.Contains(frontendMessages, message =>
            message.Role == "user" &&
            message.Content == "/manual-review 请审一下第一章" &&
            message.ToFrontend);
    }

    [Fact]
    public async Task ChatWithChapterNumberInjectsReferenceCorpusAndReportsUsage()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var planning = new FileSystemPlanningService(options, novelService);
        await planning.UpdateChapterPlanAsync(
            novel.Id,
            new UpdateChapterPlanPayload(Scope: "next", Content: "林岚在雨夜门口与守门人对峙，确认水痕线索。"),
            CancellationToken.None);

        var anchors = new RecordingAnchorServiceForCorpus();
        var events = new RecordingBridgeEventSink();
        var completion = new ScriptedChatCompletionClient(
            [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "雨声压低了整条街。")],
            title: "语料注入");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            events,
            referenceAnchors: anchors,
            planning: planning);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "帮我细化本章", "test", "model-a", "", ChapterNumber: 1),
            CancellationToken.None);

        var request = Assert.Single(completion.Requests);
        var corpusMessage = Assert.Single(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("<reference-corpus>", StringComparison.Ordinal));
        Assert.Contains("雨声压低了整条街的呼吸", corpusMessage.Content, StringComparison.Ordinal);
        Assert.Contains("全局雨夜参考", corpusMessage.Content, StringComparison.Ordinal);
        Assert.Contains("第 1 章", corpusMessage.Content, StringComparison.Ordinal);
        Assert.Equal("林岚在雨夜门口与守门人对峙，确认水痕线索。", anchors.LastSearchQuery);

        var usage = Assert.Single(result.CorpusUsage ?? []);
        Assert.Equal("mat-rain-001", usage.MaterialId);
        Assert.Equal("全局雨夜参考", usage.AnchorTitle);
        Assert.Contains("delayed_reaction", usage.Tags);

        var injectionEvent = Assert.Single(
            events.Events,
            recorded => recorded.Name == $"agent:{result.TurnId}" &&
                recorded.Payload.ValueKind == JsonValueKind.Object &&
                recorded.Payload.TryGetProperty("type", out var type) &&
                type.GetInt32() == 3);
        Assert.True(injectionEvent.Payload.TryGetProperty("tool_name", out var toolName));
        Assert.Equal("corpus_injection", toolName.GetString());
        Assert.True(injectionEvent.Payload.TryGetProperty("metadata", out var metadata));
        Assert.True(metadata.GetProperty("automatic").GetBoolean());
        Assert.Equal(1, metadata.GetProperty("materials").GetArrayLength());

        // 用量持久化为 corpus_usage 前端事件消息：历史重放可恢复用量卡。
        var frontendMessages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        var usageEvent = Assert.Single(frontendMessages, message =>
            message.EventType == "corpus_usage");
        Assert.True(usageEvent.ToFrontend);
        Assert.False(usageEvent.ToApi);
        using (var usageJson = JsonDocument.Parse(usageEvent.ExtraMetadata ?? throw new InvalidOperationException("corpus_usage metadata missing.")))
        {
            Assert.True(usageJson.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal(1, usageJson.RootElement.GetProperty("materials").GetArrayLength());
        }
    }

    [Fact]
    public async Task ChatInjectionFailureDegradesTurnAndKeepsUserMessage()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var planning = new FileSystemPlanningService(options, novelService);
        await planning.UpdateChapterPlanAsync(
            novel.Id,
            new UpdateChapterPlanPayload(Scope: "next", Content: "林岚在雨夜门口与守门人对峙。"),
            CancellationToken.None);

        var anchors = new RecordingAnchorServiceForCorpus
        {
            SearchException = new InvalidOperationException("sqlite disk I/O error")
        };
        var events = new RecordingBridgeEventSink();
        var completion = new ScriptedChatCompletionClient(
            [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "先按直写推进本章。")],
            title: "注入失败降级");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            events,
            referenceAnchors: anchors,
            planning: planning);

        // 注入检索抛错不应让整个回合失败：回合正常完成、用户消息落库。
        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "帮我细化本章", "test", "model-a", "", ChapterNumber: 1),
            CancellationToken.None);

        Assert.Null(result.CorpusUsage);
        var request = Assert.Single(completion.Requests);
        Assert.DoesNotContain(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("<reference-corpus>", StringComparison.Ordinal));
        Assert.Contains(request.Messages, message =>
            message.Role == "user" &&
            message.Content == "帮我细化本章");

        var injectionEvent = Assert.Single(
            events.Events,
            recorded => recorded.Name == $"agent:{result.TurnId}" &&
                recorded.Payload.ValueKind == JsonValueKind.Object &&
                recorded.Payload.TryGetProperty("type", out var type) &&
                type.GetInt32() == 3);
        Assert.Equal("corpus_injection", injectionEvent.Payload.GetProperty("tool_name").GetString());
        Assert.Equal("failed", injectionEvent.Payload.GetProperty("phase").GetString());
        Assert.Contains("sqlite disk I/O error", injectionEvent.Payload.GetProperty("error").GetString(), StringComparison.Ordinal);

        var frontendMessages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        Assert.Contains(frontendMessages, message => message.Role == "user" && message.Content == "帮我细化本章");
        var failureEvent = Assert.Single(frontendMessages, message => message.EventType == "corpus_usage");
        using (var failureJson = JsonDocument.Parse(failureEvent.ExtraMetadata ?? throw new InvalidOperationException("corpus_usage metadata missing.")))
        {
            Assert.False(failureJson.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Contains("sqlite disk I/O error", failureJson.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ChatInjectionReplacesPreviousCorpusContextWithinSession()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var planning = new FileSystemPlanningService(options, novelService);
        await planning.UpdateChapterPlanAsync(
            novel.Id,
            new UpdateChapterPlanPayload(Scope: "next", Content: "林岚在雨夜门口与守门人对峙，确认水痕线索。"),
            CancellationToken.None);

        var completion = new ScriptedChatCompletionClient(
            [
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "第一回合。"),
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "第二回合。"),
            ],
            title: "注入不累积");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            new RecordingBridgeEventSink(),
            referenceAnchors: new RecordingAnchorServiceForCorpus(),
            planning: planning);

        var first = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "细化本章第一回合", "test", "model-a", "", ChapterNumber: 1),
            CancellationToken.None);
        await service.ChatAsync(
            new ChatInputPayload(first.SessionId, novel.Id, "细化本章第二回合", "test", "model-a", "", ChapterNumber: 1),
            CancellationToken.None);

        Assert.Equal(2, completion.Requests.Count);
        var secondRequest = completion.Requests[1];
        // 旧注入停用留档：API 上下文只携带最近一条语料注入消息。
        var corpusMessages = secondRequest.Messages.Where(message =>
            message.Role == "system" &&
            message.Content.Contains("<reference-corpus>", StringComparison.Ordinal)).ToArray();
        Assert.Single(corpusMessages);
        Assert.Contains("第二回合", secondRequest.Messages.Last(message => message.Role == "user").Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatWithoutChapterNumberSkipsReferenceCorpusInjection()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var planning = new FileSystemPlanningService(options, novelService);
        await planning.UpdateChapterPlanAsync(
            novel.Id,
            new UpdateChapterPlanPayload(Scope: "next", Content: "任意计划"),
            CancellationToken.None);

        var completion = new ScriptedChatCompletionClient(
            [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "普通对话。")],
            title: "无注入");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            new RecordingBridgeEventSink(),
            referenceAnchors: new RecordingAnchorServiceForCorpus(),
            planning: planning);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "聊聊剧情", "test", "model-a", ""),
            CancellationToken.None);

        var request = Assert.Single(completion.Requests);
        Assert.DoesNotContain(request.Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("<reference-corpus>", StringComparison.Ordinal));
        Assert.Null(result.CorpusUsage);
    }

    [Fact]
    public async Task CompressContextRebuildsActiveVersionAndNextChatUsesSummary()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var completion = new ScriptedChatCompletionClient(
            [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "继续写。")],
            title: "压缩摘要");
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            new RecordingBridgeEventSink());

        var first = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "第一轮设定", "test", "model-a", ""),
            CancellationToken.None);
        var compressed = await service.CompressContextAsync(
            new CompressInputPayload(first.SessionId, "test", "model-a"),
            CancellationToken.None);

        Assert.Equal(2, compressed.TurnId);
        var detail = await service.GetSessionAsync(first.SessionId, CancellationToken.None);
        Assert.Equal(2, detail.ActiveVersion);
        Assert.Equal(2, detail.LastTurnId);
        var messages = await service.GetSessionMessagesAsync(first.SessionId, CancellationToken.None);
        Assert.Contains(messages, message =>
            message.TurnId == 2 &&
            message.Role == "system" &&
            message.EventType == "compression" &&
            message.ToFrontend);

        await service.ChatAsync(
            new ChatInputPayload(first.SessionId, novel.Id, "继续", "test", "model-a", ""),
            CancellationToken.None);
        var nextRequest = completion.Requests.Last();
        Assert.Contains(nextRequest.Messages, message =>
            message.Role == "user" &&
            message.Content.Contains("上下文已压缩", StringComparison.Ordinal));
        Assert.Contains(nextRequest.Messages, message =>
            message.Role == "user" &&
            message.Content.Contains("压缩摘要", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChatAutoCompressesWhenPreviousUsageExceedsBudget()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var completion = new ScriptedChatCompletionClient(
            [
                new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "收到。"),
                new ChatCompletionStreamEvent(
                    ChatCompletionStreamEventKind.Usage,
                    string.Empty,
                    JsonSerializer.SerializeToElement(new { total_tokens = 30_000 }))
            ],
            title: "自动摘要");
        var service = CreateService(options, novelService, settings, completion, events);

        var first = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "第一轮", "test", "model-a", ""),
            CancellationToken.None);
        var detail = await service.GetSessionAsync(first.SessionId, CancellationToken.None);
        Assert.NotNull(detail.Usage);
        Assert.Equal(32_000, detail.Usage.Value.GetProperty("context_window").GetInt32());
        Assert.True(detail.Usage.Value.GetProperty("usage_ratio").GetDouble() > 80);

        await service.ChatAsync(
            new ChatInputPayload(first.SessionId, novel.Id, "第二轮", "test", "model-a", ""),
            CancellationToken.None);

        Assert.Contains(events.Events, item =>
            item.Name == "agent:2" &&
            item.Payload.GetProperty("type").GetInt32() == 6 &&
            item.Payload.GetProperty("compression_phase").GetString() == "compressing");
        Assert.Contains(events.Events, item =>
            item.Name == "agent:2" &&
            item.Payload.GetProperty("type").GetInt32() == 6 &&
            item.Payload.GetProperty("compression_phase").GetString() == "done" &&
            item.Payload.GetProperty("summary").GetString() == "自动摘要");
        Assert.Contains(completion.Requests.Last().Messages, message =>
            message.Role == "user" &&
            message.Content.Contains("自动摘要", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetSessionsPaginatesAndSearchesMessageContent()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("群星边境", "", ""), CancellationToken.None);
        var service = CreateService(
            options,
            novelService,
            settings,
            new ScriptedChatCompletionClient([new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "收到")], "标题"),
            new RecordingBridgeEventSink());

        var first = await service.ChatAsync(new ChatInputPayload("", novel.Id, "alpha needle", "test", "model-a", ""), CancellationToken.None);
        var second = await service.ChatAsync(new ChatInputPayload("", novel.Id, "beta", "test", "model-a", ""), CancellationToken.None);

        var page = await service.GetSessionsAsync(new GetSessionsPayload(novel.Id, 1, 1, ""), CancellationToken.None);
        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(second.SessionId, page.Items[0].SessionId);

        var search = await service.GetSessionsAsync(new GetSessionsPayload(novel.Id, 1, 20, "needle"), CancellationToken.None);
        var found = Assert.Single(search.Items);
        Assert.Equal(first.SessionId, found.SessionId);
    }

    [Fact]
    public async Task ActiveSessionRejectsConcurrentInputAndCompressionBeforeWritingHistory()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new("并发对话", "", ""), default);
        var other = await novels.CreateNovelAsync(new("另一本", "", ""), default);
        var events = new RecordingBridgeEventSink();
        var service = CreateService(options, novels, settings, new BlockingChatCompletionClient(), events);
        var input = new ChatInputPayload("", novel.Id, "持续生成", "test", "model-a", "");
        var first = service.ChatAsync(input, default).AsTask();
        var started = await events.WaitForEventAsync("chat:started", TimeSpan.FromSeconds(5));
        var session = started.Payload.GetProperty("session_id").GetString()!;
        var duplicate = input with { SessionId = session, Message = "不应保存" };
        try
        {
            await Assert.ThrowsAsync<BridgeRequestException>(() => service.ChatAsync(duplicate, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<BridgeRequestException>(() => service.CompressContextAsync(new(session, "test", "model-a"), default).AsTask());
            Assert.False(first.IsCompleted);
        }
        finally { await service.CancelChatAsync(session, default); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAsync<BridgeRequestException>(() =>
            service.ChatAsync(duplicate with { NovelId = other.Id }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var user = Assert.Single(await service.GetSessionMessagesAsync(session, default), m => m.Role == "user");
        Assert.Equal(input.Message, user.Content);
    }

    [Fact]
    public async Task CancellationAfterToolExecutionPersistsOnlyCompletedCalls()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new("工具中断", "", ""), default);
        using var cts = new CancellationTokenSource();
        var tools = new RecordingChatToolExecutor { AfterCall = cts.Cancel };
        var client = new ToolLoopChatCompletionClient([[Search("finished"), Search("skipped")]], "标题");
        var service = CreateService(options, novels, settings, client, new RecordingBridgeEventSink(), tools);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ChatAsync(new("", novel.Id, "查找", "test", "model-a", ""), cts.Token).AsTask());
        Assert.Equal(["finished"], tools.Invocations);
        var session = (await settings.GetSettingsAsync(default)).LastSessionId!;
        var history = await service.GetSessionMessagesAsync(session, default);
        Assert.Contains("finished", Assert.Single(history, m => m.Role == "tool").ExtraMetadata);
        Assert.Contains(history, m => m.EventType == "system_interrupted");
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task CancelChatStopsActiveStreamAndPersistsUserStoppedMarker()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("无声城", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var service = CreateService(
            options,
            novelService,
            settings,
            new BlockingChatCompletionClient(),
            events);

        var chatTask = service.ChatAsync(
            new ChatInputPayload("", novel.Id, "持续生成", "test", "model-a", ""),
            CancellationToken.None).AsTask();

        var started = await events.WaitForEventAsync("chat:started", TimeSpan.FromSeconds(3));
        var sessionId = started.Payload.GetProperty("session_id").GetString()!;
        await service.CancelChatAsync(sessionId, CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await chatTask);

        var messages = await service.GetSessionMessagesAsync(sessionId, CancellationToken.None);
        Assert.Contains(messages, message =>
            message.Role == "system" &&
            message.EventType == "user_stopped" &&
            message.ToFrontend);
    }

    [Fact]
    public async Task CancelChatRejectsEmptySessionIdInsteadOfSilentlySucceeding()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var service = CreateService(
            options,
            novelService,
            settings,
            new BlockingChatCompletionClient(),
            new RecordingBridgeEventSink());

        // 作者在 chat:started 之前按下停止时会话 id 还是空的。静默返回会让 UI
        // 以为已经取消，生成其实还在跑；报错才能让前端挂起意图并在拿到 id 后补发。
        foreach (var emptyId in new[] { "", "   " })
        {
            var failure = await Assert.ThrowsAsync<BridgeRequestException>(
                async () => await service.CancelChatAsync(emptyId, CancellationToken.None));
            Assert.Equal(BridgeErrorCodes.ValidationError, failure.Code);
            Assert.False(failure.Retryable);
        }
    }

    [Fact]
    public async Task CancelChatOnUnknownSessionIdIsANoOp()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var service = CreateService(
            options,
            novelService,
            settings,
            new BlockingChatCompletionClient(),
            new RecordingBridgeEventSink());

        // 已经结束的会话再点一次停止不应该报错，否则重试逻辑会陷入死循环。
        await service.CancelChatAsync("session_not_running", CancellationToken.None);
    }

    [Fact]
    public async Task ChatExecutesToolCallsThroughMafExecutorAndPersistsLegacyToolMetadata()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var tools = new RecordingChatToolExecutor();
        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_memory_1",
                            "search_story_memory",
                            """{"query":"旧城门暗号","top_k":1}"""))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "根据记忆继续。")]
            ],
            title: "暗号");
        var service = CreateService(options, novelService, settings, completion, events, tools);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "查一下旧城门暗号", "test", "model-a", ""),
            CancellationToken.None);

        Assert.Equal("根据记忆继续。", result.FinalText);
        Assert.Equal(2, completion.Requests.Count);
        var toolDefinition = Assert.Single(completion.Requests[0].Tools!);
        Assert.Equal("search_story_memory", toolDefinition.Name);
        Assert.Contains("语义检索", toolDefinition.Description, StringComparison.Ordinal);

        Assert.NotNull(tools.LastCall);
        Assert.Equal(novel.Id, tools.LastNovelId);
        Assert.Equal("call_memory_1", tools.LastCall.Id);
        Assert.Equal("search_story_memory", tools.LastCall.Name);

        var toolMessage = Assert.Single(completion.Requests[1].Messages, message => message.Role == "tool");
        Assert.Equal("call_memory_1", toolMessage.ToolCallId);
        using (var toolContent = JsonDocument.Parse(toolMessage.Content))
        {
            Assert.Equal(
                "林岚发现暗号",
                toolContent.RootElement.GetProperty("data").GetProperty("content").GetString());
        }

        var toolEvents = events.Events
            .Where(item => item.Name == "agent:1" &&
                item.Payload.GetProperty("type").GetInt32() == 3)
            .Select(item => item.Payload)
            .ToArray();
        Assert.Collection(
            toolEvents,
            selected =>
            {
                Assert.Equal("selected", selected.GetProperty("phase").GetString());
                Assert.Equal("search_story_memory", selected.GetProperty("tool_name").GetString());
            },
            executing =>
            {
                Assert.Equal("executing", executing.GetProperty("phase").GetString());
                Assert.Equal("旧城门暗号", executing.GetProperty("tool_args").GetProperty("query").GetString());
            },
            completed =>
            {
                Assert.Equal("completed", completed.GetProperty("phase").GetString());
                Assert.True(completed.GetProperty("success").GetBoolean());
                Assert.Equal("搜索故事记忆", completed.GetProperty("display_text").GetString());
            });

        var messages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        Assert.Collection(
            messages,
            user => Assert.Equal("user", user.Role),
            assistantToolCall =>
            {
                Assert.Equal("assistant", assistantToolCall.Role);
                using var metadata = JsonDocument.Parse(assistantToolCall.ExtraMetadata!);
                var call = metadata.RootElement.GetProperty("tool_calls")[0];
                Assert.Equal("call_memory_1", call.GetProperty("id").GetString());
                Assert.Equal("search_story_memory", call.GetProperty("function").GetProperty("name").GetString());
                Assert.Equal(
                    """{"query":"旧城门暗号","top_k":1}""",
                    call.GetProperty("function").GetProperty("arguments").GetString());
                var display = metadata.RootElement.GetProperty("tool_displays")[0];
                Assert.Equal("completed", display.GetProperty("phase").GetString());
                Assert.Equal("memory", display.GetProperty("activity_kind").GetString());
            },
            persistedTool =>
            {
                Assert.Equal("tool", persistedTool.Role);
                using var content = JsonDocument.Parse(persistedTool.Content);
                Assert.Equal("林岚发现暗号", content.RootElement.GetProperty("data").GetProperty("content").GetString());
                using var metadata = JsonDocument.Parse(persistedTool.ExtraMetadata!);
                Assert.Equal("call_memory_1", metadata.RootElement.GetProperty("tool_call_id").GetString());
                Assert.Equal("search_story_memory", metadata.RootElement.GetProperty("tool_name").GetString());
            },
            finalAssistant =>
            {
                Assert.Equal("assistant", finalAssistant.Role);
                Assert.Equal("根据记忆继续。", finalAssistant.Content);
            });
    }

    [Fact]
    public async Task ChatEditToolApprovedPersistsContentAndEmitsLegacyApprovalAndFileChangedEvents()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var approvals = new ToolApprovalCoordinator(events);
        var ragRefresh = new RecordingRagIndexRefreshNotifier();
        var content = new FileSystemChapterContentService(options, novelService, ragRefreshNotifier: ragRefresh);
        var chapter = await content.CreateChapterAsync(new CreateChapterPayload(novel.Id, "雾中来信"), CancellationToken.None);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "林岚记下旧暗号"),
            CancellationToken.None);
        ragRefresh.Notifications.Clear();

        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_edit_1",
                            "edit",
                            """
                            {"path":"chapters/001.md","change_type":"search_replace","search_text":"旧暗号","new_content":"新暗号","reason":"补强伏笔"}
                            """))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "已改好。")]
            ],
            title: "改暗号");
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals,
            events));
        var service = CreateService(options, novelService, settings, completion, events, tools, approvals);

        var chatTask = service.ChatAsync(
            new ChatInputPayload("", novel.Id, "把旧暗号改成新暗号", "test", "model-a", ""),
            CancellationToken.None).AsTask();

        var approvalEvent = await events.WaitForEventAsync(
            "agent:1",
            item => item.Payload.TryGetProperty("phase", out var phase) &&
                phase.GetString() == "awaiting_approval",
            TimeSpan.FromSeconds(3));
        Assert.Equal("edit", approvalEvent.Payload.GetProperty("tool_name").GetString());
        Assert.Equal("call_edit_1", approvalEvent.Payload.GetProperty("tool_id").GetString());
        Assert.Equal("file_edit", approvalEvent.Payload.GetProperty("activity_kind").GetString());
        var metadata = approvalEvent.Payload.GetProperty("metadata");
        Assert.Equal("file_edit", metadata.GetProperty("approval_type").GetString());
        var payload = metadata.GetProperty("payload");
        Assert.Equal("chapters/001.md", payload.GetProperty("path").GetString());
        Assert.Equal("search_replace", payload.GetProperty("change_type").GetString());
        Assert.Equal("补强伏笔", payload.GetProperty("reason").GetString());
        Assert.Equal("林岚记下旧暗号", payload.GetProperty("original").GetString());
        Assert.Equal("林岚记下新暗号", payload.GetProperty("modified").GetString());

        await approvals.CompleteAsync(
            new ToolApprovalDecisionPayload("call_edit_1", true, "可以"),
            CancellationToken.None);
        var result = await chatTask;

        Assert.Equal("已改好。", result.FinalText);
        Assert.Equal(
            "林岚记下新暗号",
            await content.GetContentAsync(novel.Id, "chapters/001.md", CancellationToken.None));
        Assert.Contains(events.Events, item =>
            item.Name == "file:changed" &&
            item.Payload.GetProperty("novel_id").GetInt64() == novel.Id &&
            item.Payload.GetProperty("path").GetString() == "chapters/001.md");
        var updatedChapter = Assert.Single(await content.GetChaptersAsync(novel.Id, CancellationToken.None));
        Assert.True(updatedChapter.WordCount > 0);
        var stale = Assert.Single(ragRefresh.Notifications);
        Assert.Equal(novel.Id, stale.NovelId);
        Assert.Contains("chapters/001.md", stale.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatEditToolRejectedReturnsFeedbackToModelWithoutWriting()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var approvals = new ToolApprovalCoordinator(events);
        var content = new FileSystemChapterContentService(options, novelService);
        var chapter = await content.CreateChapterAsync(new CreateChapterPayload(novel.Id, "雾中来信"), CancellationToken.None);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "林岚记下旧暗号"),
            CancellationToken.None);
        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_edit_reject",
                            "edit",
                            """
                            {"path":"chapters/001.md","change_type":"search_replace","search_text":"旧暗号","new_content":"新暗号","reason":"补强伏笔"}
                            """))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "我会按反馈重试。")]
            ],
            title: "拒绝修改");
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals,
            events));
        var service = CreateService(options, novelService, settings, completion, events, tools, approvals);

        var chatTask = service.ChatAsync(
            new ChatInputPayload("", novel.Id, "修改暗号", "test", "model-a", ""),
            CancellationToken.None).AsTask();
        await events.WaitForEventAsync(
            "agent:1",
            item => item.Payload.TryGetProperty("phase", out var phase) &&
                phase.GetString() == "awaiting_approval",
            TimeSpan.FromSeconds(3));

        await approvals.CompleteAsync(
            new ToolApprovalDecisionPayload("call_edit_reject", false, "不要改暗号"),
            CancellationToken.None);
        var result = await chatTask;

        Assert.Equal("我会按反馈重试。", result.FinalText);
        Assert.Equal(
            "林岚记下旧暗号",
            await content.GetContentAsync(novel.Id, "chapters/001.md", CancellationToken.None));
        Assert.DoesNotContain(events.Events, item => item.Name == "file:changed");
        var toolMessage = Assert.Single(completion.Requests[1].Messages, message => message.Role == "tool");
        using var toolContent = JsonDocument.Parse(toolMessage.Content);
        Assert.False(toolContent.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("审批未通过", toolContent.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Contains("不要改暗号", toolContent.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelChatClearsPendingFileEditApproval()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var approvals = new ToolApprovalCoordinator(events);
        var content = new FileSystemChapterContentService(options, novelService);
        var chapter = await content.CreateChapterAsync(new CreateChapterPayload(novel.Id, "雾中来信"), CancellationToken.None);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "林岚记下旧暗号"),
            CancellationToken.None);
        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_edit_cancel",
                            "edit",
                            """
                            {"path":"chapters/001.md","change_type":"search_replace","search_text":"旧暗号","new_content":"新暗号","reason":"补强伏笔"}
                            """))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "不应执行")]
            ],
            title: "取消修改");
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals,
            events));
        var service = CreateService(options, novelService, settings, completion, events, tools, approvals);

        var chatTask = service.ChatAsync(
            new ChatInputPayload("", novel.Id, "修改暗号", "test", "model-a", ""),
            CancellationToken.None).AsTask();
        var started = await events.WaitForEventAsync("chat:started", TimeSpan.FromSeconds(3));
        var sessionId = started.Payload.GetProperty("session_id").GetString()!;
        await events.WaitForEventAsync(
            "agent:1",
            item => item.Payload.TryGetProperty("phase", out var phase) &&
                phase.GetString() == "awaiting_approval",
            TimeSpan.FromSeconds(3));

        await service.CancelChatAsync(sessionId, CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await chatTask);
        Assert.Equal(0, approvals.PendingCount);
        Assert.Equal(
            "林岚记下旧暗号",
            await content.GetContentAsync(novel.Id, "chapters/001.md", CancellationToken.None));
    }

    [Fact]
    public async Task ChatRunSubagentStreamsNestedEventsPersistsMessagesAndReturnsReportToParentModel()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "旧城疑案", "悬疑"), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var content = new FileSystemChapterContentService(options, novelService);
        var chapter = await content.CreateChapterAsync(new CreateChapterPayload(novel.Id, "雾中来信"), CancellationToken.None);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "林岚在旧城门听见暗号。"),
            CancellationToken.None);
        await content.SaveContentAsync(
            new SaveContentPayload(novel.Id, "novelist.md", "## 当前进展\n林岚正在调查旧城门。"),
            CancellationToken.None);

        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_sub_1",
                            "run_subagent",
                            """{"agent_type":"review","instruction":"审读第 1 章并指出风险"}"""))
                ],
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_read_sub_1",
                            "read",
                            """{"path":"chapters/001.md","include_lines":false}"""))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "审稿报告：暗号动机需要补强。")],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "已根据审稿报告整理。")]
            ],
            title: "审稿");
        var subagents = new DeferredSubagentRunner();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals: null,
            events,
            subagents));
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            events,
            tools,
            approvals: null,
            chapterContent: content);
        subagents.SetTarget(service);

        var result = await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "请启动审稿子 Agent", "test", "model-a", ""),
            CancellationToken.None);

        Assert.Equal("已根据审稿报告整理。", result.FinalText);
        var seq = events.Events.Where(e => e.Name == "agent:1").Select(e => e.Payload.GetProperty("seq").GetInt32()).ToArray();
        Assert.Equal(Enumerable.Range(1, seq.Length), seq);
        Assert.Contains(events.Events, e => e.Name == "agent:1" &&
            e.Payload.GetProperty("type").GetInt32() == 1 && e.Payload.GetProperty("sub_task_id").GetString() == "call_sub_1");
        Assert.Equal(4, completion.Requests.Count);
        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "run_subagent");
        Assert.DoesNotContain(completion.Requests[1].Tools!, tool => tool.Name == "run_subagent");
        Assert.DoesNotContain(completion.Requests[1].Tools!, tool => tool.Name == "edit");
        Assert.Contains(completion.Requests[1].Tools!, tool => tool.Name == "read");
        Assert.Contains(completion.Requests[1].Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("审稿 Agent", StringComparison.Ordinal));
        Assert.Contains(completion.Requests[1].Messages, message =>
            message.Role == "system" &&
            message.Content.Contains("林岚正在调查旧城门", StringComparison.Ordinal));
        Assert.Contains(completion.Requests[1].Messages, message =>
            message.Role == "user" &&
            message.Content == "审读第 1 章并指出风险");

        var subagentToolMessage = Assert.Single(completion.Requests[2].Messages, message => message.Role == "tool");
        Assert.Equal("call_read_sub_1", subagentToolMessage.ToolCallId);
        using (var readResult = JsonDocument.Parse(subagentToolMessage.Content))
        {
            Assert.Equal(
                "林岚在旧城门听见暗号。",
                readResult.RootElement.GetProperty("data").GetProperty("content").GetString());
        }

        var parentToolMessage = Assert.Single(completion.Requests[3].Messages, message => message.Role == "tool");
        Assert.Equal("call_sub_1", parentToolMessage.ToolCallId);
        using (var subagentResult = JsonDocument.Parse(parentToolMessage.Content))
        {
            Assert.True(subagentResult.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(
                "review",
                subagentResult.RootElement.GetProperty("data").GetProperty("agent_type").GetString());
            Assert.Equal(
                "审稿报告：暗号动机需要补强。",
                subagentResult.RootElement.GetProperty("data").GetProperty("report").GetString());
        }

        var runSubagentExecuting = events.Events.Single(item =>
            item.Name == "agent:1" &&
            item.Payload.TryGetProperty("tool_name", out var toolName) &&
            toolName.GetString() == "run_subagent" &&
            item.Payload.GetProperty("phase").GetString() == "executing");
        Assert.Equal(
            "review",
            runSubagentExecuting.Payload.GetProperty("metadata").GetProperty("agent_type").GetString());

        Assert.Contains(events.Events, item =>
            item.Name == "agent:1" &&
            item.Payload.TryGetProperty("sub_task_id", out var subTaskId) &&
            subTaskId.GetString() == "call_sub_1" &&
            item.Payload.GetProperty("type").GetInt32() == 3 &&
            item.Payload.GetProperty("tool_name").GetString() == "read");
        Assert.Contains(events.Events, item =>
            item.Name == "agent:1" &&
            item.Payload.TryGetProperty("sub_task_id", out var subTaskId) &&
            subTaskId.GetString() == "call_sub_1" &&
            item.Payload.GetProperty("type").GetInt32() == 2 &&
            item.Payload.GetProperty("data").GetString() == "审稿报告：暗号动机需要补强。");

        var messages = await service.GetSessionMessagesAsync(result.SessionId, CancellationToken.None);
        Assert.Contains(messages, message =>
            message.Role == "assistant" &&
            message.AgentType == "review" &&
            message.SubTaskId == "call_sub_1" &&
            message.Content == "审稿报告：暗号动机需要补强。");
        Assert.Contains(messages, message =>
            message.Role == "assistant" &&
            message.AgentType == "review" &&
            message.SubTaskId == "call_sub_1" &&
            message.ExtraMetadata?.Contains("call_read_sub_1", StringComparison.Ordinal) == true);
        Assert.Contains(messages, message =>
            message.Role == "assistant" &&
            message.AgentType == "main" &&
            message.ExtraMetadata?.Contains("run_subagent", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task WorkflowHandsEvidenceToReadOnlyReviewerAndReturnsOnlyFinalReport()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("记忆审稿", "", ""), default);
        var events = new RecordingBridgeEventSink();
        var subagents = new DeferredSubagentRunner();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(), null, null, events, subagents));
        var client = new ToolLoopChatCompletionClient(
        [
            [new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("task-73", "run_subagent",
                """{"agent_type":"memory_review","instruction":"先检索再审阅渡口章节"}"""))],
            [new(ChatCompletionStreamEventKind.Content, "第五章，船票已遗失。")],
            [new(ChatCompletionStreamEventKind.Content, "补充购票过程。")],
            [new(ChatCompletionStreamEventKind.Content, "已核对渡口伏笔。")]
        ], "审稿");
        var service = CreateService(options, novels, settings, client, events, tools);
        subagents.SetTarget(service);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await service.ChatAsync(new("", novel.Id, "先查跨章记忆再审稿", "test", "model-a", ""), timeout.Token);
        Assert.Equal("已核对渡口伏笔。", result.FinalText);
        Assert.Equal(4, client.Requests.Count);
        Assert.Contains(client.Requests[1].Messages, m => m.Content.Contains("审阅渡口章节"));
        Assert.Contains(client.Requests[2].Messages, m => m.Content.Contains("船票已遗失"));
        foreach (var child in client.Requests.Skip(1).Take(2))
            Assert.Equal(["search_story_memory"], child.Tools!.Select(t => t.Name));
        var report = Assert.Single(client.Requests[3].Messages, m => m.Role == "tool");
        Assert.DoesNotContain("船票已遗失", report.Content);
        Assert.Equal("补充购票过程。", JsonElement.Parse(report.Content).GetProperty("data").GetProperty("report").GetString());
        var stream = events.Events.Where(e => e.Name == "agent:1").Select(e => e.Payload).ToArray();
        Assert.Equal(Enumerable.Range(1, stream.Length), stream.Select(e => e.GetProperty("seq").GetInt32()));
        Assert.Equal(["memory", "review"], stream.Where(e => e.GetProperty("type").GetInt32() == 1)
            .Select(e => e.GetProperty("agent_type").GetString()));
        var replay = ChatHistoryReplayer.Replay(await service.GetSessionMessagesAsync(result.SessionId, default));
        var assistant = Assert.Single(replay, item => item.Role == "assistant");
        Assert.Equal(["task-73/memory", "task-73/review"], assistant.Subagents.Select(s => s.SubTaskId));
        Assert.Equal(["记忆检索员", "章节审稿人"], assistant.Subagents.Select(s => s.DisplayTitle));
        Assert.Equal(result.FinalText, assistant.Content);
    }

    [Theory]
    [InlineData("review", "child")]
    [InlineData("memory_review", "child/memory")]
    public async Task RejectedSubagentWriteEndsOnlyThatTaskAndReturnsFailureToParent(string role, string taskId)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("只读子代理", "", ""), default);
        var content = new FileSystemChapterContentService(options, novels);
        var chapter = await content.CreateChapterAsync(new(novel.Id, "序章"), default);
        var baseline = await content.GetContentAsync(novel.Id, chapter.FilePath, default);
        var events = new RecordingBridgeEventSink();
        var approvals = new ToolApprovalCoordinator(events);
        var subagents = new DeferredSubagentRunner();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(), content, approvals, events, subagents));
        var client = new ToolLoopChatCompletionClient(
        [
            [new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("child", "run_subagent",
                $$"""{"agent_type":"{{role}}","instruction":"只审阅"}"""))],
            [new(ChatCompletionStreamEventKind.Content, "检查正文"),
             new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("no-write", "edit",
                """{"path":"chapters/001.md","change_type":"full_replace","new_content":"不应写入"}"""))],
            [new(ChatCompletionStreamEventKind.Content, "子任务未获写入权限")]
        ], "审阅");
        var service = CreateService(options, novels, settings, client, events, tools, approvals, content);
        subagents.SetTarget(service);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await service.ChatAsync(new("", novel.Id, "审阅", "test", "model-a", ""), timeout.Token);
        Assert.Equal("子任务未获写入权限", result.FinalText);
        Assert.Equal(baseline, await content.GetContentAsync(novel.Id, chapter.FilePath, default));
        Assert.Equal(0, approvals.PendingCount);
        var response = client.Requests[2].Messages.Single(m => m.ToolCallId == "child");
        Assert.False(JsonElement.Parse(response.Content).GetProperty("success").GetBoolean());
        var updates = events.Events.Where(e => e.Name == "agent:1").Select(e => e.Payload).ToList();
        Assert.Equal(Enumerable.Range(1, updates.Count), updates.Select(e => e.GetProperty("seq").GetInt32()));
        Assert.Single(updates, e => e.GetProperty("type").GetInt32() == 5 && e.GetProperty("sub_task_id").GetString() == taskId);
        Assert.DoesNotContain(updates, e => e.TryGetProperty("tool_id", out var id) && id.GetString() == "no-write");
        var replay = ChatHistoryReplayer.Replay(await service.GetSessionMessagesAsync(result.SessionId, default));
        var assistant = Assert.Single(replay, m => m.Role == "assistant");
        Assert.NotNull(Assert.Single(assistant.Subagents).Error);
        Assert.False(Assert.Single(assistant.ToolCalls).Success);
    }

    [Fact]
    public async Task HarnessPreservesMultiToolOrderAndHistoryOverCompressionAndNextTurn()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("多轮调用", "", ""), default);
        var events = new RecordingBridgeEventSink();
        var tools = new RecordingChatToolExecutor();
        var client = new ToolLoopChatCompletionClient(
        [
            [
                new(ChatCompletionStreamEventKind.Thinking, "先查两次"),
                new(ChatCompletionStreamEventKind.Content, "检索中"),
                Search("first"), Search("second"),
                new(ChatCompletionStreamEventKind.Usage, Usage: JsonElement.Parse("""{"total_tokens":30000}"""))
            ],
            [new(ChatCompletionStreamEventKind.Thinking, "再查一次"), Search("third")],
            [new(ChatCompletionStreamEventKind.Content, "最终回复")],
            [new(ChatCompletionStreamEventKind.Content, "续写")]
        ], "压缩后摘要");
        var service = CreateService(options, novels, settings, client, events, tools);
        var result = await service.ChatAsync(new("", novel.Id, "检查旧城伏笔", "test", "model-a", "high"), default);
        Assert.Equal("最终回复", result.FinalText);
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal(["first", "second", "third"], tools.Invocations);
        foreach (var next in client.Requests.Skip(1))
        {
            Assert.Single(next.Messages, m => m.Content.Contains("压缩后摘要"));
            Assert.Equal(2, next.Messages.Count(m => m.Role == "tool" && m.ToolCallId is "first" or "second"));
            Assert.Equal("先查两次", next.Messages.Single(m => m.Content == "检索中").ThinkingContent);
        }
        Assert.Equal("再查一次", client.Requests[2].Messages.Single(m => m.ToolCalls?.First().Id == "third").ThinkingContent);
        Assert.Single(events.Events, e => e.Name == "agent:1" && e.Payload.TryGetProperty("compression_phase", out var phase)
            && phase.GetString() == "done");
        await service.ChatAsync(new(result.SessionId, novel.Id, "续写", "test", "model-a", ""), default);
        Assert.Equal(["first", "second", "third"], client.Requests[^1].Messages.Where(m => m.Role == "tool").Select(m => m.ToolCallId));
        Assert.Equal(3, tools.Invocations.Count);
    }

    [Fact]
    public async Task HarnessStopsAfterEightToolRoundsAndPersistsLastResult()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("次数上限", "", ""), default);
        var events = new RecordingBridgeEventSink();
        var tools = new RecordingChatToolExecutor();
        var client = new ToolLoopChatCompletionClient(
            Enumerable.Range(1, 9).Select(i => new[] { Search($"call-{i}") }).ToArray(), "标题");
        var service = CreateService(options, novels, settings, client, events, tools);
        var error = await Assert.ThrowsAsync<BridgeRequestException>(() =>
            service.ChatAsync(new("", novel.Id, "查找", "test", "model-a", ""), default).AsTask());
        Assert.Contains("轮次过多", error.Message);
        Assert.Equal(8, client.Requests.Count);
        Assert.Equal(8, tools.Invocations.Count);
        var session = (await settings.GetSettingsAsync(default)).LastSessionId;
        var messages = await service.GetSessionMessagesAsync(session!, default);
        Assert.Equal(8, messages.Count(m => m.Role == "tool"));
        Assert.Contains("call-8", messages.Last(m => m.Role == "tool").ExtraMetadata);
    }

    [Theory]
    [InlineData("first", "search_story_memory", "{}")]
    [InlineData("second", "web_search", "{}")]
    [InlineData("second", "search_story_memory", "[]")]
    [InlineData("second", "search_story_memory", "{\"query\":1,\"query\":2}")]
    public async Task HarnessRefusesInvalidBatchBeforeExecutingAnyTool(string id, string name, string json)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("工具授权", "", ""), default);
        var events = new RecordingBridgeEventSink();
        var tools = new RecordingChatToolExecutor();
        var client = new ToolLoopChatCompletionClient(
            [[Search("first"), new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new(id, name, json))]], "标题");
        var service = CreateService(options, novels, settings, client, events, tools);
        await Assert.ThrowsAsync<BridgeRequestException>(() =>
            service.ChatAsync(new("", novel.Id, "查找", "test", "model-a", ""), default).AsTask());
        Assert.Empty(tools.Invocations);
        Assert.Single(client.Requests);
        Assert.Single(events.Events, e => e.Name == "agent:1" && e.Payload.GetProperty("type").GetInt32() == 5);
    }

    private static ChatCompletionStreamEvent Search(string id) =>
        new(ChatCompletionStreamEventKind.ToolCall,
            ToolCall: new ChatToolCall(id, "search_story_memory", """{"query":"旧城"}"""));

    [Theory]
    [InlineData("memory", false)]
    [InlineData("review", true)]
    public async Task SubagentToolDefinitionsAllowReadOnlyStructuredToolsOnly(string agentType, bool canStudyReference)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "旧城疑案", "悬疑"), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var content = new FileSystemChapterContentService(options, novelService);
        var preferences = new FileSystemPreferenceService(options, novelService);
        var world = new FileSystemWorldEntityService(options, novelService);
        var planning = new FileSystemPlanningService(options, novelService);
        var completion = new ToolLoopChatCompletionClient(
            [
                [
                    new ChatCompletionStreamEvent(
                        ChatCompletionStreamEventKind.ToolCall,
                        ToolCall: new ChatToolCall(
                            "call_memory_1",
                            "run_subagent",
                            $$"""{"agent_type":"{{agentType}}","instruction":"整理人物和地点"}"""))
                ],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "记忆报告")],
                [new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "完成")]
            ],
            title: "子任务");
        var subagents = new DeferredSubagentRunner();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals: null,
            events,
            subagents,
            preferences,
            world,
            planning,
            webFetch: new StaticWebFetchService(),
            webSearch: new StaticWebSearchService(),
            referenceAnchors: new SqliteReferenceAnchorService(options, novelService),
            storyProfiles: new SqliteReferenceMaterializationService(options)));
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            events,
            tools,
            approvals: null,
            chapterContent: content);
        subagents.SetTarget(service);

        await service.ChatAsync(
            new ChatInputPayload("", novel.Id, "启动记忆子任务", "test", "model-a", ""),
            CancellationToken.None);

        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "create_character");
        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "delete_record");
        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "web_fetch");
        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "web_search");

        var subagentTools = completion.Requests[1].Tools!.Select(tool => tool.Name).ToArray();
        Assert.Contains(completion.Requests[0].Tools!, tool => tool.Name == "get_reference_story_profile");
        Assert.Equal(canStudyReference, subagentTools.Contains("get_reference_story_profile"));
        Assert.DoesNotContain("get_reference_material_detail", subagentTools);
        Assert.Contains("get_chapter_list", subagentTools);
        Assert.Contains("get_preferences", subagentTools);
        Assert.Contains("get_characters", subagentTools);
        Assert.Contains("get_locations", subagentTools);
        Assert.Contains("get_timeline", subagentTools);
        Assert.Contains("get_story_arcs", subagentTools);
        Assert.Contains("get_reader_perspective", subagentTools);
        Assert.DoesNotContain("edit", subagentTools);
        Assert.DoesNotContain("web_fetch", subagentTools);
        Assert.DoesNotContain("web_search", subagentTools);
        Assert.DoesNotContain("run_subagent", subagentTools);
        Assert.DoesNotContain("create_character", subagentTools);
        Assert.DoesNotContain("update_character", subagentTools);
        Assert.DoesNotContain("create_timeline_entry", subagentTools);
        Assert.DoesNotContain("delete_record", subagentTools);
    }

    [Theory]
    [InlineData("memory", "call_sub_blocking")]
    [InlineData("memory_review", "call_sub_blocking/memory")]
    public async Task CancelChatStopsActiveSubagentRunAndPersistsUserStoppedMarker(string role, string childId)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("长夜档案", "", ""), CancellationToken.None);
        var events = new RecordingBridgeEventSink();
        var content = new FileSystemChapterContentService(options, novelService);
        var subagents = new DeferredSubagentRunner();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new EmptyStoryMemorySearchService(),
            content,
            approvals: null,
            events,
            subagents));
        var completion = new SubagentBlockingChatCompletionClient(role);
        var service = CreateService(
            options,
            novelService,
            settings,
            completion,
            events,
            tools,
            approvals: null,
            chapterContent: content);
        subagents.SetTarget(service);

        var chatTask = service.ChatAsync(
            new ChatInputPayload("", novel.Id, "启动长任务子 Agent", "test", "model-a", ""),
            CancellationToken.None).AsTask();
        var started = await events.WaitForEventAsync("chat:started", TimeSpan.FromSeconds(3));
        var sessionId = started.Payload.GetProperty("session_id").GetString()!;
        await events.WaitForEventAsync(
            "agent:1",
            item => item.Payload.TryGetProperty("sub_task_id", out var subTaskId) &&
                subTaskId.GetString() == childId &&
                item.Payload.GetProperty("type").GetInt32() == 2,
            TimeSpan.FromSeconds(3));

        await service.CancelChatAsync(sessionId, CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chatTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, completion.Requests.Count);
        var messages = await service.GetSessionMessagesAsync(sessionId, CancellationToken.None);
        var stopped = Assert.Single(ChatHistoryReplayer.Replay(messages).SelectMany(message => message.Subagents));
        Assert.Equal(childId, stopped.SubTaskId);
        Assert.Equal("已停止", stopped.Status);
        Assert.Contains(messages, message =>
            message.Role == "system" &&
            message.EventType == "user_stopped" &&
            message.ToFrontend);
    }

    [Fact]
    public async Task BridgeChatHandlersDispatchRepresentativeMethodsAndValidationErrors()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novelService = new FileSystemNovelService(options, settings);
        var novel = await novelService.CreateNovelAsync(new CreateNovelPayload("桥接测试", "", ""), CancellationToken.None);
        var service = CreateService(
            options,
            novelService,
            settings,
            new ScriptedChatCompletionClient([new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "桥接成功")], "桥接"),
            new RecordingBridgeEventSink());
        var dispatcher = new BridgeDispatcher()
            .RegisterCompatibilityAppMethodHandlers()
            .RegisterChatSessionHandlers(service);

        using var chat = ParseOutbound(await dispatcher.DispatchAsync($$"""
            {
              "kind": "request",
              "id": "req_chat",
              "method": "Chat",
              "payload": {
                "args": [
                  {
                    "session_id": "",
                    "novel_id": {{novel.Id}},
                    "message": "测试",
                    "provider_name": "test",
                    "model_id": "model-a",
                    "reasoning_effort": ""
                  }
                ]
              }
            }
            """));
        Assert.True(chat.RootElement.GetProperty("ok").GetBoolean());
        var sessionId = chat.RootElement.GetProperty("result").GetProperty("session_id").GetString();

        using var messages = ParseOutbound(await dispatcher.DispatchAsync($$"""
            {
              "kind": "request",
              "id": "req_messages",
              "method": "GetSessionMessages",
              "payload": { "args": ["{{sessionId}}"] }
            }
            """));
        Assert.Equal(2, messages.RootElement.GetProperty("result").GetArrayLength());

        using var invalid = ParseOutbound(await dispatcher.DispatchAsync($$"""
            {
              "kind": "request",
              "id": "req_invalid_chat",
              "method": "Chat",
              "payload": {
                "args": [
                  {
                    "session_id": "",
                    "novel_id": {{novel.Id}},
                    "message": "",
                    "provider_name": "test",
                    "model_id": "model-a",
                    "reasoning_effort": ""
                  }
                ]
              }
            }
            """));
        Assert.False(invalid.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(
            BridgeErrorCodes.ValidationError,
            invalid.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task StandardChatCompletionClientPostsOpenAICompatibleStreamAndParsesSse()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var llm = new FileSystemLlmConfigurationService(options);
        await llm.SaveConfigAsync(
            new LlmConfigViewPayload([
                new ProviderViewPayload(
                    "custom",
                    "Custom",
                    "https://api.example.com/v1",
                    "chat",
                    "https://api.example.com/v1/chat/completions",
                    "sk-secret",
                    "",
                    "",
                    0.4,
                    "custom",
                    [],
                    [new ModelInfoPayload("model-a", "Model A", 32_000, 2_048, true, ["high"], false)])
            ]),
            CancellationToken.None);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"choices":[{"delta":{"reasoning_content":"想"}}]}
                data: {"choices":[{"delta":{"content":"你"}}]}
                data: {"usage":{"total_tokens":3},"choices":[]}
                data: [DONE]

                """,
                Encoding.UTF8,
                "text/event-stream")
        });
        var client = new StandardChatCompletionClient(llm, new HttpClient(handler));

        var events = new List<ChatCompletionStreamEvent>();
        await foreach (var item in client.StreamChatAsync(
            new ChatCompletionRequest(
                "custom",
                "model-a",
                "high",
                [new ChatCompletionMessage("user", "hi")]),
            CancellationToken.None))
        {
            events.Add(item);
        }

        Assert.Collection(
            events,
            thinking =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.Thinking, thinking.Kind);
                Assert.Equal("想", thinking.Data);
            },
            content =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.Content, content.Kind);
                Assert.Equal("你", content.Data);
            },
            usage =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.Usage, usage.Kind);
                Assert.Equal(3, usage.Usage!.Value.GetProperty("total_tokens").GetInt32());
            });

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-secret", request.Headers.Authorization?.ToString());
        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(body.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("model-a", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("hi", body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("high", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task StandardChatCompletionClientPostsResponsesStreamAndParsesEvents()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var llm = new FileSystemLlmConfigurationService(options);
        await llm.SaveConfigAsync(
            new LlmConfigViewPayload([
                new ProviderViewPayload(
                    "custom",
                    "Custom",
                    "https://api.example.com/v1",
                    "responses",
                    "https://api.example.com/v1/responses",
                    "sk-secret",
                    "",
                    "",
                    0.4,
                    "custom",
                    [],
                    [new ModelInfoPayload("model-a", "Model A", 32_000, 2_048, false, [], false)])
            ]),
            CancellationToken.None);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"type":"response.output_text.delta","delta":"你"}
                data: {"type":"response.output_item.done","item":{"type":"function_call","call_id":"call_lookup","name":"lookup","arguments":"{\"q\":\"x\"}"}}
                data: {"type":"response.completed","response":{"usage":{"total_tokens":5}}}
                data: [DONE]

                """,
                Encoding.UTF8,
                "text/event-stream")
        });
        var client = new StandardChatCompletionClient(llm, new HttpClient(handler));

        var events = new List<ChatCompletionStreamEvent>();
        await foreach (var item in client.StreamChatAsync(
            new ChatCompletionRequest(
                "custom",
                "model-a",
                "",
                [new ChatCompletionMessage("user", "hi")],
                [
                    new ChatToolDefinition(
                        "lookup",
                        "Lookup",
                        JsonSerializer.SerializeToElement(new { type = "object" }))
                ]),
            CancellationToken.None))
        {
            events.Add(item);
        }

        Assert.Collection(
            events,
            content =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.Content, content.Kind);
                Assert.Equal("你", content.Data);
            },
            tool =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.ToolCall, tool.Kind);
                Assert.Equal("call_lookup", tool.ToolCall!.Id);
                Assert.Equal("lookup", tool.ToolCall.Name);
                Assert.Equal("""{"q":"x"}""", tool.ToolCall.ArgumentsJson);
            },
            usage =>
            {
                Assert.Equal(ChatCompletionStreamEventKind.Usage, usage.Kind);
                Assert.Equal(5, usage.Usage!.Value.GetProperty("total_tokens").GetInt32());
            });

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/v1/responses", request.RequestUri!.ToString());

        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("model-a", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("hi", body.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
        Assert.Equal("function", body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.False(body.RootElement.TryGetProperty("messages", out _));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private FileSystemChatSessionService CreateService(
        AppInitializationOptions options,
        INovelService novelService,
        IAppSettingsService settings,
        IChatCompletionClient completion,
        IBridgeEventSink events,
        IChatToolExecutor? tools = null,
        IApprovalCoordinator? approvals = null,
        IChapterContentService? chapterContent = null,
        IVersionControlService? versionControl = null,
        IReferenceAnchorService? referenceAnchors = null,
        IPlanningService? planning = null)
    {
        return new FileSystemChatSessionService(
            options,
            novelService,
            settings,
            new StaticLlmConfigurationService(),
            completion,
            new MafChatAgentRunner(),
            events,
            approvals,
            tools,
            chapterContent,
            versionControl,
            referenceAnchors: referenceAnchors,
            planning: planning);
    }

    private AppInitializationOptions CreateOptions()
    {
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data")
        };
    }

    private static async ValueTask InitializeAsync(AppInitializationOptions options)
    {
        var initialization = new FileSystemAppInitializationService(options);
        await initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
    }

    private static JsonDocument ParseOutbound(BridgeDispatchResult result)
    {
        Assert.Null(result.CancelRequestId);
        Assert.False(string.IsNullOrWhiteSpace(result.OutboundJson));
        return JsonDocument.Parse(result.OutboundJson);
    }

    private sealed record RecordedBridgeEvent(string Name, JsonElement Payload);

    private sealed class RecordingBridgeEventSink : IBridgeEventSink
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, List<TaskCompletionSource<RecordedBridgeEvent>>> _waiters = new(StringComparer.Ordinal);

        public List<RecordedBridgeEvent> Events { get; } = [];

        public ValueTask EmitAsync(string name, object? payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var element = JsonSerializer.SerializeToElement(payload ?? new { }, BridgeJson.SerializerOptions);
            var recorded = new RecordedBridgeEvent(name, element);
            List<TaskCompletionSource<RecordedBridgeEvent>>? waiters = null;
            lock (_sync)
            {
                Events.Add(recorded);
                if (_waiters.Remove(name, out var pending))
                {
                    waiters = pending;
                }
            }

            if (waiters is not null)
            {
                foreach (var waiter in waiters)
                {
                    waiter.TrySetResult(recorded);
                }
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask<RecordedBridgeEvent> WaitForEventAsync(string name, TimeSpan timeout)
        {
            Task<RecordedBridgeEvent> task;
            lock (_sync)
            {
                var existing = Events.FirstOrDefault(item => item.Name == name);
                if (existing is not null)
                {
                    return existing;
                }

                var source = new TaskCompletionSource<RecordedBridgeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_waiters.TryGetValue(name, out var waiters))
                {
                    waiters = [];
                    _waiters[name] = waiters;
                }

                waiters.Add(source);
                task = source.Task;
            }

            return await WaitAsync(task, timeout);
        }

        public async ValueTask<RecordedBridgeEvent> WaitForEventAsync(
            string name,
            Func<RecordedBridgeEvent, bool> predicate,
            TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                lock (_sync)
                {
                    var existing = Events.FirstOrDefault(item => item.Name == name && predicate(item));
                    if (existing is not null)
                    {
                        return existing;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }

            throw new TimeoutException("Timed out waiting for matching bridge event.");
        }

        private static async ValueTask<RecordedBridgeEvent> WaitAsync(Task<RecordedBridgeEvent> task, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            var completed = await Task.WhenAny(task, Task.Delay(Timeout.InfiniteTimeSpan, cts.Token));
            if (completed != task)
            {
                throw new TimeoutException("Timed out waiting for bridge event.");
            }

            return await task;
        }
    }

    private sealed class StaticLlmConfigurationService : ILlmConfigurationService
    {
        public ValueTask<LlmConfigViewPayload> GetConfigAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new LlmConfigViewPayload([]));
        }

        public ValueTask SaveConfigAsync(LlmConfigViewPayload input, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AvailableModelPayload>> GetModelsAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<AvailableModelPayload>>([
                new AvailableModelPayload("test/model-a", "Test", "Model A", 32_000, 2_048, true, ["high"], false)
            ]);
        }

        public ValueTask<IReadOnlyList<ModelInfoPayload>> DiscoverModelsAsync(
            string chatUrl,
            string apiKey,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<ModelInfoPayload>>([]);
        }

        public ValueTask TestConnectionAsync(TestConnectionPayload input, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedChatCompletionClient : IChatCompletionClient
    {
        private readonly IReadOnlyList<ChatCompletionStreamEvent> _events;
        private readonly string _title;

        public ScriptedChatCompletionClient(IReadOnlyList<ChatCompletionStreamEvent> events, string title)
        {
            _events = events;
            _title = title;
        }

        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            foreach (var item in _events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return item;
            }
        }

        public ValueTask<string> GenerateTextAsync(
            ChatCompletionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_title);
        }
    }

    private sealed class WorkspaceMutatingCompletionClient : IChatCompletionClient
    {
        private readonly string _path;
        private readonly string _content;

        public WorkspaceMutatingCompletionClient(string path, string content)
        {
            _path = path;
            _content = content;
        }

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(_path, _content, cancellationToken);
            yield return new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "完成");
        }

        public ValueTask<string> GenerateTextAsync(
            ChatCompletionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult("版本提交");
        }
    }

    private sealed class BlockingChatCompletionClient : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "开始");
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public ValueTask<string> GenerateTextAsync(
            ChatCompletionRequest request,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult("不会执行");
        }
    }

    private sealed class ToolLoopChatCompletionClient : IChatCompletionClient
    {
        private readonly Queue<IReadOnlyList<ChatCompletionStreamEvent>> _turns;
        private readonly string _title;

        public ToolLoopChatCompletionClient(
            IEnumerable<IReadOnlyList<ChatCompletionStreamEvent>> turns,
            string title)
        {
            _turns = new Queue<IReadOnlyList<ChatCompletionStreamEvent>>(turns);
            _title = title;
        }

        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var events = _turns.Dequeue();
            foreach (var item in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return item;
            }
        }

        public ValueTask<string> GenerateTextAsync(
            ChatCompletionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_title);
        }
    }

    private sealed class SubagentBlockingChatCompletionClient(string role) : IChatCompletionClient
    {
        private int _streamCount;

        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var count = Interlocked.Increment(ref _streamCount);
            if (count == 1)
            {
                yield return new ChatCompletionStreamEvent(
                    ChatCompletionStreamEventKind.ToolCall,
                    ToolCall: new ChatToolCall(
                        "call_sub_blocking",
                        "run_subagent",
                        $$"""{"agent_type":"{{role}}","instruction":"持续检索"}"""));
                yield break;
            }

            yield return new ChatCompletionStreamEvent(ChatCompletionStreamEventKind.Content, "开始检索");
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public ValueTask<string> GenerateTextAsync(
            ChatCompletionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult("不会执行");
        }
    }

    private sealed class RecordingChatToolExecutor : IChatToolExecutor
    {
        public Action? AfterCall { get; init; }
        public List<string> Invocations { get; } = [];
        public long LastNovelId { get; private set; }

        public ChatToolCall? LastCall { get; private set; }

        public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(long novelId)
        {
            return
            [
                new ChatToolDefinition(
                    "search_story_memory",
                    "语义检索小说记忆",
                    JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string" }
                        },
                        required = new[] { "query" }
                    }))
            ];
        }

        public ValueTask<ChatToolExecutionResult> ExecuteAsync(
            ChatToolExecutionContext context,
            ChatToolCall call,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastNovelId = context.NovelId;
            Invocations.Add(call.Id);
            LastCall = call;
            AfterCall?.Invoke();
            var data = JsonSerializer.SerializeToElement(new
            {
                query = "旧城门暗号",
                total = 1,
                content = "林岚发现暗号"
            });
            return ValueTask.FromResult(ChatToolExecutionResult.Succeeded(data));
        }
    }

    private sealed class StaticWebFetchService : IWebFetchService
    {
        public ValueTask<WebFetchResultPayload> FetchAsync(string url, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new WebFetchResultPayload(url, "网页", "正文"));
        }
    }

    private sealed class StaticWebSearchService : IWebSearchService
    {
        public ValueTask<WebSearchResultPayload> SearchAsync(string prompt, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new WebSearchResultPayload([prompt], "摘要", []));
        }
    }

    private sealed class EmptyStoryMemorySearchService : IStoryMemorySearchService
    {
        public ValueTask<SearchStoryMemoryResultPayload> SearchAsync(
            SearchStoryMemoryPayload input,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new SearchStoryMemoryResultPayload(
                input.Query,
                Total: 0,
                Message: "未找到相关记忆",
                MaxRelevance: "0.00",
                Content: string.Empty,
                Results: []));
        }
    }

    private sealed class DeferredSubagentRunner : ISubagentRunner
    {
        private ISubagentRunner? _target;

        public void SetTarget(ISubagentRunner target)
        {
            _target = target;
        }

        public ValueTask<SubagentRunResult> RunAsync(
            SubagentRunRequest request,
            CancellationToken cancellationToken)
        {
            var target = _target ?? throw new InvalidOperationException("Subagent runner is not configured.");
            return target.RunAsync(request, cancellationToken);
        }
    }

    private sealed class RecordingRagIndexRefreshNotifier : IRagIndexRefreshNotifier
    {
        public List<StaleNotification> Notifications { get; } = [];

        public ValueTask MarkNovelIndexStaleAsync(
            long novelId,
            string reason,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Notifications.Add(new StaleNotification(novelId, reason));
            return ValueTask.CompletedTask;
        }
    }

    private sealed record StaleNotification(long NovelId, string Reason);

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> RequestBodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class RecordingAnchorServiceForCorpus : IReferenceAnchorService
    {
        public string? LastSearchQuery { get; private set; }

        public Exception? SearchException { get; init; }

        public ValueTask<IReadOnlyList<ReferenceAnchorPayload>> GetAnchorsAsync(long novelId, CancellationToken cancellationToken)
        {
            IReadOnlyList<ReferenceAnchorPayload> anchors =
            [
                new ReferenceAnchorPayload(
                    101, novelId, "全局雨夜参考", "作者", "D:\\books\\a.md", "markdown", "user_provided",
                    "hash", "v1", ReferenceAnchorBuildStates.Ready,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "private", "user_verified", []),
            ];
            return ValueTask.FromResult(anchors);
        }

        public async ValueTask<IReadOnlyList<PageResultPayload<ReferenceMaterialPayload>>> SearchMaterialsBatchAsync(
            IReadOnlyList<SearchReferenceMaterialsPayload> inputs,
            CancellationToken cancellationToken)
        {
            var results = new List<PageResultPayload<ReferenceMaterialPayload>>(inputs.Count);
            foreach (var input in inputs)
            {
                results.Add(await SearchMaterialsAsync(input, cancellationToken));
            }

            return results;
        }

        public ValueTask<PageResultPayload<ReferenceMaterialPayload>> SearchMaterialsAsync(SearchReferenceMaterialsPayload input, CancellationToken cancellationToken)
        {
            LastSearchQuery = input.Query;
            if (SearchException is not null)
            {
                throw SearchException;
            }
            ReferenceMaterialPayload material = new(
                "mat-rain-001", 101, "seg-rain-001", "sentence",
                "environment", "restrained", "rain_threshold", "close", "delayed_reaction",
                0.91, 0.88, 0.9,
                "雨声压低了整条街的呼吸，林岚没有立刻开口。",
                "hash-mat", "test", true, DateTimeOffset.UtcNow);
            return ValueTask.FromResult(new PageResultPayload<ReferenceMaterialPayload>([material], 1, 1, 1, 1));
        }

        public ValueTask<ReferenceAnchorPayload> CreateAnchorAsync(CreateReferenceAnchorPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorPayload> RegisterMaterializationSourceAsync(CreateReferenceAnchorPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorPayload> RegisterMaterializationSourceFromContentAsync(
            CreateReferenceAnchorFromContentPayload input,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<ReferenceAnchorPayload>> CreateAnchorsAsync(CreateReferenceAnchorsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<CreateReferenceAnchorsResultPayload> CreateAnchorsWithResultAsync(CreateReferenceAnchorsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorBuildStatusPayload> RebuildAnchorAsync(long novelId, long anchorId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorBuildStatusPayload?> GetBuildStatusAsync(long novelId, long anchorId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceMaterialEmbeddingBackfillPayload> BackfillMaterialEmbeddingsAsync(BackfillReferenceMaterialEmbeddingsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceMaterialCoveragePayload> GetMaterialCoverageAsync(GetReferenceMaterialCoveragePayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<PageResultPayload<ReferenceMaterialTagReviewItemPayload>> GetMaterialTagReviewQueueAsync(GetReferenceMaterialTagReviewQueuePayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceMaterialDetailPayload?> GetMaterialDetailAsync(GetReferenceMaterialDetailPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceSourceSegmentDetailPayload?> GetSourceSegmentDetailAsync(GetReferenceSourceSegmentDetailPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceSourceProcessingDetailPayload?> GetSourceProcessingDetailAsync(GetReferenceSourceProcessingDetailPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceMaterialPayload> UpdateMaterialTagsAsync(UpdateReferenceMaterialTagsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<ReferenceMaterialPayload>> UpdateMaterialsTagsAsync(UpdateReferenceMaterialsTagsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceUserFeedbackPayload> RecordUserFeedbackAsync(RecordReferenceUserFeedbackPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<ReferenceUserFeedbackPayload>> GetUserFeedbackAsync(GetReferenceUserFeedbackPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DeleteAnchorAsync(long novelId, long anchorId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DeleteAnchorsAsync(DeleteReferenceAnchorsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DeleteMaterialsAsync(DeleteReferenceMaterialsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask RestoreMaterialsAsync(RestoreReferenceMaterialsPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorPayload> PromoteAnchorToWorkspaceCorpusAsync(PromoteReferenceAnchorToWorkspaceCorpusPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<ReferenceAnchorPayload>> PromoteAnchorsToWorkspaceCorpusAsync(PromoteReferenceAnchorsToWorkspaceCorpusPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ReferenceAnchorPayload> UpdateAnchorMetadataAsync(UpdateReferenceAnchorMetadataPayload input, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
