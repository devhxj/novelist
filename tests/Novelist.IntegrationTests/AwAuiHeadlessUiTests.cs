using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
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
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "第一章 雨落码头"),
            CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "# 第一章 雨落码头\n\n雨丝在灯塔下织成细密的帘幕。"),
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
        var root = Context.Provide(runtime, Context.Provide(state, new WorkspaceView()));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        // 1. 浅色正文编辑与聊天双栏
        host.RunFrame();
        using var lightShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(lightShot);
        var lightChecksum = ComputePixelSampleChecksum(lightShot);
        Assert.True(HasNonUniformPixels(lightShot));

        // 2. 切换深色主题，验证整棵视觉树真实重绘变色
        NovelistTheme.Apply(host.Root, isDark: true);
        state.IsDarkCell.Value = true;
        host.RunFrame();
        using var darkShot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(darkShot);
        var darkChecksum = ComputePixelSampleChecksum(darkShot);
        Assert.NotEqual(lightChecksum, darkChecksum);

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
            using var frame = host.CaptureSnapshot(1.0f);
            Assert.NotNull(frame);
            Assert.Equal(1366, frame.Width);
            Assert.Equal(860, frame.Height);
            Assert.True(HasNonUniformPixels(frame), $"Panel '{panel}' rendered blank frame.");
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
            .UseDefaultTextEngine()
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
