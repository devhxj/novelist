using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.App.UI.Components.Git;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>
/// Wave 4 (W4-01 ~ W4-06) 端到端打磨与发布回归测试：
/// 覆盖数据目录迁移后 AppState 全局重载、自定义大模型服务商/模型/温度/接口模式持久化、
/// 更新忽略版本同步防覆写、Git >50 次提交分页与头像保存，以及 6 大核心场景 AwAUI.Headless 视觉回归。
/// </summary>
[Collection("AwAUI desktop")]
public sealed class Wave4PolishAndReleaseIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-wave4-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DataDirMigrationReloadsAppStateClosesOldTabsAndSwitchesNovels()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novelA = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("旧目录作品", "迁移前作品", "悬疑"),
            CancellationToken.None);
        var chapterA = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novelA.Id, "第一章 旧稿"),
            CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        await state.EnterWorkspaceAsync(fromInit: false);
        await state.OpenFileTabAsync(chapterA.FilePath, "第1章 旧稿");
        Assert.Single(state.EditorTabsCell.Value);

        var migratedDir = Path.Combine(_root, "data-migrated");
        var migrationResult = await runtime.RunExclusiveAsync(async () =>
            await runtime.Initialization.UpdateDataDirectoryAsync(migratedDir, CancellationToken.None));

        Assert.False(string.IsNullOrWhiteSpace(migrationResult.ManifestPath));
        Assert.True(File.Exists(migrationResult.ManifestPath));
        Assert.True(Directory.Exists(options.DefaultDataDirectory)); // Copy-First: 源目录保留
        var cfgAfterMigration = await runtime.Initialization.GetAppConfigAsync(CancellationToken.None);
        Assert.Equal(Path.GetFullPath(migratedDir), Path.GetFullPath(cfgAfterMigration.DataDir!));

        await state.ReloadAfterDataDirMigrationAsync();

        // 旧标签已关闭，当前作品列表来自新目录
        Assert.Empty(state.EditorTabsCell.Value);
        Assert.Null(state.ActiveTabIdCell.Value);
        Assert.Contains(state.NovelsCell.Value, n => n.Title == "旧目录作品");

        // 在新目录中再建一部作品，再次重载可即时看到
        _ = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("新目录续作", "迁移后新增", "科幻"),
            CancellationToken.None);
        await state.ReloadAfterDataDirMigrationAsync();
        Assert.Equal(2, state.NovelsCell.Value.Count);
        Assert.Contains(state.NovelsCell.Value, n => n.Title == "新目录续作");
    }

    [Fact]
    public async Task LlmCustomProviderCustomModelAndTemperatureEndpointPersistCleanly()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var initial = await runtime.Llm.GetConfigAsync(CancellationToken.None);
        var customModel = new ModelInfoPayload("qwen3-32b", "通义千问 32B", 131072, 8192, true, ["low", "high"], false);
        var customProvider = new ProviderViewPayload(
            Key: "local-vllm",
            Name: "本地 vLLM",
            BaseUrl: "http://127.0.0.1:8000/v1",
            EndpointType: "responses",
            ChatUrl: string.Empty,
            ApiKey: "local-token",
            PlatformUrl: string.Empty,
            HelpText: string.Empty,
            Temperature: 1.15,
            Source: "custom",
            BuiltinModels: Array.Empty<ModelInfoPayload>(),
            CustomModels: [customModel]);

        var updatedList = initial.Providers.Append(customProvider).ToArray();
        await runtime.Llm.SaveConfigAsync(new LlmConfigViewPayload(updatedList), CancellationToken.None);

        var reloaded = await runtime.Llm.GetConfigAsync(CancellationToken.None);
        var saved = Assert.Single(reloaded.Providers, p => p.Key == "local-vllm");
        Assert.Equal("responses", saved.EndpointType);
        Assert.Equal(1.15, saved.Temperature, precision: 2);
        Assert.Single(saved.CustomModels, m => m.Id == "qwen3-32b");

        var available = await runtime.Llm.GetModelsAsync(CancellationToken.None);
        Assert.Contains(available, m => m.Key == "local-vllm/qwen3-32b");

        // 删除自定义服务商后不再存在
        var withoutCustom = reloaded.Providers.Where(p => p.Key != "local-vllm").ToArray();
        await runtime.Llm.SaveConfigAsync(new LlmConfigViewPayload(withoutCustom), CancellationToken.None);
        var afterDelete = await runtime.Llm.GetConfigAsync(CancellationToken.None);
        Assert.DoesNotContain(afterDelete.Providers, p => p.Key == "local-vllm");
    }

    [Fact]
    public async Task UpdateDialogDismissedVersionSyncsAndPreventsOverwrite()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        var syncedDismissed = string.Empty;
        using var sub = state.UpdateDismissedVersionCell.Subscribe(v =>
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                syncedDismissed = v;
            }
        });

        // 模拟 UpdateDialog 忽略新版本 v2.1.0
        await runtime.Phase15Settings.SaveUpdateCheckSettingsAsync(
            new SaveUpdateCheckSettingsPayload(true, "https://example.invalid/releases.json", "2.1.0"),
            CancellationToken.None);
        state.UpdateDismissedVersionCell.Value = "2.1.0";

        Assert.Equal("2.1.0", syncedDismissed);

        // 模拟 SettingsDialog 保存其他更新配置时带着已同步的 DismissedVersion，不覆盖丢失
        await runtime.Phase15Settings.SaveUpdateCheckSettingsAsync(
            new SaveUpdateCheckSettingsPayload(false, "https://example.invalid/v2.json", syncedDismissed),
            CancellationToken.None);

        var persisted = await runtime.Phase15Settings.GetUpdateCheckSettingsAsync(CancellationToken.None);
        Assert.False(persisted.Enabled);
        Assert.Equal("2.1.0", persisted.DismissedVersion);
    }

    [Fact]
    public async Task GitHistoryIgnoresLateDiffAfterSwitchingFilesEvenWhenReaderIgnoresCancellation()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var state = HeadlessAppState.Create(runtime);
        var view = new GitHistoryView();
        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer()
            .UseDefaultTextEngine().UseTableLayout().UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "Git History", Size = new Size(1100, 720) });
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, view)));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);
        host.RunFrame();

        var slow = new TaskCompletionSource<GitFileDiffPayload>();
        CancellationToken firstToken = default;
        var first = view.LoadFileDiffAsync("a.md", (_, token) =>
        {
            firstToken = token;
            return new(slow.Task);
        });
        var latest = new GitFileDiffPayload("", "b.md", null, "modified", "", false, false, "旧稿", "新稿");
        await view.LoadFileDiffAsync("b.md", (_, _) => ValueTask.FromResult(latest));
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Same(latest, view.DisplayedDiff);
        slow.SetResult(latest with { Path = "a.md" });
        await first;
        Assert.Same(latest, view.DisplayedDiff);
        host.RunFrame();
        using var shot = host.CaptureSnapshot(1f);
        Assert.NotNull(shot);
        Assert.Equal(1100, shot.Width);
    }

    [Fact]
    public async Task GitHistoryPaginationOverFiftyCommitsAndAvatarSavePersist()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        // 1. 头像上传落盘验证
        var fakeAvatar = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
        await runtime.Settings.SaveAvatarAsync(fakeAvatar, CancellationToken.None);
        var avatarPath = Path.Combine(options.DefaultDataDirectory, "user", "avatar.jpg");
        Assert.True(File.Exists(avatarPath));
        Assert.Equal(fakeAvatar, await File.ReadAllBytesAsync(avatarPath));

        // 2. Git 超过 50 次提交分页验证
        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("分页历史测试", "验证 >50 次提交分页", "现实"),
            CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "第一章 连续修订"),
            CancellationToken.None);

        for (var i = 1; i <= 52; i++)
        {
            await runtime.Chapters.SaveContentAsync(
                new SaveContentPayload(novel.Id, chapter.FilePath, $"第 {i} 次修订正文内容。"),
                CancellationToken.None);
        }

        var page1 = await runtime.VersionControl.GetCommitSummariesAsync(
            new GetGitCommitsPayload(novel.Id, 1, 50),
            CancellationToken.None);
        Assert.Equal(50, page1.Items.Count);
        Assert.True(page1.Total >= 52, $"Expected >= 52 total commits, got {page1.Total}");

        var page2 = await runtime.VersionControl.GetCommitSummariesAsync(
            new GetGitCommitsPayload(novel.Id, 2, 50),
            CancellationToken.None);
        Assert.NotEmpty(page2.Items);
        var page1Ids = page1.Items.Select(c => c.CommitId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(page2.Items, c => page1Ids.Contains(c.CommitId));
    }

    [Fact]
    public async Task HeadlessCoreScenariosVisualRegressionCoversInitBookshelfWritingCorpusGraphsAndThemes()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("长夜灯塔", "Wave 4 全场景视觉回归作品", "悬疑"),
            CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "第一章 雾中回响"),
            CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "# 第一章 雾中回响\n\n灯塔光束划过海面。"),
            CancellationToken.None);
        var c1 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("顾沉", "守塔人", "沉稳", "航海日志辨识"), CancellationToken.None);
        var c2 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("苏禾", "记者", "敏锐", "速记采访"), CancellationToken.None);
        await runtime.World.UpdateCharacterRelationshipAsync(
            novel.Id, new UpdateCharacterRelationshipPayload(0, c1.Id, c2.Id, "盟友", "共同查明旧船案", null), CancellationToken.None);
        await runtime.Planning.CreateStoryArcAsync(
            novel.Id, new CreateStoryArcPayload("灯塔秘密", StoryArcTypes.Main, "查清失踪货轮", 5), CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        state.NovelsCell.Value = await runtime.Novels.GetNovelsAsync(CancellationToken.None);
        state.ActiveNovelIdCell.Value = novel.Id;
        await state.OpenFileTabAsync(chapter.FilePath, "第1章 雾中回响");
        state.OpenDiffTab(
            chapter.FilePath,
            "第1章 雾中回响",
            "旧正文段落",
            "新润色后的正文段落",
            "diff-tool-wave4",
            "润色第一章开篇");

        using var builder = CreateHeadlessBuilder(1366, 860);
        var root = Context.Provide(runtime, Context.Provide(state, new NovelistRootView()));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        // 1. Init 场景
        state.ViewModeCell.Value = RootViewMode.Init;
        host.RunFrame();
        using (var initShot = host.CaptureSnapshot(1.0f))
        {
            Assert.NotNull(initShot);
            Assert.True(HasNonUniformPixels(initShot));
        }

        // 2. Workspace 各核心场景（书架 / 写作+Diff / 语料 / 角色图谱 / 弧线泳道 / Git / 个人中心）
        state.ViewModeCell.Value = RootViewMode.Workspace;
        foreach (var panel in new[] { "novels", "chapters", "reference", "characters", "arcs", "git", "profile" })
        {
            state.ActivePanelCell.Value = panel;
            host.RunFrame();
            using var snap = host.CaptureSnapshot(1.0f);
            Assert.NotNull(snap);
            Assert.True(HasNonUniformPixels(snap), $"Core scene '{panel}' rendered blank.");
        }

        // 3. 设置弹窗 + 更新弹窗叠加渲染（UpdateDialog z-index 高于 SettingsDialog）
        state.ActivePanelCell.Value = "chapters";
        state.ShowSettingsCell.Value = true;
        host.RunFrame();
        using var settingsOnly = host.CaptureSnapshot(1.0f);
        var settingsHash = ComputeChecksum(settingsOnly!);

        state.UpdateResultCell.Value = new UpdateCheckResultPayload(
            TaskId: "wave4-test-update",
            Status: "update_available",
            CurrentVersion: "1.0.0",
            LatestVersion: "2.0.0",
            ReleaseUrl: "https://example.invalid/releases/2.0.0",
            CheckedAt: DateTimeOffset.UtcNow,
            ErrorCode: null,
            ErrorMessage: null,
            ReleaseName: "Novelist 2.0.0",
            ReleaseNotes: "## 更新日志\n- 支持更稳健的纯 .NET 11 桌面体验");
        state.ShowUpdateDialogCell.Value = true;
        host.RunFrame();
        using var withUpdateOverlay = host.CaptureSnapshot(1.0f);
        Assert.NotEqual(settingsHash, ComputeChecksum(withUpdateOverlay!));

        state.ShowUpdateDialogCell.Value = false;
        state.ShowSettingsCell.Value = false;

        // 4. 明暗主题切换像素校验
        state.IsDarkCell.Value = false;
        NovelistTheme.Apply(host.Root, isDark: false);
        host.RunFrame();
        using var lightShot = host.CaptureSnapshot(1.0f);
        var lightHash = ComputeChecksum(lightShot!);

        state.IsDarkCell.Value = true;
        NovelistTheme.Apply(host.Root, isDark: true);
        host.RunFrame();
        using var darkShot = host.CaptureSnapshot(1.0f);
        Assert.NotEqual(lightHash, ComputeChecksum(darkShot!));
    }

    private AppInitializationOptions CreateOptions()
    {
        Directory.CreateDirectory(_root);
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data"),
            EnableLegacyMigration = false
        };
    }

    private static AwAppBuilder CreateHeadlessBuilder(int width, int height)
    {
        var platform = new HeadlessPlatform();
        Reactive.DefaultDispatcher = platform.Dispatcher;
        return AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions
            {
                Title = "Novelist Wave 4 Headless Regression",
                Size = new Size(width, height)
            });
    }

    private static bool HasNonUniformPixels(AwAUI.Graphics.Bitmap bitmap)
    {
        var pixels = bitmap.ToRgbaUnpremultiplied();
        if (pixels.Length < 16)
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

    private static ulong ComputeChecksum(AwAUI.Graphics.Bitmap bitmap)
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

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 忽略临时目录清理竞争。
        }
    }
}
