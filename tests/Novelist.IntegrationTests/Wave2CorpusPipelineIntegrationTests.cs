using System.Diagnostics;
using System.Reflection;
using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.Agent;
using Novelist.App.Desktop;
using Novelist.App.UI;
using Novelist.App.UI.Components.Reference;
using Novelist.App.UI.Components.Shell;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Diagnostics;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

[Collection("AwAUI desktop")]
public sealed class Wave2CorpusPipelineIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-wave2-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task GlobalCorpusAnchorWorksWithoutActiveNovelAndRestoresSplitProfile()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        // W2-02：无激活小说（novelId = 0）可直接导入全局参考书、预览切分并重新加载切分方案
        var novels = await runtime.Novels.GetNovelsAsync(CancellationToken.None);
        Assert.Empty(novels);

        var sourcePath = CreateSourceFile(
            "global-corpus.txt",
            "第1章 雨夜初遇\n雨声压低了整条街的呼吸，林岚喉咙发紧却没有开口。\n\n第2章 暗门背后\n门缝渗出冷光，她终于推开了那扇旧木门。\n");

        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new CreateReferenceAnchorPayload(
                NovelId: 0,
                Title: "全局雨夜范本",
                Author: null,
                SourcePath: sourcePath,
                SourceKind: ReferenceSourceKinds.FromFilePath(sourcePath),
                LicenseStatus: "user_provided"),
            CancellationToken.None);

        Assert.Equal(ReferenceCorpusVisibilities.Workspace, anchor.Visibility);
        Assert.Equal(0, anchor.NovelId);

        var signed = await runtime.ReferenceAnchors.UpdateAnchorMetadataAsync(
            new(0, anchor.AnchorId, anchor.Title, "林间"), default);
        Assert.Equal("林间", signed.Author);
        Assert.Equal(ReferenceCorpusVisibilities.Workspace, signed.Visibility);
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.ReferenceAnchors.UpdateAnchorMetadataAsync(
            new(0, anchor.AnchorId, anchor.Title, "林间", Visibility: ReferenceCorpusVisibilities.Private), default).AsTask());

        var listed = await runtime.ReferenceAnchors.GetAnchorsAsync(0, CancellationToken.None);
        Assert.Contains(listed, a => a.AnchorId == anchor.AnchorId && a.Title == "全局雨夜范本");

        // W2-04：全书拆章后重新加载已保存的预览
        var preview = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        Assert.Equal(2, preview.ChapterCount);

        var restored = await runtime.ReferenceMaterialization.GetLatestChapterSplitProfileAsync(
            new GetLatestReferenceChapterSplitProfilePayload(0, anchor.AnchorId),
            CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal(preview.SplitProfileId, restored!.SplitProfileId);
        Assert.Equal(2, restored.ChapterCount);

        var totals = await runtime.ReferenceCorpusAnalysis.GetAssetTotalsAsync(
            new GetReferenceCorpusAssetTotalsPayload(0),
            CancellationToken.None);
        Assert.True(totals.ObservationTotal >= 0);
        Assert.True(totals.SpecimenTotal >= 0);
    }

    [Fact]
    public async Task UnifiedL1ToL2PipelineAutoChainsFeatureTechniqueAndJsonlPackage()
    {
        var options = CreateOptions();
        await new FileSystemAppInitializationService(options).InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var settings = new FixedWave2SettingsService();
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("统一管线测试", "", "悬疑"), CancellationToken.None);
        var anchors = new SqliteReferenceAnchorService(options, novels);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var events = new InProcessAppEventBus();

        var progressEvents = new List<ReferenceMaterializationProgressEventPayload>();
        using var progressSub = events.Subscribe("corpus:materialization_progress", payload =>
        {
            if (payload is ReferenceMaterializationProgressEventPayload ev)
            {
                lock (progressEvents)
                {
                    progressEvents.Add(ev);
                }
            }
        });

        var sourcePath = CreateSourceFile(
            "unified-book.txt",
            "第1章 雨夜门口\n雨声压低了整条街的呼吸。\n林岚喉咙发紧，指节按在门把上停了半息。\n\n第2章 旧信真相\n桌角那封发黄的旧信被雨气濡湿了边角。\n林岚深吸一口气，终于撕开了火漆封口。\n");
        var anchor = await anchors.RegisterMaterializationSourceAsync(
            new CreateReferenceAnchorPayload(novel.Id, "统一管线范本", null, sourcePath, ReferenceSourceKinds.Text, "user_provided"),
            CancellationToken.None);

        var preflight = new StaticPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("provider-a", "model-a"),
            new ReferenceMaterializationModelIdentityPayload("embedding-provider", "embedding-model", 8)));
        var matService = new SqliteReferenceMaterializationService(
            options,
            resolver,
            modelPreflight: preflight,
            events: events,
            indexAnalyzer: new ChapterIndexFixture(1, 5));

        var profile = await matService.AnalyzeBookAsync(ChapterIndexFixture.Request(anchor), default);
        await matService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(novel.Id, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var queued = await matService.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(novel.Id, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Queued, queued.Status);

        var scheduler = new SqliteReferenceCorpusAnalysisScheduler(resolver, settings);
        var analysisWorkerWoke = false;
        var matWorker = new ReferenceMaterializationWorker(
            resolver,
            new StubQualifier(),
            new StubEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new NoOpSqliteVecProvisioner()),
            workerId: "wave2-mat-worker",
            events: events,
            analysisScheduler: scheduler,
            wakeAnalysisWorker: () => analysisWorkerWoke = true);

        // 1. 执行 L1 材料化：晋升后应自动入队 L2 FeatureAnalysis 并唤醒 AnalysisWorker
        Assert.True(await matWorker.PumpOnceAsync(CancellationToken.None));
        var matStatusAfter = await matService.GetMaterializationStatusAsync(
            new GetReferenceMaterializationStatusPayload(novel.Id, anchor.AnchorId, queued.RunId),
            CancellationToken.None);
        Assert.NotNull(matStatusAfter);
        Assert.True(
            matStatusAfter!.Status == ReferenceMaterializationRunStates.Completed,
            $"Expected completed, got {matStatusAfter.Status}: [{matStatusAfter.LastErrorCode}] {matStatusAfter.LastErrorMessage}");
        Assert.True(analysisWorkerWoke, "L1 promotion must wake the L2 analysis worker.");

        var activeL1 = await matService.ListActiveMaterialsAsync(
            new ListActiveReferenceMaterializationMaterialsPayload(novel.Id, anchor.AnchorId, 1, 20),
            CancellationToken.None);
        Assert.NotEmpty(activeL1.Items);

        // 2. 执行 L2 FeatureAnalysis -> 自动衔接 L2 TechniqueSpecimen
        var vectorMaintenanceWoke = false;
        var analysisWorker = new ReferenceCorpusAnalysisWorker(
            resolver,
            new FakeFeatureAnalyzer(),
            new FakeTechniqueAnalyzer(),
            workerId: "wave2-l2-worker",
            analysisScheduler: scheduler,
            events: events,
            wakeVectorMaintenance: () => vectorMaintenanceWoke = true);

        Assert.True(await analysisWorker.PumpOnceAsync(CancellationToken.None)); // FeatureAnalysis -> auto-enqueues TechniqueSpecimen
        Assert.True(await analysisWorker.PumpOnceAsync(CancellationToken.None)); // TechniqueSpecimen -> wakes vector maintenance
        Assert.True(vectorMaintenanceWoke, "L2 technique completion must wake technique vector maintenance.");

        // 3. 验证总览总数非 0、事件完整、语料包 JSONL 导出非空且可幂等重导
        var exportPath = Path.Combine(_root, "unified-export.jsonl");
        var analysisService = new SqliteReferenceCorpusAnalysisService(
            options,
            settings,
            packageFilePicker: new FixedPackagePicker(exportPath));

        var totals = await analysisService.GetAssetTotalsAsync(
            new GetReferenceCorpusAssetTotalsPayload(novel.Id),
            CancellationToken.None);
        Assert.True(totals.ObservationTotal > 0, $"Expected ObservationTotal > 0, got {totals.ObservationTotal}");
        Assert.True(totals.SpecimenTotal > 0, $"Expected SpecimenTotal > 0, got {totals.SpecimenTotal}");

        var exported = await analysisService.ExportPackageAsync(
            new ExportReferenceCorpusPackagePayload(novel.Id, anchor.AnchorId),
            CancellationToken.None);
        Assert.True(exported.ObservationCount > 0);
        Assert.True(exported.SpecimenCount > 0);
        Assert.True(File.Exists(exportPath));

        var reimported = await analysisService.ImportPackageAsync(
            new ImportReferenceCorpusPackagePayload(novel.Id, anchor.AnchorId),
            CancellationToken.None);
        Assert.True(reimported.SkippedCount >= exported.ObservationCount + exported.SpecimenCount);

        lock (progressEvents)
        {
            Assert.Contains(progressEvents, ev => ev.Stage == "l1_promoted_l2_queued");
            Assert.Contains(progressEvents, ev => ev.Stage == "l2_completed");
        }
    }

    [Fact]
    public async Task EventDrivenMaintenanceLoopWakesImmediatelyAndLogsFailures()
    {
        var calls = 0;
        var secondCallSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failingService = new SignalTrackingCorpusService(callIndex =>
        {
            calls = callIndex;
            if (callIndex == 1)
            {
                throw new InvalidOperationException("simulated maintenance failure");
            }
            if (callIndex >= 2)
            {
                secondCallSignal.TrySetResult();
            }
        });

        var loggedErrors = new List<string>();
        var sink = new CapturingLogSink(loggedErrors);
        AppLog.Use(sink);
        try
        {
            await using var loop = new ReferenceCorpusTechniqueVectorMaintenanceLoop(
                failingService,
                workerId: "wave2-wakeup-worker",
                idleDelay: TimeSpan.FromSeconds(30));

            await loop.StartAsync(CancellationToken.None);
            // 首次失败后进入退避等待，通过 NotifyWorkAvailable() 应毫秒级唤醒而非等待 30 秒
            await Task.Delay(120);
            var sw = Stopwatch.StartNew();
            loop.NotifyWorkAvailable();
            await secondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected immediate wakeup, took {sw.Elapsed}");
            Assert.True(calls >= 2);
            Assert.Contains(loggedErrors, msg => msg.Contains("Technique vector maintenance pump failed", StringComparison.Ordinal));
        }
        finally
        {
            AppLog.Use(null);
        }
    }

    [Fact]
    public void RetiredZombieServicesAreDetachedFromDesktopRuntimeAndAgentTools()
    {
        // W2-06：确认 DesktopAppRuntime 不再挂载退役的僵尸服务属性
        var runtimeType = typeof(DesktopAppRuntime);
        Assert.Null(runtimeType.GetProperty("StyleSamples", BindingFlags.Public | BindingFlags.Instance));
        Assert.Null(runtimeType.GetProperty("StyleSkillExtraction", BindingFlags.Public | BindingFlags.Instance));
        Assert.Null(runtimeType.GetProperty("ReferenceCorpusGovernance", BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(runtimeType.GetProperty("ReferenceCorpusAnalysisScheduler", BindingFlags.Public | BindingFlags.Instance));

        // 确认 NovelistMafToolRegistry 不再暴露退役的 style profile 工具，且搜索描述不再包含旧蓝图措辞
        var options = CreateOptions();
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var anchors = new SqliteReferenceAnchorService(options, novels);
        var registry = new NovelistMafToolRegistry(
            new EmptyStoryMemoryService(),
            chapterContent: null,
            approvals: null,
            events: null,
            referenceAnchors: anchors,
            referenceStyleProfiles: new SqliteReferenceStyleProfileService(options, novels));

        var tools = registry.CreateTools(new NovelistMafToolContext(1, "sess-1", 1, "provider", "model", "low"));
        var toolNames = tools.Select(t => t.Name).ToArray();
        Assert.DoesNotContain("get_reference_style_profiles", toolNames);
        Assert.DoesNotContain("get_reference_style_profile", toolNames);

        var searchTool = Assert.Single(tools, t => t.Name == "search_reference_materials");
        Assert.DoesNotContain("蓝图 beat", searchTool.Description, StringComparison.Ordinal);
        Assert.Contains("章节细纲", searchTool.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletedMaterialsOpenDirectlyAndChapterProgressStaysOptional()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var path = CreateSourceFile("ready.txt", "第一章 渡口\n雨声压低了整条街的呼吸。\n林岚站在门口，手指紧紧攥着那张船票。");
        var book = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new(0, "渡口", null, path, ReferenceSourceKinds.Text, "user_provided"), default);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var service = new SqliteReferenceMaterializationService(options, resolver,
            modelPreflight: new StaticPreflight(new(new("offline", "writer"), new("offline", "embedding", 8))),
            indexAnalyzer: new ChapterIndexFixture(1));
        var split = await service.AnalyzeBookAsync(ChapterIndexFixture.Request(book), default);
        await service.ConfirmChapterSplitAsync(new(0, book.AnchorId, split.SplitProfileId), default);
        await service.EnqueueMaterializationAsync(new(0, book.AnchorId, split.SplitProfileId), default);
        var worker = new ReferenceMaterializationWorker(resolver, new StubQualifier(), new StubEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new NoOpSqliteVecProvisioner()));
        Assert.True(await worker.PumpOnceAsync(default));

        var state = HeadlessAppState.Create(runtime);
        state.ReferenceAnchorsCell.Value = [book];
        state.ActiveReferenceAnchorIdCell.Value = book.AnchorId;
        var corpus = new CorpusAreaView();
        using var builder = AwAppBuilder.Create().UsePlatform(new HeadlessPlatform())
            .UseSoftwareRenderer().UseTableLayout().UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "浏览素材", Size = new Size(960, 640) });
        var layout = new Div { Style = "display:flex; flex-direction:column; width:100%; height:100%;", Children = { corpus } };
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, layout)));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, false);
        host.RunFrame();
        corpus.OpenAnchorWorkspace(book.AnchorId);
        IEnumerable<Element> Elements() => AwAuiHeadlessUiTests.Descendants(host.Root.RootElement!);
        void Click(string label)
        {
            host.Root.Input.DispatchClick(Elements().First(e => e.TextContent == label));
            host.RunFrame();
        }
        AwAuiHeadlessUiTests.PumpUntil(host, () => Elements().Any(e => e.TextContent == "分章明细"));
        Assert.DoesNotContain(Elements(), e => e.TextContent?.StartsWith("分章提取进度") == true);
        Assert.DoesNotContain(Elements(), e => e.TextContent == "一键制作");
        Click("分章明细");
        AwAuiHeadlessUiTests.PumpUntil(host, () => Elements().Any(e => e.TextContent?.StartsWith("分章提取进度") == true));
        Click("浏览素材");
        AwAuiHeadlessUiTests.PumpUntil(host, () => Elements().Any(e => e.TextContent?.Contains("雨声压低") == true));
        Click("返回制作");
        AwAuiHeadlessUiTests.PumpUntil(host, () => corpus.PendingLoads.IsCompletedSuccessfully);
        Assert.Contains(Elements(), e => e.TextContent == "浏览素材");
    }

    [Fact]
    public async Task CorpusAreaViewAndStatusBarRenderGlobalCorpusAndLiveProgressInHeadlessHost()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var appState = HeadlessAppState.Create(runtime);

        var sourcePath = CreateSourceFile("headless-ref.txt", "第1章 开始\n雨声落下来。\n");
        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new CreateReferenceAnchorPayload(0, "无头全局范本", null, sourcePath, ReferenceSourceKinds.Text, "user_provided"),
            CancellationToken.None);

        appState.ActiveNovelIdCell.Value = 0;
        appState.ActivePanelCell.Value = "reference";
        appState.ReferenceAnchorsCell.Value = [anchor];
        appState.ActiveReferenceAnchorIdCell.Value = anchor.AnchorId;

        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "Wave2 Global Corpus", Size = new Size(1080, 720) });

        var corpus = new CorpusAreaView();
        var layout = new Div
        {
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%;",
            Children = { corpus, new StatusBar() }
        };
        var root = Context.Provide(runtime, Context.Provide(appState, layout));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        host.RunFrame();

        corpus.OpenAnchorWorkspace(anchor.AnchorId);
        host.RunFrame();
        corpus.RequestAgySplit();
        var request = Assert.IsType<ConfirmDialogRequest>(appState.ConfirmRequestCell.Value);
        Assert.Contains(anchor.Title, request.Message);
        Assert.Contains("agy", request.Message);
        Assert.False(request.IsDestructive);
        appState.ConfirmRequestCell.Value = null;
        host.RunFrame();

        // 模拟后台广播材料化进度事件 -> StatusBar 计数联动 >0 并在完成后归 0
        await runtime.Events.EmitAsync(
            "corpus:materialization_progress",
            new ReferenceMaterializationProgressEventPayload(0, anchor.AnchorId, "run-1", "running", "batch_running", 1, 3, 2, 0, 2, ActiveJobCount: 2),
            CancellationToken.None);
        Assert.Equal(2, appState.MaterializationActiveCountCell.Value);

        await runtime.Events.EmitAsync(
            "corpus:materialization_progress",
            new ReferenceMaterializationProgressEventPayload(0, anchor.AnchorId, "run-1", "completed", "l2_completed", 3, 3, 6, 0, 6, ActiveJobCount: 0),
            CancellationToken.None);
        Assert.Equal(0, appState.MaterializationActiveCountCell.Value);
        // 进度广播还会触发总览和制作页的异步读取，等待实际任务结束后才能释放临时工作区。
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!corpus.PendingLoads.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            host.RunFrame();
            Thread.Sleep(10);
        }
        Assert.True(corpus.PendingLoads.IsCompletedSuccessfully);
        host.RunFrame();

        using var shot = host.CaptureSnapshot(1.0f);
        Assert.NotNull(shot);
        Assert.Equal(1080, shot.Width);
    }

    [Fact]
    public async Task StoryProfileViewRendersDistinctCharacterEventAndAuthorPages()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var state = HeadlessAppState.Create(runtime);
        const string quote = "阿七收起信，没回答。";
        var file = CreateSourceFile("author-profile.txt", "第一章 雨\n" + quote);
        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new(0, "渡口", "林间", file, "text", "user_provided"), default);
        state.ReferenceAnchorsCell.Value = [anchor];
        var panel = new StoryProfileView
        {
            Anchor = anchor,
            Book = new(anchor.AnchorId, "profile", "offline/test", 1,
                [new(1, 6, new("阿七", "", "守信", "没有回答", "", "", "", "有所顾忌", quote))],
                [new(1, 6, new("被问起信的来历", "收起信", "话题中断", quote))],
                [new(1, 6, new("subtext", "withheld_answer", "用收信的动作代替回答", "留下疑问", quote, "被追问时"))])
                { Reviews = [new(1, 1, 1, 0)], Usage = [new(1, 2, 2, 1234)] }
        };
        using var builder = AwAppBuilder.Create().UsePlatform(new HeadlessPlatform())
            .UseSoftwareRenderer().UseTableLayout().UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "Story profiles", Size = new Size(820, 420) });
        var layout = new Div
        {
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 18px;",
            Children = { panel }
        };
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, layout)));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);
        host.RunFrame();
        var checksums = new HashSet<string>();
        foreach (var section in new[] { "people", "events", "author" })
        {
            panel.SelectSection(section);
            host.RunFrame();
            host.RunFrame();
            using var frame = host.CaptureSnapshot(1.0f);
            Assert.NotNull(frame);
            var rgba = frame.ToRgbaUnpremultiplied();
            Assert.True(checksums.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba))));
            if (Environment.GetEnvironmentVariable("NOVELIST_SNAPSHOT_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(Path.Combine(directory, $"story-{section}.rgba"), rgba);
            }
        }
    }

    private AppInitializationOptions CreateOptions() => new()
    {
        ConfigDirectory = Path.Combine(_root, "config"),
        DefaultDataDirectory = Path.Combine(_root, "data"),
        EnableLegacyMigration = false
    };

    private string CreateSourceFile(string fileName, string content)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, fileName);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(40);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(40);
            }
        }
    }

    private sealed class StaticPreflight(ReferenceMaterializationModelPreflightResult result) : IReferenceMaterializationModelPreflight
    {
        public ValueTask<ReferenceMaterializationModelPreflightResult> VerifyAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(result);
    }

    private sealed class StubQualifier : IReferenceMaterializationQualifier
    {
        public ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(ReferenceMaterializationQualificationRequest input, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ReferenceMaterializationQualificationResult(
                input.Candidates.Select(candidate => new ReferenceMaterializationCandidateQualification(
                    candidate.CandidateId,
                    ReferenceMaterializationCandidateDecisions.Accepted,
                    candidate.SourceNodes.Select(node => new ReferenceMaterializationQualificationSpan(node.NodeId, 0, node.Text.Length)).ToArray(),
                    new ReferenceMaterializationQualityScores(0.9, 0.85, 0.85, 0.8, 0.8, 0.8),
                    new ReferenceMaterializationQualificationTags(["reveal"], ["contained_tension"], ["close_third"], ["subtext"]),
                    0.9,
                    ["wave2_unified"])).ToArray()));
    }

    private sealed class StubEmbedder : IReferenceMaterializationEmbedder
    {
        public ValueTask<ReferenceMaterializationEmbeddingResult> EmbedAsync(ReferenceMaterializationEmbeddingRequest input, CancellationToken cancellationToken)
        {
            var list = input.Items.Select(item =>
                new ReferenceMaterializationCandidateEmbedding(
                    item.CandidateId,
                    [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f])).ToArray();
            return ValueTask.FromResult(new ReferenceMaterializationEmbeddingResult(list));
        }
    }

    private sealed class NoOpSqliteVecProvisioner : ISqliteVecTableProvisioner
    {
        public ValueTask ProvisionAsync(string databasePath, SqliteVecProvisionRequest request, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeFeatureAnalyzer : IReferenceCorpusFeatureFamilyAnalyzer
    {
        public ValueTask<ReferenceCorpusFeatureFamilyAnalysisOutput> AnalyzeAsync(
            ReferenceCorpusFeatureFamilyAnalysisInput input,
            CancellationToken cancellationToken)
        {
            var observations = input.Family == ReferenceCorpusFeatureFamilies.Syntax
                ? "[{\"feature_key\":\"sentence_pattern\",\"label\":\"subject_predicate\",\"complexity\":\"simple\",\"confidence\":0.85,\"evidence_start\":0,\"evidence_end\":4,\"explanation\":\"unified pipeline fixture\"}]"
                : "[]";
            return ValueTask.FromResult(new ReferenceCorpusFeatureFamilyAnalysisOutput(
                $"{{\"schema_version\":\"reference-corpus-feature-family-v1\",\"family\":\"{input.Family}\",\"node_type\":\"sentence\",\"observations\":{observations}}}",
                10));
        }
    }

    private sealed class FakeTechniqueAnalyzer : IReferenceCorpusTechniqueSpecimenAnalyzer
    {
        public ValueTask<ReferenceCorpusTechniqueSpecimenAnalysisOutput> AnalyzeAsync(
            ReferenceCorpusTechniqueSpecimenAnalysisInput input,
            CancellationToken cancellationToken)
        {
            var obsId = input.Observations[0].ObservationId;
            return ValueTask.FromResult(new ReferenceCorpusTechniqueSpecimenAnalysisOutput(
                $$"""
                {
                  "schema_version": "reference-corpus-technique-specimen-v1",
                  "source_node_id": "{{input.NodeId}}",
                  "technique_family": "action_as_emotion",
                  "technique_abstract": "以手部停顿动作外化压抑情绪",
                  "trigger_context": "角色克制情绪的场景短句",
                  "transfer_template": "[角色][局部停顿动作]，不直接说出情绪。",
                  "transfer_slots": [{ "slot_name": "role", "purpose": "承压角色", "constraints": "情绪压抑" }],
                  "effect_on_reader": "增强悬念与克制感",
                  "applicability_conditions": ["情绪克制"],
                  "failure_modes": ["动作与心理脱节"],
                  "anti_patterns": ["直接心理说教"],
                  "world_context_dependencies": [],
                  "why_it_works": [{ "factor": "具体动作替代抽象形容", "observation_ids": ["{{obsId}}"], "explanation": "基于冻结特征观察。" }],
                  "confidence": 0.88,
                  "mastery_notes": "适合关键停顿句。"
                }
                """,
                15));
        }
    }

    private sealed class FixedPackagePicker(string path) : IReferenceCorpusPackageFilePicker
    {
        public ValueTask<string?> PickPackageSaveFileAsync(string defaultFileName, CancellationToken cancellationToken)
            => ValueTask.FromResult<string?>(path);

        public ValueTask<string?> PickPackageOpenFileAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<string?>(path);
    }

    private sealed class FixedWave2SettingsService : IAppSettingsService
    {
        public ValueTask<AppSettingsPayload> GetSettingsAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(new AppSettingsPayload(1, 0, "provider-a/model-a", "medium", "manual", 380, "", ""));
        public ValueTask SaveSettingsAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetLastNovelAsync(long novelId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetSelectedModelAsync(string selectedModelKey, string reasoningEffort, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetReasoningEffortAsync(string reasoningEffort, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetApprovalModeAsync(string mode, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetChatPanelWidthAsync(int width, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SetLastSessionAsync(string sessionId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SaveUserNameAsync(string userName, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SaveAvatarAsync(byte[] data, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class SignalTrackingCorpusService(Action<int> onPump) : IReferenceCorpusService
    {
        private int _calls;

        public ValueTask<PageResultPayload<ReferenceCorpusCandidatePayload>> SearchCandidatesAsync(SearchReferenceCorpusCandidatesPayload input, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<ReferenceCorpusTechniqueVectorIndexBackfillPayload> BackfillTechniqueVectorIndexAsync(BackfillReferenceCorpusTechniqueVectorIndexPayload input, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<ReferenceCorpusTechniqueVectorMaintenancePumpResultPayload> PumpTechniqueVectorMaintenanceAsync(
            PumpReferenceCorpusTechniqueVectorMaintenancePayload input,
            CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _calls);
            onPump(index);
            return ValueTask.FromResult(new ReferenceCorpusTechniqueVectorMaintenancePumpResultPayload(false, null, null));
        }
    }

    private sealed class CapturingLogSink(List<string> messages) : IAppLogSink
    {
        public void Write(AppLogLevel level, string message, Exception? exception)
        {
            lock (messages)
            {
                messages.Add(message);
            }
        }
    }

    private sealed class EmptyStoryMemoryService : IStoryMemorySearchService
    {
        public ValueTask<SearchStoryMemoryResultPayload> SearchAsync(SearchStoryMemoryPayload input, CancellationToken cancellationToken)
            => ValueTask.FromResult(new SearchStoryMemoryResultPayload(input.Query, 0, "ok", string.Empty, string.Empty, []));
    }
}
