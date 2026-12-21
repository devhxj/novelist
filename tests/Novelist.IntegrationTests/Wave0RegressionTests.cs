using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.App.UI.Components.Novel;
using Novelist.App.UI.Components.Settings;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.Contracts.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>
/// Wave 0 (W0-01 ~ W0-09) 端到端回归测试：
/// 覆盖模型键解析、AppSignal 响应式订阅、.txt 参考书导入、读者认知枚举、故事弧枚举、用户级技能路径与安全切换作品。
/// </summary>
[Collection("AwAUI desktop")]
public sealed class Wave0RegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-wave0-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AppSignalNotifiesSubscribersImmediatelyAndStopsAfterDispose()
    {
        var signal = new AppSignal<int>(0);
        var observed = new List<int>();

        using (signal.Subscribe(v => observed.Add(v), fireImmediately: true))
        {
            signal.Value = 1;
            signal.Value = 1; // 相同值不重复触发
            signal.Value = 2;
        }

        signal.Value = 3; // 已退订不再接收

        Assert.Equal([0, 1, 2], observed);
    }

    [Fact]
    public async Task Wave0ContractsSucceedEndToEndAgainstRealDomainServices()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        // W0-01 / W0-02: 配置含中文展示名的服务商并验证 GetModelsAsync + LlmModelKey.Split
        var llmConfig = await runtime.Llm.GetConfigAsync(CancellationToken.None);
        Assert.Equal("deepseek", Assert.Single(llmConfig.Providers).Key);
        var updatedProviders = llmConfig.Providers.Append(new ProviderViewPayload(
            "zhipu", "智谱", "https://offline.invalid/v1", "chat", "", "test-zhipu-key", "", "", 0.7, "custom", [],
            [new("glm", "测试模型", 32000, 4096, false, [], false)])).ToList();
        await runtime.Llm.SaveConfigAsync(new LlmConfigViewPayload(updatedProviders), CancellationToken.None);

        var models = await runtime.Llm.GetModelsAsync(CancellationToken.None);
        var zhipuModel = Assert.Single(models.Where(m => m.Key.StartsWith("zhipu/", StringComparison.Ordinal)).Take(1));
        var (providerKey, modelId) = LlmModelKey.Split(zhipuModel);
        Assert.Equal("智谱", zhipuModel.ProviderName);
        Assert.Equal("zhipu", providerKey);
        Assert.False(string.IsNullOrWhiteSpace(modelId));
        Assert.DoesNotContain("/", modelId);

        // W0-08: 正常建书与回退标题建章
        var novelA = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("测试书A", "简介", "悬疑"), CancellationToken.None);
        var novelB = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("测试书B", "简介", "悬疑"), CancellationToken.None);
        var chapterA = await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novelA.Id, "第1章"), CancellationToken.None);
        Assert.Equal(1, chapterA.ChapterNumber);

        // W0-04: .txt 参考书通过 ReferenceSourceKinds.FromFilePath("*.txt") -> "text" 正常登记
        var txtPath = Path.Combine(_root, "sample-ref.txt");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(txtPath, "第一章 雨夜\n\n灯火在积水中碎成细片。\n");
        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new CreateReferenceAnchorPayload(
                novelA.Id,
                "雨夜参考",
                null,
                txtPath,
                ReferenceSourceKinds.FromFilePath(txtPath),
                "user_provided"),
            CancellationToken.None);
        Assert.Equal(ReferenceSourceKinds.Text, anchor.SourceKind);

        // W0-05: 读者认知三类合法枚举 + PlantedChapter >= 1 全部成功创建
        var known = await runtime.Planning.CreateReaderPerspectiveAsync(
            novelA.Id,
            new CreateReaderPerspectivePayload(ReaderPerspectiveTypes.Known, "读者已知主角丢了钥匙", 1),
            CancellationToken.None);
        var suspense = await runtime.Planning.CreateReaderPerspectiveAsync(
            novelA.Id,
            new CreateReaderPerspectivePayload(ReaderPerspectiveTypes.Suspense, "门外脚步声是谁", 1),
            CancellationToken.None);
        var misconception = await runtime.Planning.CreateReaderPerspectiveAsync(
            novelA.Id,
            new CreateReaderPerspectivePayload(ReaderPerspectiveTypes.Misconception, "读者以为船长已死", 1, "船长藏在旧灯塔"),
            CancellationToken.None);
        Assert.Equal(ReaderPerspectiveTypes.Known, known.Type);
        Assert.Equal(ReaderPerspectiveTypes.Suspense, suspense.Type);
        Assert.Equal(ReaderPerspectiveTypes.Misconception, misconception.Type);

        // W0-06: 故事弧四类合法枚举全部成功创建
        foreach (var arcType in StoryArcTypes.All)
        {
            var created = await runtime.Planning.CreateStoryArcAsync(
                novelA.Id,
                new CreateStoryArcPayload($"弧线-{arcType}", arcType, "描述", 3),
                CancellationToken.None);
            Assert.Equal(arcType, created.ArcType);
        }

        // W0-07: 用户级技能路径 ~/.novelist/skills/{name}.md 读写不抛 InvalidContentPathException
        var userSkillPath = SkillPathConventions.BuildPath("user", "wave0-test-skill");
        const string skillBody = "---\nname: wave0-test-skill\ndescription: test\nmode: manual\n---\n\n# 规则\n保持克制。\n";
        await runtime.Chapters.SaveContentAsync(new SaveContentPayload(novelA.Id, userSkillPath, skillBody), CancellationToken.None);
        var loadedSkill = await runtime.Chapters.GetContentAsync(novelA.Id, userSkillPath, CancellationToken.None);
        Assert.Contains("保持克制", loadedSkill);

        // W0-09: 验证 AppState 切换小说后触发 ActiveNovelIdCell 订阅且目标小说独立无串写
        var state = HeadlessAppState.Create(runtime);
        var switchedIds = new List<long>();
        using var sub = state.ActiveNovelIdCell.Subscribe(id => switchedIds.Add(id));
        await state.SelectNovelAsync(novelA.Id);
        await state.SelectNovelAsync(novelB.Id);
        Assert.Equal([novelA.Id, novelB.Id], switchedIds);
        var novelBChapters = await runtime.Chapters.GetChaptersAsync(novelB.Id, CancellationToken.None);
        Assert.Empty(novelBChapters);
    }

    [Fact]
    public async Task SettingsAndNovelDialogsReactToSignalChangesWithoutParentRerender()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novel = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("信号联动测试书", "原简介", "科幻"), CancellationToken.None);

        var state = HeadlessAppState.Create(runtime);
        var settingsDialog = new SettingsDialog();
        var novelDialogs = new NovelDialogs();

        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "Wave0 Dialog Signal Test", Size = new Size(1024, 720) });

        var container = new Div
        {
            Children = { settingsDialog, novelDialogs }
        };
        var root = Context.Provide(runtime, Context.Provide(state, container));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        // 首次渲染：弹窗均关闭
        host.RunFrame();

        // 直接写信号打开设置页与编辑作品弹窗（父容器不重渲染）
        var llmVersionNotifications = 0;
        using var llmSub = state.LlmModelsVersionCell.Subscribe(_ => llmVersionNotifications++);
        state.ShowSettingsCell.Value = true;
        state.EditingNovelCell.Value = novel;
        state.NotifyLlmModelsChanged();

        // 在同一 UI 拥有线程上短等待后台 LoadSettingsAsync 完成并把结果投递回 Dispatcher，再跑一帧验证
        Thread.Sleep(150);
        host.RunFrame();

        using var snapshot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(snapshot);
        Assert.Equal(1, llmVersionNotifications);
    }

    public void Dispose()
    {
        CleanupTempDirectory(_root);
    }

    private static void CleanupTempDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(path, recursive: true);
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
