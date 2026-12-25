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
using Novelist.App.UI.Components.Help;
using Novelist.App.UI.Components.Settings;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>
/// 纯 C# AwAUI Headless 渲染与交互冒烟测试：
/// 直接使用 HeadlessPlatform + SoftwareRenderBackend 挂载真实 AwAUI 视图树，
/// 验证布局、主题切换、关键面板渲染与自绘图形（Sugiyama 关系图、泳道图、热力图）零异常。
/// </summary>
[Collection("AwAUI desktop")]
public sealed class AwAuiHeadlessUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-headless-ui-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void StartupFailureNodeRendersCleanlyInHeadlessHost()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();

        using var builder = CreateHeadlessBuilder(560, 360);
        using var host = builder.CreateHost(DesktopStartupFailurePresenter.CreateFailureNode());
        host.RunFrame();

        using var snapshot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(snapshot);
        Assert.Equal(560, snapshot.Width);
        Assert.Equal(360, snapshot.Height);
        Assert.True(host.Root.RootElement.ChildCount > 0);
    }

    [Fact]
    public async Task InitViewRendersWhenWorkspaceIsNotInitialized()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        var state = HeadlessAppState.Create(runtime);
        state.ViewModeCell.Value = RootViewMode.Init;

        using var builder = CreateHeadlessBuilder(1280, 800);
        var root = Context.Provide(runtime, Context.Provide(state, new NovelistRootView()));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);
        host.RunFrame();

        using var snapshot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(snapshot);
        SaveSnapshot(snapshot, "welcome");
        Assert.Equal(1280, snapshot.Width);
        Assert.Equal(800, snapshot.Height);
        Assert.True(HasNonUniformPixels(snapshot));
    }

    [Fact]
    public async Task StartupRendersLoadingAndRetriesWithFreshWorkspaceSettings()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        var initial = await WorkspaceSnapshot.LoadAsync(runtime);
        Assert.Null(initial);
        Directory.CreateDirectory(options.ConfigDirectory);
        var config = Path.Combine(options.ConfigDirectory, "config.json");
        await File.WriteAllTextAsync(config, "{");
        var malformed = WorkspaceSnapshot.LoadAsync(runtime);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => malformed);
        File.Delete(config);

        await new FileSystemAppInitializationService(options).InitializeAsync(options.DefaultDataDirectory, default);
        await runtime.Settings.SetLastNovelAsync(99, default);
        await runtime.Phase15Settings.SaveLayoutSettingsAsync(new SaveLayoutSettingsPayload(320, 420, 360), default);
        var retry = await WorkspaceSnapshot.LoadAsync(runtime);
        Assert.NotNull(retry);

        // 先完成文件 I/O，确保信号的创建、发布和渲染在同一无头 UI 线程。
        await File.WriteAllTextAsync(Path.Combine(options.ConfigDirectory, "ui-theme.json"), """{"dark":true}""");
        var state = HeadlessAppState.Create(runtime);
        Assert.True(state.IsDarkCell.Peek());
        state.SetDark(false);
        Assert.False(HeadlessAppState.Create(runtime).IsDarkCell.Peek());
        using var builder = CreateHeadlessBuilder(1280, 800);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        host.RunFrame();
        Assert.Equal(RootViewMode.Loading, state.ViewModeCell.Peek());
        await state.CheckStartupAsync(Task.FromResult(initial));
        Assert.Equal(RootViewMode.Init, state.ViewModeCell.Peek());
        await state.CheckStartupAsync(malformed);
        Assert.Equal(RootViewMode.Error, state.ViewModeCell.Peek());
        Assert.NotNull(state.StartupErrorCell.Peek());
        await state.CheckStartupAsync(Task.FromResult<WorkspaceSnapshot?>(retry));
        Assert.Null(state.StartupErrorCell.Peek());
        Assert.Equal(RootViewMode.Workspace, state.ViewModeCell.Peek());
        Assert.Equal(320, state.SidebarWidthCell.Peek());
        Assert.Equal(420, state.ChatPanelWidthCell.Peek());
        Assert.Equal(0, state.ActiveNovelIdCell.Peek());
        Assert.Equal("novels", state.ActivePanelCell.Peek());
        Assert.False(runtime.MaterializationWorker.IsRunning);

        host.RunFrame();
        Assert.Equal(RootViewMode.Workspace, state.ViewModeCell.Peek());
        using var frame = host.CaptureSnapshot(1.0f);
        Assert.NotNull(frame);
        Assert.True(HasNonUniformPixels(frame));
    }

    [Fact]
    public async Task WorkspaceViewsAndThemeToggleRenderAcrossAllPrimaryPanels()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("雾港夜话", "一部用于 AwAUI 无头渲染验收的悬疑小说。", "悬疑"),
            CancellationToken.None);
        foreach (var title in new[] { "回港", "旧船票", "无人应答" })
            await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, title), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "第四章 雨落码头"), CancellationToken.None);
        foreach (var title in new[] { "灯塔来信", "暗流", "退潮" })
            await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, title), CancellationToken.None);
        const string manuscript = """
            # 第四章 雨落码头

            　　雨落在码头上，像一把旧梳子，慢慢梳开了海面的雾。
            　　林深下船时，岸上只剩一家卖馄饨的小摊。摊主背对着他，正把洗净的白瓷碗一只只倒扣在木板上。
            　　「今天还有船吗？」他问。
            　　老人没回头，伸出两根手指，朝海上指了指。
            　　林深顺着望过去。雾里亮着两盏灯，一盏在高处，隔几秒就闪一下。另一盏贴着水面，正慢慢向岸边靠近。
            　　他摸了摸口袋里的船票。薄薄的一张纸，早被雨水泡软了，唯独背面那行铅笔字还清清楚楚。
            　　别上第二条船。
            """;
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, manuscript),
            CancellationToken.None);

        var c1 = await runtime.World.CreateCharacterAsync(
            novel.Id,
            new CreateCharacterPayload("林岚", "主角 · 曾任旧港档案员", "冷静克制", "细节洞察"),
            CancellationToken.None);
        var c2 = await runtime.World.CreateCharacterAsync(
            novel.Id,
            new CreateCharacterPayload("周叙", "搭档 · 港口修船厂技师", "敏锐直接", "机械检修"),
            CancellationToken.None);
        await runtime.World.UpdateCharacterRelationshipAsync(
            novel.Id,
            new UpdateCharacterRelationshipPayload(0, c1.Id, c2.Id, "合作", "旧日同窗，共同追查港口档案", null),
            CancellationToken.None);
        await runtime.Planning.CreateStoryArcAsync(
            novel.Id,
            new CreateStoryArcPayload("主线：雾港日志", "main", "从第一章贯穿全书的港口迷案", 5),
            CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        var novels = await runtime.Novels.GetNovelsAsync(CancellationToken.None);
        state.NovelsCell.Value = novels;
        state.ActiveNovelIdCell.Value = novel.Id;
        state.ViewModeCell.Value = RootViewMode.Workspace;
        state.ActivePanelCell.Value = "chapters";
        await state.OpenFileTabAsync(chapter.FilePath, $"第{chapter.ChapterNumber}章 {chapter.Title}");

        using var builder = CreateHeadlessBuilder(1366, 860);
        var root = Context.Provide(runtime, Context.Provide(state, new NovelistRootView()));
        using var host = builder.CreateHost(root);
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        // 1. 浅色正文编辑与聊天双栏
        host.RunFrame();
        var tree = host.Root.RootElement!;
        Element Find(string id) => Assert.Single(Descendants(tree), e => e.Id == id);
        PumpUntil(host, () => Descendants(tree).Count(e => e.HasClass("chapter-label")) == 7);
        var chat = Assert.IsType<ChatPanel>(Find("chat-panel").Owner);
        chat.ApplyHistory(new("review", novel.Id, "悬念", "model", "", 1, 1, null, "", ""),
        [
            new ChatUiMessage { Role = "user", Content = "这里的悬念够吗？" },
            new ChatUiMessage { Role = "assistant", Content = "够了。读者刚想知道那盏灯是什么，就看到了船票上的警告。\n\n如果想让人猜船上坐着谁，可以给老人加一个动作。\n\n> 老人看了看水面，又把刚扣好的碗翻过来一只，摆在林深对面。" }
        ]);
        host.RunFrame();
        host.RunFrame();
        host.RunFrame();
        var input = Assert.IsType<InputElement>(Find("manuscript"));
        Assert.DoesNotContain("# 第四章", input.Value);
        Assert.True(input.BoundingRect.Width is > 580 and <= 660);
        AssertWorkspaceBars(tree, 1366, 860);
        using var lightShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(lightShot);
        SaveSnapshot(lightShot, "work-light");
        var lightChecksum = ComputePixelSampleChecksum(lightShot);
        Assert.True(HasNonUniformPixels(lightShot));

        // 2. 切换深色主题，验证整棵视觉树真实重绘变色
        NovelistTheme.Apply(host.Root, isDark: true);
        state.SetDark(true);
        host.RunFrame();
        host.RunFrame();
        using var darkShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(darkShot);
        SaveSnapshot(darkShot, "work-dark");
        var darkChecksum = ComputePixelSampleChecksum(darkShot);
        Assert.NotEqual(lightChecksum, darkChecksum);

        state.SetTheme(NovelistTheme.Find("paper", false));
        NovelistTheme.Apply(host.Root, state.PaletteCell.Peek());
        input.Focus();
        input.SetSelectionRange(6, 10);
        host.Root.Input.DispatchClick(Find("enter-focus"));
        Assert.True(state.FocusModeCell.Peek());
        host.RunFrame();
        host.RunFrame();
        Assert.Equal(manuscript, state.ActiveTab!.Content);
        Assert.False(state.ActiveTab.IsDirty);
        Assert.Same(input, Find("manuscript"));
        Assert.Equal(6, input.SelectionStart);
        Assert.Equal(10, input.SelectionEnd);
        Assert.Same(chat, Find("chat-panel").Owner);
        Assert.InRange(input.BoundingRect.X, 350, 360);
        input.SetSelectionRange(input.Value.Length, input.Value.Length);
        input.Focus();
        host.RunFrame();
        using var writing = host.CaptureSnapshot(1f);
        Assert.NotNull(writing);
        SaveSnapshot(writing, "work-focus");
        host.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, default, false, 0, TimeSpan.Zero), "Escape");
        host.RunFrame();
        Assert.False(state.FocusModeCell.Peek());
        Assert.Same(input, Find("manuscript"));
        host.Root.Input.DispatchClick(Find("toggle-assistant"));
        host.Root.Input.DispatchClick(Find("enter-focus"));
        host.RunFrame();
        state.RevealAssistant();
        host.RunFrame();
        Assert.False(state.FocusModeCell.Peek());
        Assert.False(state.ChatHiddenCell.Peek());
        Assert.Same(chat, Find("chat-panel").Owner);
        host.Root.Input.DispatchClick(Find("type-settings"));
        host.RunFrame();
        host.Root.Input.DispatchClick(Find("larger-type"));
        host.RunFrame();
        Assert.Equal(21, state.TextSizeCell.Peek());
        Assert.Same(input, Find("manuscript"));

        host.Root.Input.DispatchClick(Find("edit-options"));
        host.RunFrame();
        host.Root.Input.DispatchClick(Find("toggle-source"));
        host.RunFrame();
        Assert.Equal("source", state.ActiveTab.ViewMode);
        Assert.Equal(manuscript, state.ActiveTab.Content);
        host.Root.Input.DispatchClick(Find("edit-options"));
        host.RunFrame();
        host.Root.Input.DispatchClick(Find("toggle-source"));
        host.RunFrame();
        Assert.Equal("content", state.ActiveTab.ViewMode);
        Assert.Equal(manuscript, state.ActiveTab.Content);
        Assert.False(state.ActiveTab.IsDirty);
        state.SetDark(true);
        NovelistTheme.Apply(host.Root, state.PaletteCell.Peek());

        // 3. 依次切换全套核心业务面板 + 全局弹窗，确保零渲染/布局异常
        string[] panels =
        [
            "novels",
            "chapters",
            "skills",
            "search",
            "characters",
            "locations",
            "storyarcs",
            "timeline",
            "reader",
            "preferences",
            "reference",
            "git-history",
            "profile"
        ];

        foreach (var panel in panels)
        {
            state.ActivePanelCell.Value = panel;
            host.RunFrame();
            if (panel == "chapters")
                PumpUntil(host, () => Descendants(tree).Count(e => e.HasClass("chapter-label")) == 7);
            if (panel == "characters")
                PumpUntil(host, () => Descendants(tree).Any(e => e.TextContent == "林岚"));
            if (panel == "git-history")
                PumpUntil(host, () => Descendants(tree).Any(e => e.Id == "review-diff"));
            host.RunFrame();
            using var frame = host.CaptureSnapshot(1.0f);
            Assert.NotNull(frame);
            Assert.Equal(1366, frame.Width);
            Assert.Equal(860, frame.Height);
            Assert.True(HasNonUniformPixels(frame), $"Panel '{panel}' rendered blank frame.");
            SaveSnapshot(frame, "panel-" + panel);
        }

        // 4. 打开设置与帮助弹窗验证浮层渲染
        state.ShowSettingsCell.Value = true;
        host.RunFrame();
        using var settingsFrame = host.CaptureSnapshot(1.0f);
        Assert.NotNull(settingsFrame);
        Assert.True(HasNonUniformPixels(settingsFrame));

        state.ShowSettingsCell.Value = false;
        state.ShowHelpCell.Value = true;
        host.RunFrame();
        using var helpFrame = host.CaptureSnapshot(1.0f);
        Assert.NotNull(helpFrame);
        Assert.True(HasNonUniformPixels(helpFrame));
    }

    [Fact]
    public async Task CompactWorkspaceEditsTheRightChapterAndKeepsSearchAndDraft()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(new("潮汐", "", "悬疑"), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "旧船票"), CancellationToken.None);
        var second = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "第二章 回港"), CancellationToken.None);
        const string text = "# 旧船票\r\n\r\n　　雾🌊\r\n　　码头边";
        await runtime.Chapters.SaveContentAsync(new(novel.Id, chapter.FilePath, text), CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        state.NovelsCell.Value = [novel];
        state.ActiveNovelIdCell.Value = novel.Id;
        state.ViewModeCell.Value = RootViewMode.Workspace;
        state.ActivePanelCell.Value = "chapters";
        state.ChatPanelWidthCell.Value = 680;
        state.SidebarWidthCell.Value = 460;
        await state.OpenFileTabAsync(second.FilePath, second.Title);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title);
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        var root = host.Root.RootElement!;
        Element Find(string id) => Assert.Single(Descendants(root), e => e.Id == id);
        PumpUntil(host, () => Descendants(root).Count(e => e.HasClass("chapter-label")) == 2);
        host.RunFrame();
        var input = Assert.IsType<InputElement>(Find("manuscript"));
        Assert.True(input.BoundingRect.Width >= 390, input.BoundingRect.ToString());
        Assert.True(Find("chat-panel").BoundingRect.X >= input.BoundingRect.X + input.BoundingRect.Width);
        Assert.Equal(680, state.ChatPanelWidthCell.Peek());
        AssertWorkspaceBars(root, 960, 640);
        Assert.Equal(100, Find("editor-tabs").BoundingRect.Top);

        var draft = Assert.Single(Descendants(Find("chat-panel")).OfType<InputElement>(), e => e.IsMultiline);
        draft.Focus();
        host.Root.Input.DispatchTextInput("检查这一段");
        host.RunFrame();
        host.Root.Input.DispatchClick(Find("toggle-assistant"));
        host.RunFrame();
        Assert.True(state.ChatHiddenCell.Peek());
        host.Root.Input.DispatchClick(Find("toggle-assistant"));
        host.RunFrame();
        Assert.Equal("检查这一段", draft.Value);
        Assert.Contains(draft, Descendants(Find("chat-panel")));
        using var narrow = host.CaptureSnapshot(1f);
        Assert.NotNull(narrow);
        SaveSnapshot(narrow, "work-narrow");

        state.PendingHighlightCell.Value = new(chapter.FilePath, text[..text.IndexOf("码头", StringComparison.Ordinal)].EnumerateRunes().Count(), 2);
        host.RunFrame();
        host.RunFrame();
        Assert.Equal("码头", input.SelectedText);
        host.Root.Input.DispatchTextInput("海港");
        host.RunFrame();
        var expected = text.Replace("码头", "海港");
        Assert.Equal(expected, state.ActiveTab!.Content);
        state.ActiveTabIdCell.Value = state.EditorTabsCell.Peek()[0].Id;
        host.RunFrame();
        var next = Assert.IsType<InputElement>(Find("manuscript"));
        Assert.Empty(next.Value);
        next.Focus();
        host.Root.Input.DispatchTextInput("第二章");
        host.RunFrame();
        Assert.Equal("第二章", state.ActiveTab!.Content);
        host.Root.Input.DispatchClick(Find("chapter-history"));
        host.RunFrame();
        Assert.Equal("git-history", state.ActivePanelCell.Peek());
        host.RunFrame();
        var diff = Find("history-diff");
        Assert.True(diff.BoundingRect.Width >= 360 && diff.BoundingRect.Height >= 180, diff.BoundingRect.ToString());
        PumpUntil(host, () => state.EditorTabsCell.Peek().All(t => !t.IsDirty));
        state.ActivePanelCell.Value = "chapters";
        host.RunFrame();
        Assert.Same(next, Find("manuscript"));
        var longText = string.Join("\n", Enumerable.Range(1, 78).Select(i => $"　　第{i}段，潮汐如约而至。"));
        state.UpdateTab(state.ActiveTab!.Id, tab => tab with { Content = longText });
        host.RunFrame();
        next.Focus();
        next.SetSelectionRange(0, 0);
        host.RunFrame();
        host.Root.Input.DispatchPointer(new RawPointerEvent(RawPointerEventType.Wheel, PointerType.Mouse, 1,
            new Point(380, 400), default, default, default, TimeSpan.Zero, wheelDeltaY: -360, preciseWheel: true));
        var scroll = Find("page-scroll").ScrollController!;
        // 平滑滚动按帧间隔推进，繁忙机器和空闲机器的两帧位移不同。
        PumpUntil(host, () => scroll.OffsetY >= 100);
        Assert.InRange(scroll.OffsetY, 100, 600);
        Assert.NotNull(host.Root.Input.TextInputMethod?.Client);
        next.SetSelectionRange(longText.Length, longText.Length);
        host.RunFrame();
        host.RunFrame();
        Assert.InRange(scroll.OffsetY, scroll.MaxOffset.Y - 3, scroll.MaxOffset.Y + 3);
        Assert.Equal(expected, await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, CancellationToken.None));
        Assert.Equal("第二章", await runtime.Chapters.GetContentAsync(novel.Id, second.FilePath, CancellationToken.None));
    }

    private static void AssertWorkspaceBars(Element root, int width, int height)
    {
        var bars = Descendants(root).Where(e => e.HasClass("work-bar") && e.BoundingRect.Width > 0)
            .Select(e => e.BoundingRect).OrderBy(b => b.Left).ToArray();
        Assert.Equal(5, bars.Length); // 三栏与两条拖动区
        Assert.Equal(0, bars[0].Left);
        Assert.Equal(width, bars[^1].Right);
        for (var i = 0; i < bars.Length; i++)
        {
            Assert.Equal(48, bars[i].Top);
            Assert.Equal(100, bars[i].Bottom);
            // 目录右侧和助手左侧各有一条 1px 边框，拖动区紧贴边框。
            if (i > 0) Assert.Equal(bars[i - 1].Right + (i is 1 or 4 ? 1 : 0), bars[i].Left);
        }
        var footers = Descendants(root).Where(e => e.HasClass("work-footer") && e.BoundingRect.Width > 0)
            .Select(e => e.BoundingRect).OrderBy(b => b.Left).ToArray();
        Assert.Equal(4, footers.Length);
        for (var i = 0; i < footers.Length; i++)
        {
            Assert.Equal(height - 52, footers[i].Top);
            Assert.Equal(bars[i].Left, footers[i].Left);
            Assert.Equal(bars[i].Right, footers[i].Right);
        }
    }

    [Fact]
    public async Task NarrowPanelsRemainUsableWithBothSidebarsOpen()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(new("海潮", "", ""), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "旧船票"), CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(new(novel.Id, chapter.FilePath, "第一句\n第二句"), CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title);
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        // 异步加载提交、文件、差异时与桌面端共用 UI 线程调度方式。
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        var root = host.Root.RootElement!;
        Element Find(string id) => Assert.Single(Descendants(root), e => e.Id == id);
        PumpUntil(host, () => Descendants(root).Any(e => e.HasClass("chapter-label")));
        foreach (var panel in new[] { "characters", "locations", "storyarcs", "reader", "preferences", "timeline", "search", "skills", "reference", "profile", "novels", "git-history" })
        {
            state.ActivePanelCell.Value = panel;
            host.RunFrame();
            if (panel is "characters" or "locations")
            {
                var hint = panel == "characters" ? "点击「新建角色」" : "点击「新建地点」";
                PumpUntil(host, () => Descendants(root).Any(e => e.TextContent?.StartsWith(hint) == true));
            }
            if (panel == "git-history")
                PumpUntil(host, () => Descendants(root).Any(e => e.Id == "review-diff"));
            if (panel is not ("profile" or "novels"))
            {
                var main = Descendants(root).Last(e => e.HasClass("work-bar") && e.BoundingRect.Width >= 450);
                Assert.Equal(48, main.BoundingRect.Top);
                Assert.Equal(100, main.BoundingRect.Bottom);
                Assert.All(main.Children, child =>
                {
                    Assert.True(child.BoundingRect.Left >= main.BoundingRect.Left);
                    Assert.True(child.BoundingRect.Right <= main.BoundingRect.Right, panel);
                });
            }
            if (panel is "characters" or "locations")
            {
                var actions = Find("entity-actions");
                Assert.True(actions.BoundingRect.Right <= Find("chat-panel").BoundingRect.Left, actions.BoundingRect.ToString());
            }
            host.RunFrame();
            using var snapshot = host.CaptureSnapshot(1f);
            Assert.NotNull(snapshot);
            SaveSnapshot(snapshot, "narrow-" + panel);
            Assert.True(HasNonUniformPixels(snapshot), panel);
            if (panel == "search")
            {
                var search = Assert.Single(Descendants(root).OfType<InputElement>(), e => e.Placeholder?.Contains("回车搜索") == true);
                search.Focus();
                host.Root.Input.DispatchTextInput("第二句");
                host.RunFrame();
                host.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Enter, default, false, 0, TimeSpan.Zero), "Enter");
                PumpUntil(host, () => Descendants(root).Any(e => e.TextContent?.Contains("【第二句】") == true));
            }
        }
        var diff = Find("history-diff");
        Assert.True(diff.BoundingRect.Width >= 360 && diff.BoundingRect.Height >= 180, diff.BoundingRect.ToString());
        Assert.True(diff.BoundingRect.Right <= Find("chat-panel").BoundingRect.Left);
    }

    [Fact]
    public async Task ReaderCreationUsesSelectedFilterAndShowsSavedEntry()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var book = await runtime.Novels.CreateNovelAsync(new("潮汐", "", ""), default);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        state.ActivePanelCell.Value = "reader";
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        IEnumerable<Element> Elements() => Descendants(host.Root.RootElement!);
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Elements().First(e => e.TextContent?.Trim() == label && !e.Children.Any()));
            host.RunFrame();
        }
        Click("已知事实");
        Click("+ 添加读者认知");
        var field = Elements().OfType<InputElement>().Single(e => e.Placeholder?.StartsWith("读者目前") == true);
        field.Focus();
        host.Root.Input.DispatchTextInput("船票已经过期");
        host.RunFrame();
        Click("保存");
        PumpUntil(host, () => Elements().Any(e => e.TextContent == "船票已经过期" && e is not InputElement));
        var saved = Assert.Single(await runtime.Planning.GetReaderPerspectivesAsync(book.Id, default));
        Assert.Equal(ReaderPerspectiveTypes.Known, saved.Type);
    }

    [Fact]
    public async Task PlanScopesKeepSeparateDraftsAndSaveTheRequestedScope()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var book = await runtime.Novels.CreateNovelAsync(new("潮汐", "", ""), default);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        state.ActivePanelCell.Value = "timeline";
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        var root = host.Root.RootElement!;
        InputElement Plan() => Assert.Single(Descendants(root).OfType<InputElement>(), e => e.Placeholder?.StartsWith("编写当前层级") == true);
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Descendants(root).First(e => e.TextContent == label && !e.Children.Any()));
            host.RunFrame();
        }
        Plan().Focus();
        host.Root.Input.DispatchTextInput("旧船票");
        host.RunFrame();
        Click("部纲（近期）");
        Assert.Empty(Plan().Value);
        Plan().Focus();
        host.Root.Input.DispatchTextInput("回港");
        host.RunFrame();
        Assert.Equal("回港", Plan().Value);
        Click("细纲（下一章）");
        Assert.Equal("旧船票", Plan().Value);
        Click("保存计划");
        Click("部纲（近期）");
        PumpUntil(host, () => state.PlanVersionCell.Peek() > 0);
        Assert.Equal("回港", Plan().Value);
        Click("推进下一章计划");
        Assert.Equal("回港", Plan().Value);
        var plans = await runtime.Planning.GetChapterPlansAsync(book.Id, default);
        Assert.Equal("旧船票", plans.Single(p => p.Scope == "next").Content);
        Assert.Empty(plans.Single(p => p.Scope == "near").Content);
    }

    [Fact]
    public async Task AdjustReferencesReturnsToCurrentChapterAndDraft()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var novel = await runtime.Novels.CreateNovelAsync(new("潮汐", "", ""), default);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "旧船票"), default);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title);
        state.ChatDraftCell.Value = "检查本章对白";
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        IEnumerable<Element> Elements() => Descendants(host.Root.RootElement!);
        void Click(string text)
        {
            host.Root.Input.DispatchClick(Elements().First(e => e.TextContent == text));
            host.RunFrame();
        }
        PumpUntil(host, () => Elements().Any(e => e.TextContent == "调整参考"));
        Click("调整参考");
        PumpUntil(host, () => Elements().Any(e => e.TextContent == "管理作者包") &&
            !Elements().Any(e => e.TextContent == "正在同步参考设置…"));
        Click("向量检索");
        Assert.True(state.ShowSettingsCell.Value);
        Assert.Equal("embedding", state.SettingsTabCell.Value);
        state.ShowSettingsCell.Value = false;
        host.RunFrame();
        Click("管理作者包");
        PumpUntil(host, () => Elements().Any(e => e.TextContent == "作品作者包"));
        Assert.Equal("reference", state.ActivePanelCell.Value);
        Click("返回写作");
        Assert.Equal("chapters", state.ActivePanelCell.Value);
        Assert.Equal(chapter.FilePath, state.ActiveTab?.Path);
        Assert.Contains(Elements().OfType<InputElement>(), e => e.Value == "检查本章对白");
    }

    [Fact]
    public async Task LeavingEditorForShelfKeepsAutosaveAndAssistantDraft()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(new("潮汐", "", ""), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "旧船票"), CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title);
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        Element Find(string id) => Assert.Single(Descendants(host.Root.RootElement!), e => e.Id == id);
        var draft = Assert.Single(Descendants(Find("chat-panel")).OfType<InputElement>(), e => e.IsMultiline);
        draft.Focus();
        host.Root.Input.DispatchTextInput("待发的问题");
        host.RunFrame();
        var input = Assert.IsType<InputElement>(Find("manuscript"));
        input.Focus();
        host.Root.Input.DispatchTextInput("刚写的一句");
        Assert.True(state.ActiveTab!.IsDirty);
        state.ActivePanelCell.Value = "novels";
        host.RunFrame();
        PumpUntil(host, () => !state.ActiveTab!.IsDirty);
        state.ActivePanelCell.Value = "chapters";
        host.RunFrame();
        Assert.Same(input, Find("manuscript"));
        Assert.Equal("待发的问题", Assert.Single(Descendants(Find("chat-panel")).OfType<InputElement>(), e => e.IsMultiline).Value);
        Assert.Equal("刚写的一句", await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, CancellationToken.None));
    }

    [Fact]
    public async Task SwitchingNovelsSavesAllDraftsOnceAndLeavesConflictingVersionsIntact()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var first = await runtime.Novels.CreateNovelAsync(new("雾", "", ""), CancellationToken.None);
        var second = await runtime.Novels.CreateNovelAsync(new("海", "", ""), CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(first.Id, "雾"), CancellationToken.None);
        var other = await runtime.Chapters.CreateChapterAsync(new(first.Id, "雨"), CancellationToken.None);
        const string outline = "outlines/001.md";
        await runtime.Chapters.SaveContentAsync(new(first.Id, outline, "原细纲"), CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        await state.ReloadNovelsAsync();
        await state.SelectNovelAsync(first.Id);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title, initialViewMode: "outline");
        var id = state.ActiveTab!.Id;
        Assert.Equal("原细纲", state.ActiveTab.OutlineContent);
        state.UpdateTab(id, t => t with { Content = "我的正文", IsDirty = true, OutlineContent = "我的细纲", IsOutlineDirty = true });
        await runtime.Chapters.SaveContentAsync(new(first.Id, chapter.FilePath, "外部正文"), CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(new(first.Id, outline, "外部细纲"), CancellationToken.None);
        await state.OpenFileTabAsync(other.FilePath, other.Title);
        var otherId = state.ActiveTab!.Id;
        state.UpdateTab(otherId, t => t with { Content = "雨里", IsDirty = true });
        state.ActivePanelCell.Value = "novels";
        await state.SelectNovelAsync(second.Id);
        Assert.Equal(first.Id, state.ActiveNovelIdCell.Peek());
        Assert.Equal("chapters", state.ActivePanelCell.Peek());
        Assert.Equal(id, state.ActiveTab!.Id);
        Assert.Equal("外部正文", state.ActiveTab.CurrentConflict);
        Assert.Equal("外部细纲", state.ActiveTab.OutlineConflict);
        Assert.Equal("雨里", await runtime.Chapters.GetContentAsync(first.Id, other.FilePath, CancellationToken.None));

        state.ResolveConflict(state.ActiveTab, keepMine: false);
        Assert.Equal("外部正文", state.ActiveTab.Content);
        Assert.False(await state.FlushDraftsAsync());
        Assert.Equal("outline", state.ActiveTab.ViewMode);
        // 查看差异后若磁盘又被修改，第一次确认只对看过的版本有效。
        await runtime.Chapters.SaveContentAsync(new(first.Id, outline, "第二次修改"), CancellationToken.None);
        state.ResolveConflict(state.ActiveTab, keepMine: true);
        Assert.False(await state.FlushDraftsAsync());
        Assert.Equal("第二次修改", state.ActiveTab.CurrentConflict);
        Assert.Equal("我的细纲", state.ActiveTab.OutlineContent);
        Assert.Equal("第二次修改", await runtime.Chapters.GetContentAsync(first.Id, outline, CancellationToken.None));
        state.ResolveConflict(state.ActiveTab, keepMine: true);
        await Task.WhenAll(state.SaveDraftAsync(first.Id, id, true), state.FlushDraftsAsync());
        Assert.False(state.HasDrafts);
        Assert.Null(state.ActiveTab.CurrentConflict);
        state.ChatDraftCell.Value = "不要带到下一本";
        state.UpdateTab(otherId, t => t with { Content = "切换前输入", IsDirty = true });
        await state.SelectNovelAsync(second.Id);
        Assert.Equal(second.Id, state.ActiveNovelIdCell.Peek());
        Assert.Empty(state.EditorTabsCell.Peek());
        Assert.Empty(state.ChatDraftCell.Peek());
        Assert.Equal("我的细纲", await runtime.Chapters.GetContentAsync(first.Id, outline, CancellationToken.None));
        Assert.Equal("外部正文", await runtime.Chapters.GetContentAsync(first.Id, chapter.FilePath, CancellationToken.None));
        Assert.Equal("切换前输入", await runtime.Chapters.GetContentAsync(first.Id, other.FilePath, CancellationToken.None));
    }

    [Fact]
    public async Task FailedSaveKeepsDraftUntilDiscardIsConfirmed()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var book = await runtime.Novels.CreateNovelAsync(new("潮汐", "", ""), default);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(book.Id, "旧船票"), default);
        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(false);
        await state.OpenFileTabAsync(chapter.FilePath, chapter.Title);
        await runtime.Chapters.DeleteChapterAsync(new(book.Id, chapter.Id), default);
        state.UpdateTab(state.ActiveTab!.Id, t => t with { Content = "待恢复", IsDirty = true });
        Assert.False(await state.FlushDraftsAsync());
        Assert.Contains("章节", state.ActiveTab.CurrentError);
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        void Click(string label)
        {
            var target = Descendants(host.Root.RootElement!).First(e => e.TextContent == label && !e.Children.Any());
            host.Root.Input.DispatchClick(target);
            host.RunFrame();
        }
        using var error = host.CaptureSnapshot(1f);
        SaveSnapshot(error!, "save-error");
        Click("放弃本页修改");
        Assert.NotNull(state.ConfirmRequestCell.Peek());
        Click("取消");
        Assert.Equal("待恢复", state.ActiveTab!.Content);
        Assert.True(state.HasDrafts);
        Click("放弃本页修改");
        Click("放弃并关闭");
        Assert.False(state.HasDrafts);
        Assert.Empty(state.EditorTabsCell.Peek());
        Assert.Empty(await runtime.Chapters.GetChaptersAsync(book.Id, default));
    }

    [Fact]
    public async Task RemovingActiveNovelClearsOldTabsNavigationAndUndoEvenWithMatchingPaths()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var first = await runtime.Novels.CreateNovelAsync(new("雾", "", ""), CancellationToken.None);
        var second = await runtime.Novels.CreateNovelAsync(new("海", "", ""), CancellationToken.None);
        var a = await runtime.Chapters.CreateChapterAsync(new(first.Id, "雾"), CancellationToken.None);
        var b = await runtime.Chapters.CreateChapterAsync(new(second.Id, "海"), CancellationToken.None);
        Assert.Equal(a.FilePath, b.FilePath);
        await runtime.Chapters.SaveContentAsync(new(first.Id, a.FilePath, "雾里"), CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(new(second.Id, b.FilePath, "海上"), CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        await state.ReloadNovelsAsync();
        await state.SelectNovelAsync(first.Id);
        await state.OpenFileTabAsync(a.FilePath, a.Title);
        state.UndoDeletedChapterCell.Value = new(first.Id, 2, "船票", "正文", "细纲");
        state.NavigateToEntity("characters", 42);
        state.PendingHighlightCell.Value = new(a.FilePath, 0, 1);
        state.ActiveReferenceAnchorIdCell.Value = 7;
        await state.ReloadNovelsAsync();
        Assert.Equal("雾里", state.ActiveTab!.Content);
        await runtime.Novels.DeleteNovelAsync(first.Id, CancellationToken.None);
        await state.ReloadNovelsAsync();
        Assert.Equal(second.Id, state.ActiveNovelIdCell.Peek());
        Assert.Empty(state.EditorTabsCell.Peek());
        Assert.Empty(state.ActiveContentCell.Peek());
        Assert.Null(state.ActiveTabIdCell.Peek());
        Assert.Null(state.UndoDeletedChapterCell.Peek());
        Assert.Null(state.NavigationIntentCell.Peek());
        Assert.Null(state.PendingHighlightCell.Peek());
        Assert.Null(state.ActiveReferenceAnchorIdCell.Peek());
        Assert.Equal(0, state.CharacterFocusIdCell.Peek());
        await state.OpenFileTabAsync(b.FilePath, b.Title);
        Assert.Equal("海上", state.ActiveTab!.Content);
        await runtime.Novels.DeleteNovelAsync(second.Id, CancellationToken.None);
        await state.ReloadNovelsAsync();
        Assert.Empty(state.EditorTabsCell.Peek());
        Assert.Equal("novels", state.ActivePanelCell.Peek());
    }

    [Theory]
    [InlineData("# 第四章 雨落码头\r\n\r\n正文", "# 第四章 雨落码头\r\n\r\n")]
    [InlineData("# 雨落码头\n正文", "# 雨落码头\n")]
    [InlineData("# 另一段独立的文字\n正文", "")]
    [InlineData("# 雨落码头", "")]
    [InlineData("　　海风吹过。\n\n正文", "")]
    public void OnlyMatchingChapterHeadingsAreFolded(string text, string expected)
    {
        Assert.Equal(expected, Manuscript.HeadingPrefix(text, "第4章 雨落码头", 4));
    }

    [Fact]
    public async Task ThemesRememberBothModes()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        var state = HeadlessAppState.Create(runtime);
        state.SetTheme(NovelistTheme.Find("mist", false));
        state.SetTextSize(22);
        state.SetTheme(NovelistTheme.Find("iris", true));

        var restored = HeadlessAppState.Create(runtime);
        Assert.Equal(22, restored.TextSizeCell.Peek());
        Assert.Equal("iris", restored.PaletteCell.Peek().Id);
        restored.ToggleTheme();
        Assert.Equal("mist", restored.PaletteCell.Peek().Id);
        restored.ToggleTheme();
        Assert.Equal("iris", restored.PaletteCell.Peek().Id);
        Assert.Equal(6, NovelistTheme.All.DistinctBy(t => t.Id).Count());
    }

    [Fact]
    public async Task GuideAndSettingsLayout()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var state = HeadlessAppState.Create(runtime);
        var settings = new SettingsDialog();
        var container = new Div { Class = "novelist-root", Children = { settings, new HelpDialog() } };
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, container)));
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        var root = host.Root.RootElement!;
        ulong Capture(string name)
        {
            host.RunFrame();
            host.RunFrame();
            using var snapshot = host.CaptureSnapshot(1f);
            Assert.NotNull(snapshot);
            SaveSnapshot(snapshot, name);
            return ComputePixelSampleChecksum(snapshot);
        }

        state.ShowHelpCell.Value = true;
        NovelistTheme.Apply(host.Root, state.PaletteCell.Peek());
        Capture("guide");
        var rows = Descendants(root).Where(e => e.HasClass("help-step") || e.HasClass("help-key")).ToArray();
        Assert.Equal(7, rows.Length);
        for (var i = 1; i < rows.Length; i++)
        {
            var last = rows[i - 1].BoundingRect;
            Assert.True(last.Height > 12 && last.Y + last.Height <= rows[i].BoundingRect.Y);
        }

        var footer = Assert.Single(Descendants(root), e => e.HasClass("help-footer"));
        Assert.True(rows[^1].BoundingRect.Y + rows[^1].BoundingRect.Height < footer.BoundingRect.Y);
        NovelistTheme.Apply(host.Root, true);
        Capture("guide-dark");
        state.ShowHelpCell.Value = false;
        state.ShowSettingsCell.Value = true;
        settings.SelectTab("appearance");
        var previews = new HashSet<ulong>();
        foreach (var palette in NovelistTheme.All)
        {
            state.SetTheme(palette);
            NovelistTheme.Apply(host.Root, palette);
            Assert.True(previews.Add(Capture("theme-" + palette.Id)));
            Assert.Equal(palette.Accent, root.GetStyleOverride("--primary"));
        }
        void AssertSettingsActions(params string[] labels)
        {
            var actions = Descendants(root).Last(e => e.HasClass("settings-footer"));
            var buttons = actions.Children.ToArray();
            Assert.Equal(labels, buttons.Select(e => e.TextContent));
            Assert.Equal(615, actions.BoundingRect.Bottom);
            Assert.Equal(actions.BoundingRect.Right - 20, buttons[^1].BoundingRect.Right);
            for (var i = 0; i < buttons.Length; i++)
            {
                var rect = buttons[i].BoundingRect;
                Assert.Equal(96, rect.Width);
                Assert.Equal(32, rect.Height);
                Assert.Equal(buttons[0].BoundingRect.Top, rect.Top);
                if (i > 0) Assert.Equal(buttons[i - 1].BoundingRect.Right + 8, rect.Left);
            }
        }

        settings.SelectTab("embedding");
        PumpUntil(host, () => Descendants(root).Any(e => e.TextContent?.Contains("sqlite-vec") == true));
        Capture("embedding");
        AssertSettingsActions("设置重排", "测试模型", "保存配置");
        Assert.DoesNotContain(Descendants(root), e => e.TextContent?.Contains("1024 维") == true);
        Assert.Contains(Descendants(root), e => e.TextContent == "在线向量服务");
        Assert.Contains(Descendants(root), e => e.TextContent?.Contains("512 维") == true);
        host.Root.Input.DispatchClick(Descendants(root).First(e => e.TextContent == "在线向量服务"));
        Capture("embedding-online");
        AssertSettingsActions("设置重排", "测试模型", "保存配置");
        Assert.Contains(Descendants(root), e => e.HasClass("novelist-selected") && e.TextContent == "在线向量服务");
        Assert.True(Assert.Single(Descendants(root).OfType<InputElement>(), e => e.Placeholder == "API Key").IsPassword);

        host.Root.Input.DispatchClick(Descendants(root).First(e => e.TextContent == "设置重排"));
        PumpUntil(host, () => Descendants(root).Any(e => e.TextContent == "保存重排"));
        host.Root.Input.DispatchClick(Descendants(root).First(e => e.TextContent == "本地重排"));
        Capture("rerank-local");
        AssertSettingsActions("测试重排", "保存重排");
        Assert.Contains(Descendants(root), e => e.TextContent == "下载模型");
        Assert.Contains(Descendants(root), e => e.TextContent == "候选数");
        Assert.Contains(Descendants(root), e => e.TextContent == "返回数");
        host.Root.Input.DispatchClick(Descendants(root).First(e => e.TextContent == "在线重排"));
        Capture("rerank-online");
        AssertSettingsActions("测试重排", "保存重排");
        Assert.Contains(Descendants(root), e => e.HasClass("novelist-selected") && e.TextContent == "在线重排");
        var fields = Descendants(root).OfType<InputElement>().ToArray();
        var model = fields.Single(e => e.Placeholder == "重排模型 ID").BoundingRect;
        var limits = new[] { "候选数", "返回数", "秒" }
            .Select(hint => fields.Single(e => e.Placeholder == hint).BoundingRect).ToArray();
        Assert.Equal(model.Left, limits[0].Left);
        Assert.Equal(model.Right, limits[2].Right);
        Assert.Equal(limits[1].Left - limits[0].Right, limits[2].Left - limits[1].Right);
        Assert.All(limits, rect =>
        {
            Assert.Equal(limits[0].Top, rect.Top);
            Assert.Equal(model.Height, rect.Height);
            Assert.InRange(Math.Abs(rect.Width - limits[0].Width), 0, 1);
        });
        Assert.Contains(Descendants(root), e => e.TextContent?.Contains("候选正文") == true);
        Assert.True(Assert.Single(Descendants(root).OfType<InputElement>(), e => e.Placeholder == "重排 API Key").IsPassword);
        settings.SelectTab("general");
        Capture("general");
        string[] tabs = ["通用设置", "外观主题", "文本模型", "向量检索", "检索重排"];
        var nav = Descendants(root).Where(e => e.HasClass("text-left") && tabs.Contains(e.TextContent));
        Assert.Equal(tabs, nav.Select(e => e.TextContent));
        Assert.Contains(Descendants(root), e => e.HasClass("text-base") && e.TextContent == "通用设置");
        host.Root.Input.DispatchClick(nav.ElementAt(2));
        PumpUntil(host, () => Descendants(root).Any(e => e.TextContent == "DeepSeek"));
        Capture("text-models");
        Assert.Contains(Descendants(root), e => e.HasClass("text-base") && e.TextContent == "文本模型");
        Assert.Single(Descendants(root), e => e.HasClass("provider-toggle"));
    }

    [Fact]
    public async Task RerankSettingsPersistCandidateAndReturnCountsIndependently()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var state = HeadlessAppState.Create(runtime);
        state.SettingsTabCell.Value = "rerank";
        state.ShowSettingsCell.Value = true;
        var settings = new SettingsDialog();
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, settings)));
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        IEnumerable<Element> Elements() => Descendants(host.Root.RootElement!);
        InputElement Field(string hint) => Elements().OfType<InputElement>().Single(e => e.Placeholder == hint);
        void Fill(string hint, string value)
        {
            var field = Field(hint);
            field.Focus();
            field.SelectAll();
            host.Root.Input.DispatchTextInput(value);
            host.RunFrame();
        }
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Elements().First(e => e.TextContent?.Contains(label) == true && !e.Children.Any()));
            host.RunFrame();
        }

        PumpUntil(host, () => Elements().Any(e => e.TextContent == "保存重排"));
        Click("在线重排");
        Assert.Equal("30", Field("候选数").Value);
        Assert.Equal("5", Field("返回数").Value);
        Fill("https://api.cohere.com/v2/rerank", RerankTests.Online.Endpoint);
        Fill("重排模型 ID", "offline-test");
        Fill("候选数", "17");
        Fill("返回数", "9");
        Click("同意将所有作品");
        Click("保存重排");
        PumpUntil(host, () => File.Exists(Path.Combine(options.ConfigDirectory, "rerank.enc")) &&
            Elements().Any(e => e.TextContent == "保存重排"));
        settings.SelectTab("general");
        host.RunFrame();
        settings.SelectTab("rerank");
        PumpUntil(host, () => Elements().OfType<InputElement>().Any(e => e.Placeholder == "候选数"));
        Assert.Equal("17", Field("候选数").Value);
        Assert.Equal("9", Field("返回数").Value);
        Assert.Equal("10", Field("秒").Value);
    }

    [Fact]
    public async Task TextModelsCanEditAndDisableACustomProvider()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var state = HeadlessAppState.Create(runtime);
        state.SettingsTabCell.Value = "llm";
        state.ShowSettingsCell.Value = true;
        using var builder = CreateHeadlessBuilder(960, 640);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new SettingsDialog())));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        var root = host.Root.RootElement!;
        IEnumerable<Element> Elements() => Descendants(root);
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Elements().First(e => e.TextContent == label && !e.Children.Any()));
            host.RunFrame();
        }
        InputElement Input(string hint) => Elements().OfType<InputElement>().FirstOrDefault(e => e.Placeholder == hint)
            ?? throw new InvalidOperationException(string.Join(" | ", Elements().OfType<InputElement>().Select(e => e.Placeholder)));
        void Fill(string hint, string value)
        {
            var input = Input(hint);
            input.Focus();
            input.SelectAll();
            host.Root.Input.DispatchTextInput(value);
            host.RunFrame();
        }
        void Capture(string name)
        {
            host.RunFrame();
            using var frame = host.CaptureSnapshot(1f);
            Assert.NotNull(frame);
            SaveSnapshot(frame, name);
        }

        PumpUntil(host, () => Elements().Any(e => e.TextContent == "DeepSeek"));
        Fill("https://api.example.com/v1", "https://gateway.invalid:9443/proxy/v1");
        Assert.Contains(Elements(), e => e.TextContent == "https://gateway.invalid:9443/proxy/v1/chat/completions");
        Click("添加供应商");
        Capture("model-add");
        Fill("供应商名称", "写作服务");
        Click("完成");
        Fill("https://api.example.com/v1", "https://writer.invalid/v1");
        Fill("输入 API Key", "offline-key");
        Assert.True(Input("输入 API Key").IsPassword);
        Click("显示");
        Assert.False(Input("输入 API Key").IsPassword);
        Click("隐藏");
        Click("Chat Completions (/chat/completions)");
        Capture("model-formats");
        Assert.Contains(Elements(), e => e.TextContent == "Google Interactions (/interactions)");
        Assert.Contains(Elements(), e => e.TextContent == "Anthropic Messages (/messages)");
        Assert.Contains(Elements(), e => e.TextContent?.StartsWith("Google generateContent") == true);
        Click("Responses (/responses)");
        Assert.Contains(Elements(), e => e.TextContent == "https://writer.invalid/v1/responses");
        Click("＋ 添加模型");
        Capture("model-editor");
        Fill("填写供应商提供的模型 ID", "story/author");
        Fill("留空使用模型 ID", "作者模型");
        Click("展开高级配置");
        Capture("model-advanced");
        Assert.Contains(Elements(), e => e.TextContent == "检测工具");
        Assert.Contains(Elements(), e => e.TextContent == "最多请求两次，可能计费，不读取书稿");
        Click("保存模型");
        Capture("model-custom");
        Click("保存配置");
        PumpUntil(host, () => state.LlmModelsVersionCell.Value == 1);
        state.ShowSettingsCell.Value = false;
        host.RunFrame();
        state.ShowSettingsCell.Value = true;
        PumpUntil(host, () => Elements().Any(e => e.TextContent == "作者模型"));
        Assert.True(Input("输入 API Key").IsPassword);
        var toggle = Elements().Last(e => e.HasClass("provider-toggle"));
        host.Root.Input.DispatchClick(toggle);
        host.RunFrame();
        Assert.Contains(Elements(), e => e.TextContent == "已停用");
        Click("保存配置");
        PumpUntil(host, () => state.LlmModelsVersionCell.Value == 2);
        Assert.Empty(await runtime.Llm.GetModelsAsync(default));
        var config = await runtime.Llm.GetConfigAsync(default);
        Assert.Equal("https://gateway.invalid:9443/proxy/v1", Assert.Single(config.Providers, p => p.Source == "builtin").BaseUrl);
        var custom = Assert.Single(config.Providers, p => p.Source == "custom");
        Assert.False(custom.Enabled);
        Assert.Equal("写作服务", custom.Name);
        Assert.Equal("https://writer.invalid/v1", custom.BaseUrl);
        Assert.Equal("responses", custom.EndpointType);
        Assert.Equal("offline-key", custom.ApiKey);
        Assert.Equal("story/author", Assert.Single(custom.CustomModels).Id);
        Assert.False(Assert.Single(custom.CustomModels).SupportsTools);
    }

    [Fact]
    public async Task ChooseModelAndIndexBookWithoutOpeningChat()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        var client = new ChapterClient();
        await using var runtime = DesktopAppRuntime.Create(options, completion: client);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        await runtime.Embedding.SaveConfigAsync(new("", "", "", "", null, ""), default);
        await runtime.Settings.SetReasoningEffortAsync("high", default);
        var source = Path.Combine(_root, "book.txt");
        await File.WriteAllTextAsync(source, "第一章 渡口\n一艘木船靠岸了。\n第二章 回声\n渡口的夜色深了。");
        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new(0, "渡口来信", "林间", source, "text", "user_provided"), default);
        var second = Path.Combine(_root, "second.txt");
        await File.WriteAllTextAsync(second, "第一章 月色\n天色将明。");
        var other = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new(0, "月色", null, second, "text", "user_provided"), default);
        var request = new ReferenceChapterIndexRequest(0, anchor.AnchorId, Guid.NewGuid(),
            ReferenceChapterSplitModes.Agent, anchor.SourceFileHash);
        var error = await Assert.ThrowsAsync<ReferenceMaterializationException>(() =>
            runtime.ChapterIndex.AnalyzeBookAsync(request, default).AsTask());
        Assert.Equal(ReferenceMaterializationErrorCodes.LlmNotConfigured, error.ErrorCode);
        Assert.Empty(client.Calls);

        var provider = new ProviderViewPayload("offline", "离线测试", "https://offline.invalid/v1",
            "chat_completions", "", "offline", "", "", 0, "custom", [],
            [new("chat", "基础对话", 32000, 4096, false, [], false),
             new("studio/writer", "写作模型", 32000, 4096, false, [], false)]);
        await runtime.Llm.SaveConfigAsync(new([provider]), default);
        var state = HeadlessAppState.Create(runtime);
        state.ReferenceAnchorsCell.Value = [anchor];
        state.ActiveReferenceAnchorIdCell.Value = anchor.AnchorId;
        state.ActivePanelCell.Value = "reference";
        state.ViewModeCell.Value = RootViewMode.Workspace;
        using var builder = CreateHeadlessBuilder(1200, 760);
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, new NovelistRootView())));
        // 拆章和画像在后台完成，和桌面端一样由 UI 线程一次应用回调中的状态变化。
        state.AttachHost(new Window(), host);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);
        host.RunFrame();
        var root = host.Root.RootElement!;
        IEnumerable<Element> Text(string label) => Descendants(root).Where(e => e.TextContent == label);
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Text(label).First());
            host.RunFrame();
        }
        void Capture(string name)
        {
            host.RunFrame();
            using var frame = host.CaptureSnapshot(1f);
            Assert.NotNull(frame);
            SaveSnapshot(frame, name);
        }

        PumpUntil(host, () => !state.Models.Busy);
        Assert.Null(state.Models.Current);
        Click("制作");
        Capture("model-empty");
        Click("选择模型");
        Capture("model-picker");
        Click("写作模型");
        PumpUntil(host, () => !state.Models.OpenCell.Value && !state.Models.Busy);
        Assert.Equal("offline/studio/writer", state.Models.Current?.Key);
        Assert.Empty(client.Calls);
        Click("全书拆章");
        PumpUntil(host, () => Descendants(root).Any(e => e.TextContent?.Contains("章节切分方案：2 章") == true));
        Capture("model-preview");
        var call = Assert.Single(client.Calls);
        Assert.Equal(("offline", "studio/writer", "high"), (call.ProviderName, call.ModelId, call.ReasoningEffort));
        Assert.Empty(Text("全书拆章"));
        Assert.Empty(Text("确认并提取素材"));
        Click("分开制作");
        Assert.Single(Text("确认并建立画像"), e => e.HasClass("inline-flex"));
        Assert.Single(Text("确认并提取素材"), e => e.HasClass("inline-flex"));
        Click("调整拆章");
        Assert.Single(Text("外部 agy…"), e => e.HasClass("inline-flex"));
        Click("收起拆章");
        Assert.Single(client.Calls);
        Click("一键制作");
        PumpUntil(host, () => Text("提取素材").Any() && Text("人物变化").Any() && !Text("停止制作").Any());
        Assert.DoesNotContain(client.Calls, r => r.Messages.Last().Content == "materialization health check");
        Assert.NotEmpty(Text("请先配置向量模型，保存后点「提取素材」。"));
        Assert.Empty(Text("语料操作失败"));
        Assert.Empty(Text("一键制作"));
        Assert.Empty(Text("逐句分析…"));
        Capture("corpus-profile");
        Click("向量设置");
        Assert.True(state.ShowSettingsCell.Value);
        Assert.Equal("embedding", state.SettingsTabCell.Value);
        state.ShowSettingsCell.Value = false;
        host.RunFrame();
        Click("浏览");
        PumpUntil(host, () => Text("返回制作").Any());
        var search = Descendants(root).OfType<InputElement>().Single(e => e.Placeholder?.Contains("回车检索素材") == true);
        search.Focus();
        host.Root.Input.DispatchTextInput("陌生的地名");
        host.RunFrame();
        host.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Enter, default, false, 0, TimeSpan.Zero), "Enter");
        PumpUntil(host, () => Text("没有匹配的素材，清空关键词后重新检索。").Any());
        Click("返回制作");
        PumpUntil(host, () => Text("人物变化").Any());
        Click("制作作者包");
        PumpUntil(host, () => Text("已选").Any());
        Assert.Equal("渡口来信", Descendants(root).OfType<InputElement>().Single(e => e.Placeholder == "作者包名称").Value);
        Assert.Single(Text("已选"), e => e.HasClass("inline-flex"));
        Click("总览");
        Click("月色");
        Assert.Equal(other.AnchorId, state.ActiveReferenceAnchorIdCell.Value);
        PumpUntil(host, () => Text("全书拆章").Any());
        Assert.Empty(Text("人物变化"));
        Assert.Empty(Text("提取素材"));
        Assert.Single(Text("全书拆章"), e => e.HasClass("inline-flex"));

        // 配置更新时重新读取已保存选择。移除所选模型后不能静默改用列表首项。
        async Task ChangeModelsAsync(LlmConfigViewPayload config)
        {
            // 持续在创建 host 的线程上处理消息，等写入结束再触发桌面端的配置刷新。
            var saved = runtime.Llm.SaveConfigAsync(config, default).AsTask();
            PumpUntil(host, () => saved.IsCompleted);
            await saved;
            state.NotifyLlmModelsChanged();
            PumpUntil(host, () => !state.Models.Busy);
        }

        state.NotifyLlmModelsChanged();
        PumpUntil(host, () => !state.Models.Busy);
        Assert.Equal("offline/studio/writer", state.Models.Current?.Key);
        await ChangeModelsAsync(new([provider with { CustomModels = [provider.CustomModels[0]] }]));
        Assert.Null(state.Models.Current);
        Assert.Equal("选择模型", state.Models.Label);
        await ChangeModelsAsync(new([]));
        Assert.Equal("配置模型", state.Models.Label);
        state.Models.Open();
        Assert.True(state.ShowSettingsCell.Value);
        Assert.Equal("llm", state.SettingsTabCell.Value);
    }

    private sealed class ChapterClient : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Calls { get; } = [];
        private int _chapter;

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls.Add(request);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Messages.Last().Content == "materialization health check")
            {
                yield return new(ChatCompletionStreamEventKind.Content, """{"ok":true}""");
                yield break;
            }
            if (request.Tools?.Any(t => t.Name == "submit_story_notes") == true)
            {
                var quote = ++_chapter == 1 ? "一艘木船靠岸了。" : "渡口的夜色深了。";
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("story", "submit_story_notes", $$$"""
                    {"notes":{"characters":[],"events":[{"cause":"","action":"观察","consequence":"","quote":"{{{quote}}}","priorEventStart":-1}],"craft":[]}}
                    """));
                yield break;
            }
            if (request.Tools?.Any(t => t.Name == "submit_story_review") == true)
            {
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("review", "submit_story_review",
                    """{"verdicts":[{"id":"e0","status":"supported"}]}"""));
                yield break;
            }
            yield return new(ChatCompletionStreamEventKind.ToolCall,
                ToolCall: new("submit", "submit_headings", """{"lines":[1,3]}"""));
        }

        public ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    internal static IEnumerable<Element> Descendants(Element element)
    {
        foreach (var child in element.Children)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    internal static void PumpUntil(UIHost host, Func<bool> ready)
    {
        var dispatcher = host.Dispatcher!;
        var drain = dispatcher.GetType().GetMethod("Drain")!.CreateDelegate<Action>(dispatcher);
        var wait = dispatcher.GetType().GetMethod("WaitForWork")!.CreateDelegate<Action<TimeSpan>>(dispatcher);
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            wait(TimeSpan.FromMilliseconds(10));
            drain();
            host.RunFrame();
        }
        Assert.True(ready(), "等待工作区异步数据超时");
    }

    private static void SaveSnapshot(AwAUI.Graphics.Bitmap snapshot, string name)
    {
        var directory = Environment.GetEnvironmentVariable("NOVELIST_SNAPSHOT_DIR");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, name + ".rgba"), snapshot.ToRgbaUnpremultiplied());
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

    private static AwAppBuilder CreateHeadlessBuilder(int width, int height)
    {
        var platform = new HeadlessPlatform();
        return AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions
            {
                Title = "Novelist Headless Test",
                Size = new Size(width, height)
            });
    }

    private static bool HasNonUniformPixels(AwAUI.Graphics.Bitmap bitmap)
    {
        var pixels = bitmap.ToRgbaUnpremultiplied();
        if (pixels.Length < 8)
        {
            return false;
        }

        var r0 = pixels[0];
        var g0 = pixels[1];
        var b0 = pixels[2];
        var a0 = pixels[3];
        for (var i = 4; i + 3 < pixels.Length; i += 64)
        {
            if (pixels[i] != r0 || pixels[i + 1] != g0 || pixels[i + 2] != b0 || pixels[i + 3] != a0)
            {
                return true;
            }
        }

        return false;
    }

    private static ulong ComputePixelSampleChecksum(AwAUI.Graphics.Bitmap bitmap)
    {
        var pixels = bitmap.ToRgbaUnpremultiplied();
        ulong hash = 14695981039346656037UL;
        for (var i = 0; i < pixels.Length; i += 97)
        {
            hash ^= pixels[i];
            hash *= 1099511628211UL;
        }

        return hash;
    }
}
