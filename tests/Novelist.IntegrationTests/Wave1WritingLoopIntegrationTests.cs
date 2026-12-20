using System.Text.Json;
using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.App.UI.Components.Chat;
using Novelist.App.UI.Components.Content;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.Contracts.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>
/// Wave 1 (W1-01 ~ W1-08) 端到端回归测试：
/// 覆盖 choices 访谈选项解析、章节细纲 outlines/NNN.md 单一真值与覆盖度/无重复推进、
/// ApprovalMode 真实执行语义、历史会话完整回放与 Subagent 隔离，以及无头 UI 渲染。
/// </summary>
[Collection("AwAUI desktop")]
public sealed class Wave1WritingLoopIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-wave1-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ChatMarkdownReusesParsedChoicesOnlyUntilTheContentChanges()
    {
        var message = new ChatUiMessage { Content = "第一段" };
        var parsed = message.ParsedContent;
        message.Thinking = "继续";
        Assert.Same(parsed, message.ParsedContent);
        message.Content += "\n```choices\n{\"options\":[\"出发\",\"等待\"]}\n```";
        Assert.NotSame(parsed, message.ParsedContent);
        Assert.Equal(["出发", "等待"], message.ParsedContent.Options);
        Assert.Equal("第一段", message.ParsedContent.CleanMarkdown);
    }

    [Fact]
    public void ChoiceBlockParserExtractsValidChoicesAndFallsBackSafelyOnInvalidJson()
    {
        const string validMarkdown = """
            这一场冲突有两种推进方式，你想走哪条？

            ```choices
            {"options": ["参考《雾港》冷处理推进", "直接正面对质爆发", "都不满意，换个方向"]}
            ```
            """;

        var parsed = ChoiceBlockParser.Parse(validMarkdown);
        Assert.Equal("这一场冲突有两种推进方式，你想走哪条？", parsed.CleanMarkdown);
        Assert.Equal(3, parsed.Options.Count);
        Assert.Equal("参考《雾港》冷处理推进", parsed.Options[0]);

        const string invalidMarkdown = """
            原样文本

            ```choices
            {invalid json
            ```
            """;
        var fallback = ChoiceBlockParser.Parse(invalidMarkdown);
        Assert.Empty(fallback.Options);
        Assert.Equal(invalidMarkdown, fallback.CleanMarkdown);
    }

    [Fact]
    public void ChatHistoryReplayerPreservesCorpusUsageToolsCompressionAndIsolatesSubagents()
    {
        var now = DateTimeOffset.UtcNow;
        var corpusMeta = JsonSerializer.Serialize(new
        {
            materials = new[]
            {
                new
                {
                    material_id = "mat-1",
                    anchor_id = 10L,
                    anchor_title = "雨夜参考",
                    text_preview = "雨声压低了整条街的呼吸。",
                    tags = new[] { "environment", "tension" }
                }
            }
        });
        var toolMeta = JsonSerializer.Serialize(new
        {
            tool_displays = new[]
            {
                new { tool_id = "t1", tool_name = "read", display_text = "读取第1章", success = true }
            }
        });

        var raw = new List<SessionMessagePayload>
        {
            new(1, "s1", 1, "user", "帮我细化第一章", null, 10, null, 1, true, true, null, "main", null, now),
            new(2, "s1", 1, "system", "", null, 0, corpusMeta, 1, false, true, "corpus_usage", "main", null, now),
            new(3, "s1", 1, "assistant", "前文记忆检查：主角尚未拿到钥匙", "子思考", 20, toolMeta, 1, false, true, null, "memory", "sub-mem-1", now),
            new(4, "s1", 1, "assistant", "这是细化后的方案", "主思考", 30, toolMeta, 1, true, true, null, "main", null, now),
            new(5, "s1", 2, "system", "已压缩历史上下文", null, 0, null, 2, false, true, "compression", "main", null, now),
            new(6, "s1", 3, "system", "", null, 0, null, 2, false, true, "user_stopped", "main", null, now)
        };

        var replayed = ChatHistoryReplayer.Replay(raw);

        Assert.Equal(4, replayed.Count); // user + assistant + compression + user_stopped
        Assert.Equal("user", replayed[0].Role);
        var assistant = replayed[1];
        Assert.Equal("assistant", assistant.Role);
        Assert.Equal("这是细化后的方案", assistant.Content);
        Assert.Equal("主思考", assistant.Thinking);
        Assert.Single(assistant.CorpusUsage);
        Assert.Equal("雨夜参考", assistant.CorpusUsage[0].AnchorTitle);
        Assert.Single(assistant.ToolCalls);
        Assert.Equal("读取第1章", assistant.ToolCalls[0].DisplayText);
        var sub = Assert.Single(assistant.Subagents);
        Assert.Equal("memory", sub.AgentType);
        Assert.Equal("记忆检索员", sub.DisplayTitle);
        Assert.Equal("读取第1章", Assert.Single(sub.ToolCalls).DisplayText);
        Assert.Contains("主角尚未拿到钥匙", sub.Content);

        Assert.Equal("compression", replayed[2].SystemKind);
        Assert.Equal("interrupted", replayed[3].SystemKind);

        var (delType, delDetail) = ChatHistoryReplayer.ExtractApprovalSummary(new Dictionary<string, object?>
        {
            ["approval_type"] = "delete",
            ["payload"] = System.Text.Json.JsonSerializer.SerializeToElement(new { table = "characters", id = 7, deleted = "林岚" })
        });
        Assert.Equal("delete", delType);
        Assert.Contains("角色", delDetail);
        Assert.Contains("林岚", delDetail);
    }

    [Fact]
    public async Task ChapterOutlineFileIsPreferredTruthForCoverageAndAdvanceDoesNotDuplicateFar()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("细纲真值测试", "", "悬疑"), CancellationToken.None);
        await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第二章"), CancellationToken.None);

        // 导入一份 Ready 参考书用于覆盖度命中
        var refPath = Path.Combine(_root, "rain-ref.md");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(
            refPath,
            "# 第一章 雨夜门口\n\n" +
            "雨声压低了整条街的呼吸，檐角积水一滴滴砸在石阶上，像有人在暗处掐着表数秒。\n\n" +
            "林岚喉咙发紧，手指按在门把上停了半息，终于还是压住情绪没有开口，只盯着门缝里渗出的微光。\n\n" +
            "确认线索后她轻轻合上笔记本，推门离去，把湿冷的夜风关在了身后。\n");
        var anchor = await runtime.ReferenceAnchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(novel.Id, "雨夜范本", null, refPath, ReferenceSourceKinds.Markdown, "user_provided"),
            CancellationToken.None);
        var buildStatus = await runtime.ReferenceAnchors.RebuildAnchorAsync(novel.Id, anchor.AnchorId, CancellationToken.None);
        Assert.Equal(ReferenceAnchorBuildStates.Ready, buildStatus.Status);

        // 不写 next 计划，直接写 outlines/002.md -> 覆盖度应自动读取 outlines/002.md！
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, "outlines/002.md", "- 林岚喉咙发紧\n- 推门离去"),
            CancellationToken.None);

        var coverage = await runtime.ChapterCorpusCoverage.ComputeCoverageAsync(
            new GetChapterCorpusCoveragePayload(novel.Id, 2, Refresh: true),
            CancellationToken.None);

        Assert.Equal("outlines/002.md", coverage.Scope);
        Assert.Equal(2, coverage.TotalCount);
        Assert.True(coverage.CoveredCount >= 1);
        Assert.True(coverage.Sufficient); // >= DefaultSufficientRatio (0.5)
        Assert.Equal(0.5, ChapterCorpusCoverageService.DefaultSufficientRatio);

        // 连续推进 3 章计划：验证 far 不会重复追加早期的 near 行
        await runtime.Planning.UpdateChapterPlanAsync(novel.Id, new UpdateChapterPlanPayload("far", "全书总纲"), CancellationToken.None);
        await runtime.Planning.UpdateChapterPlanAsync(novel.Id, new UpdateChapterPlanPayload("near", "卷一核心冲突"), CancellationToken.None);

        for (var i = 1; i <= 3; i++)
        {
            await runtime.Planning.UpdateChapterPlanAsync(novel.Id, new UpdateChapterPlanPayload("next", $"第{i}章细纲要点"), CancellationToken.None);
            await runtime.Planning.AdvanceChapterPlanAsync(new AdvanceChapterPlanPayload(novel.Id), CancellationToken.None);
        }

        var plans = await runtime.Planning.GetChapterPlansAsync(novel.Id, CancellationToken.None);
        var farLines = plans.Single(p => p.Scope == "far").Content.Split('\n');
        Assert.Single(farLines, line => line.Trim() == "卷一核心冲突");
        Assert.Single(farLines, line => line.Trim() == "第1章细纲要点");
    }

    [Fact]
    public async Task DesktopRuntimeEnforcesApprovalModeFromSettings()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        await runtime.Settings.SetApprovalModeAsync("auto", CancellationToken.None);

        var autoResult = await runtime.Approvals.RequestApprovalAsync(
            new ToolApprovalRequestPayload(
                "sess-auto",
                1,
                "edit-auto-1",
                "edit",
                "file_edit",
                JsonSerializer.SerializeToElement(new { path = "chapters/001.md" }),
                "写入第1章",
                "file_edit"),
            CancellationToken.None);
        Assert.True(autoResult.Approved);

        // delete 即使在 auto 模式也必须阻断等待人工确认
        var deleteTask = runtime.Approvals.RequestApprovalAsync(
            new ToolApprovalRequestPayload(
                "sess-auto",
                1,
                "del-auto-1",
                "delete_record",
                "delete",
                JsonSerializer.SerializeToElement(new { table = "characters", id = 1 }),
                "删除角色",
                "delete"),
            CancellationToken.None).AsTask();
        Assert.False(deleteTask.IsCompleted);
        await runtime.Approvals.CompleteAsync(new ToolApprovalDecisionPayload("del-auto-1", true, string.Empty), CancellationToken.None);
        var deleteResult = await deleteTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(deleteResult.Approved);
    }

    [Fact]
    public async Task ContentAndChatPanelsRenderEditableOutlineAndDiffInHeadlessHost()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("闭环无头验收", "", "悬疑"), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(new SaveContentPayload(novel.Id, "outlines/001.md", "- 节拍一：雨夜敲门\n- 节拍二：发现旧信"), CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        state.ActiveNovelIdCell.Value = novel.Id;
        await state.OpenFileTabAsync(chapter.FilePath, "第1章", initialViewMode: "outline");
        state.OpenDiffTab("outlines/001.md", "第1章细纲差异", "- 节拍一：雨夜敲门", "- 节拍一：雨夜敲门\n- 节拍二：发现旧信", "tool-diff-1", "补充第二拍");

        var platform = new HeadlessPlatform();
        Reactive.DefaultDispatcher = platform.Dispatcher;
        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "Wave1 Writing Loop", Size = new Size(1280, 800) });

        var chat = new ChatPanel { Width = 380 };
        var layout = new Div
        {
            Style = "display: flex; flex-direction: row; width: 100%; height: 100%;",
            Children = { new ContentPanel(), chat }
        };
        var root = Context.Provide(runtime, Context.Provide(state, layout));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        host.RunFrame();
        using var diffShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(diffShot);
        Assert.Equal(1280, diffShot.Width);

        var child = new ChatSubagentItem { SubTaskId = "call-1", AgentType = "review", Content = "**核对** 角色动机", Completed = true };
        child.ToolCalls.Add(new ChatToolItem { ToolId = "read-1", ToolName = "read", DisplayText = "读取第1章", Phase = "completed", Success = true });
        var reply = new ChatUiMessage { Id = "answer", Content = "审阅完成" };
        reply.Subagents.Add(child);
        chat.ApplyHistory(new("history", novel.Id, "审稿", "model", "", 1, 1, null, "", ""), [reply]);
        chat.ToggleSubagent("answer:call-1");
        host.RunFrame();
        using var reviewShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(reviewShot);
        Assert.Equal(1280, reviewShot.Width);

        // 切回章节细纲编辑视图再渲染一帧
        state.CloseTab("diff:tool-diff-1");
        host.RunFrame();
        using var outlineShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(outlineShot);
        Assert.Equal(800, outlineShot.Height);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    private AppInitializationOptions CreateOptions() => new()
    {
        ConfigDirectory = Path.Combine(_root, "config"),
        DefaultDataDirectory = Path.Combine(_root, "data"),
        EnableLegacyMigration = false
    };
}
