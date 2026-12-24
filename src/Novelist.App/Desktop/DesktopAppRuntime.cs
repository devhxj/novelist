using Novelist.Agent;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.App.Desktop;

/// <summary>
/// 纯 C# 进程内组合根：直接向 AwAUI 视图层暴露全部强类型领域服务，
/// 彻底省去 WebView JSON-RPC 序列化层，同时保留独占锁与后台 Worker 生命周期协调。
/// </summary>
public sealed class DesktopAppRuntime : IAsyncDisposable
{
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private int _disposed;

    public required AppInitializationOptions Options { get; init; }
    public required InProcessAppEventBus Events { get; init; }
    public required AwAuiFileDialogHost FileDialogs { get; init; }
    public required IExternalUrlOpener ExternalUrlOpener { get; init; }

    public required IAppInitializationService Initialization { get; init; }
    public required IAppSettingsService Settings { get; init; }
    public required IPhase15AppSettingsService Phase15Settings { get; init; }
    public required INovelService Novels { get; init; }
    public required IChapterContentService Chapters { get; init; }
    public required IPreferenceService Preferences { get; init; }
    public required IWorldEntityService World { get; init; }
    public required IPlanningService Planning { get; init; }
    public required ILlmConfigurationService Llm { get; init; }
    public required IRerankService Reranker { get; init; }
    public required IEmbeddingSettingsService Embedding { get; init; }
    internal HybridEmbeddingClient EmbeddingClient { get; init; } = null!;
    public required ISkillCatalogService Skills { get; init; }
    public required IWorkspaceSearchService Search { get; init; }
    public required IRagIndexService RagIndex { get; init; }
    public required INovelExportService Export { get; init; }
    public required IWritingStatisticsService WritingStats { get; init; }
    public required IStoryMemorySearchService StoryMemory { get; init; }
    public required INovelImportRunService NovelImport { get; init; }
    public required INovelImportRecoveryService NovelImportRecovery { get; init; }
    public required IUpdateCheckService UpdateCheck { get; init; }
    public required IVersionControlService VersionControl { get; init; }
    public required IReferenceAnchorService ReferenceAnchors { get; init; }
    public required IReferenceMaterializationService ReferenceMaterialization { get; init; }
    public required IReferenceChapterIndexService ChapterIndex { get; init; }
    public required IReferenceStoryProfileService StoryProfiles { get; init; }
    public required IAuthorPackService AuthorPacks { get; init; }
    public required IReferenceCorpusService ReferenceCorpus { get; init; }
    public required IReferenceAdvancedMaterialService ReferenceAdvancedMaterials { get; init; }
    public required IReferenceAdvancedMaterialPipelineService ReferenceAdvancedMaterialPipeline { get; init; }
    public required IReferenceCorpusAnalysisService ReferenceCorpusAnalysis { get; init; }
    public required IReferenceCorpusAnalysisScheduler ReferenceCorpusAnalysisScheduler { get; init; }
    public required IReferenceStyleProfileService ReferenceStyleProfiles { get; init; }
    public required IChapterCorpusCoverageService ChapterCorpusCoverage { get; init; }
    public required IApprovalCoordinator Approvals { get; init; }
    public required IChatSessionService Chat { get; init; }
    internal IChatToolExecutor ChatTools { get; init; } = null!;

    internal ReferenceCorpusAnalysisWorker AnalysisWorker { get; init; } = null!;
    internal ReferenceCorpusTechniqueVectorMaintenanceLoop TechniqueVectorMaintenanceLoop { get; init; } = null!;
    internal ReferenceMaterializationWorker MaterializationWorker { get; init; } = null!;
    internal CoordinatedAppInitializationService CoordinatedInitialization { get; init; } = null!;

    public ValueTask StartAsync(CancellationToken cancellationToken = default)
        => CoordinatedInitialization.StartBackgroundServicesIfInitializedAsync(cancellationToken);

    /// <summary>
    /// 在独占锁下执行会切换数据目录/初始化状态的操作（替代原 BridgeOperationGate Exclusive 语义）。
    /// </summary>
    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task RunExclusiveAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public static DesktopAppRuntime Create(
        AppInitializationOptions? appOptions = null,
        IExternalUrlOpener? externalUrlOpener = null,
        IChatCompletionClient? completion = null)
    {
        var options = appOptions ?? new AppInitializationOptions { EnableLegacyMigration = true };
        var eventBus = new InProcessAppEventBus();
        var fileDialogs = new AwAuiFileDialogHost();
        var urlOpener = externalUrlOpener ?? new SystemExternalUrlOpener();

        var settingsService = new FileSystemAppSettingsService(options);
        var versionControl = new GitVersionControlService(options, settings: settingsService);
        var novelService = new FileSystemNovelService(options, settingsService, versionControl);
        var writingService = new FileSystemWritingStatisticsService(options, novelService);
        var ragRefreshNotifier = new DeferredRagIndexRefreshNotifier();
        var chapterContentService = new FileSystemChapterContentService(
            options,
            novelService,
            writingService,
            ragRefreshNotifier,
            versionControl);
        var preferenceService = new FileSystemPreferenceService(options, novelService);
        var worldService = new FileSystemWorldEntityService(options, novelService);
        var planningService = new FileSystemPlanningService(options, novelService);
        var llmService = new FileSystemLlmConfigurationService(options);
        var chatCompletionClient = completion ?? new StandardChatCompletionClient(llmService);
        var sqliteVecResolver = new PackagedSqliteVecExtensionResolver();
        var sqliteVecProvider = new SqliteVecTableProvisioner(sqliteVecResolver);
        var reranker = new RerankService(options);
        var embeddingClient = new HybridEmbeddingClient();
        var embeddingService = new FileSystemEmbeddingSettingsService(
            options,
            embeddingClient,
            sqliteVecResolver);
        var ragIndexService = new SqliteRagIndexService(
            options,
            novelService,
            chapterContentService,
            embeddingService,
            embeddingClient,
            sqliteVecProvider,
            sqliteVecProvider);
        ragRefreshNotifier.SetTarget(ragIndexService);

        var approvalCoordinator = new ToolApprovalCoordinator(eventBus, settings: settingsService);
        var skillService = new FileSystemSkillCatalogService(options, novelService, llmService);
        var novelImportRunService = new FileSystemNovelImportService(
            options,
            novelService: novelService,
            versionControl: versionControl,
            writingDeltaRecorder: writingService,
            ragRefreshNotifier: ragRefreshNotifier,
            eventSink: eventBus);
        var novelImportRecoveryService = new FileSystemNovelImportRecoveryService(
            options,
            novelService);
        var updateCheckService = new GitHubUpdateCheckService(
            options,
            settingsService);
        var searchService = new FileSystemWorkspaceSearchService(
            options,
            novelService,
            chapterContentService,
            worldService,
            planningService,
            ragIndexService,
            ragIndexService,
            preferenceService,
            reranker);
        var storyMemoryService = new RagStoryMemorySearchService(
            options,
            novelService,
            chapterContentService,
            ragIndexService,
            ragIndexService,
            reranker);
        var referenceAnchorService = new SqliteReferenceAnchorService(
            options,
            novelService,
            embeddingService,
            embeddingClient,
            sqliteVecProvider);
        var materializationDatabasePathResolver = new ReferenceCorpusDatabasePathResolver(options);
        var referenceMaterializationSemanticSearch = new SqliteReferenceMaterializationSemanticSearch(
            options,
            materializationDatabasePathResolver,
            embeddingService,
            embeddingClient,
            sqliteVecProvider,
            reranker);

        ReferenceMaterializationWorker? referenceMaterializationWorker = null;
        ReferenceCorpusAnalysisWorker? referenceCorpusAnalysisWorker = null;
        ReferenceCorpusTechniqueVectorMaintenanceLoop? referenceCorpusTechniqueVectorMaintenanceLoop = null;

        var referenceCorpusAnalysisScheduler = new SqliteReferenceCorpusAnalysisScheduler(
            materializationDatabasePathResolver,
            settingsService,
            onEnqueued: () => referenceCorpusAnalysisWorker?.NotifyWorkAvailable());

        var referenceMaterializationService = new SqliteReferenceMaterializationService(
            options,
            materializationDatabasePathResolver,
            modelPreflight: new ReferenceMaterializationModelPreflight(
                settingsService,
                chatCompletionClient,
                embeddingService,
                embeddingClient),
            semanticSearch: referenceMaterializationSemanticSearch,
            onWorkEnqueued: () => referenceMaterializationWorker?.NotifyWorkAvailable(),
            events: eventBus,
            indexAnalyzer: new ReferenceChapterIndexAnalyzer(settingsService, chatCompletionClient, new AgyChapterAgent()),
            storyAnalyzer: new ReferenceStoryAnalyzer(settingsService, chatCompletionClient));
        var referenceMaterializationQualifier = new ReferenceMaterializationChatCompletionQualifier(chatCompletionClient);
        referenceMaterializationWorker = new ReferenceMaterializationWorker(
            materializationDatabasePathResolver,
            referenceMaterializationQualifier,
            new ReferenceMaterializationEmbeddingProcessor(embeddingService, embeddingClient),
            new ReferenceMaterializationVectorIndexer(materializationDatabasePathResolver, sqliteVecProvider),
            chapterMaterialExtractor: referenceMaterializationQualifier,
            events: eventBus);
        var referenceCorpusService = new SqliteReferenceCorpusService(
            options,
            embeddingService,
            embeddingClient,
            sqliteVecProvider,
            sqliteVecProvider,
            onMaintenanceScheduled: () => referenceCorpusTechniqueVectorMaintenanceLoop?.NotifyWorkAvailable());
        var referenceAdvancedMaterialService = new SqliteReferenceAdvancedMaterialService(
            materializationDatabasePathResolver);
        var referenceAdvancedMaterialPipeline = new ReferenceAdvancedMaterialPipelineService(
            materializationDatabasePathResolver,
            new ReferenceAdvancedMaterialChatCompletionAnalyzer(settingsService, chatCompletionClient),
            new ReferenceAdvancedMaterialSpecimenChatCompletionAnalyzer(settingsService, chatCompletionClient),
            new SqliteReferenceAdvancedMaterialIngestionService(materializationDatabasePathResolver),
            new SqliteReferenceAdvancedMaterialStrategyService(materializationDatabasePathResolver));
        var referenceCorpusAnalysisService = new SqliteReferenceCorpusAnalysisService(
            options,
            settingsService,
            chatCompletion: chatCompletionClient,
            packageFilePicker: fileDialogs);
        referenceCorpusAnalysisWorker = new ReferenceCorpusAnalysisWorker(
            new ReferenceCorpusDatabasePathResolver(options),
            new ReferenceCorpusChatCompletionFeatureFamilyAnalyzer(settingsService, chatCompletionClient),
            new ReferenceCorpusChatCompletionTechniqueSpecimenAnalyzer(settingsService, chatCompletionClient),
            advancedMaterialPipeline: referenceAdvancedMaterialPipeline,
            advancedMaterialService: referenceAdvancedMaterialService,
            analysisScheduler: referenceCorpusAnalysisScheduler,
            events: eventBus,
            wakeVectorMaintenance: () => referenceCorpusTechniqueVectorMaintenanceLoop?.NotifyWorkAvailable());
        referenceCorpusTechniqueVectorMaintenanceLoop = new ReferenceCorpusTechniqueVectorMaintenanceLoop(
            referenceCorpusService);
        var initializationService = new CoordinatedAppInitializationService(
            new FileSystemAppInitializationService(
                options,
                importRecovery: novelImportRecoveryService,
                referenceAnchorRecovery: referenceAnchorService,
                progressEventSink: eventBus),
            referenceCorpusAnalysisWorker,
            referenceCorpusTechniqueVectorMaintenanceLoop,
            referenceMaterializationWorker);
        var referenceStyleProfileService = new SqliteReferenceStyleProfileService(
            options,
            novelService,
            new ReferenceStyleChatCompletionLlmAnalyzer(settingsService, chatCompletionClient));
        var webFetchService = new HttpWebFetchService();
        var webSearchService = new DeepSeekWebSearchService(llmService);
        var subagentRunner = new DeferredSubagentRunner();
        var chatToolExecutor = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            storyMemoryService,
            chapterContentService,
            approvalCoordinator,
            eventBus,
            subagentRunner,
            preferenceService,
            worldService,
            planningService,
            webFetchService,
            webSearchService,
            referenceAnchorService,
            storyProfiles: referenceMaterializationService));
        var authorPacks = new AuthorPackService(materializationDatabasePathResolver, referenceAnchorService,
            referenceMaterializationService, new AuthorPackAnalyzer(settingsService, chatCompletionClient),
            embeddingService, embeddingClient, sqliteVecResolver);
        var chatService = new FileSystemChatSessionService(
            options,
            novelService,
            settingsService,
            llmService,
            chatCompletionClient,
            new MafChatAgentRunner(),
            eventBus,
            approvalCoordinator,
            chatToolExecutor,
            chapterContentService,
            versionControl,
            referenceAnchors: referenceAnchorService,
            planning: planningService,
            advancedMaterials: referenceAdvancedMaterialService,
            authorPacks: authorPacks);
        var chapterCorpusCoverageService = new ChapterCorpusCoverageService(
            referenceAnchorService,
            planningService,
            chapterContentService);
        subagentRunner.SetTarget(chatService);
        var exportService = new FileSystemNovelExportService(
            novelService,
            chapterContentService,
            settingsService,
            fileDialogs);

        return new DesktopAppRuntime
        {
            Options = options,
            Events = eventBus,
            FileDialogs = fileDialogs,
            ExternalUrlOpener = urlOpener,
            Initialization = initializationService,
            Settings = settingsService,
            Phase15Settings = settingsService,
            Novels = novelService,
            Chapters = chapterContentService,
            Preferences = preferenceService,
            World = worldService,
            Planning = planningService,
            Llm = llmService,
            Reranker = reranker,
            Embedding = embeddingService,
            EmbeddingClient = embeddingClient,
            Skills = skillService,
            Search = searchService,
            RagIndex = ragIndexService,
            Export = exportService,
            WritingStats = writingService,
            StoryMemory = storyMemoryService,
            NovelImport = novelImportRunService,
            NovelImportRecovery = novelImportRecoveryService,
            UpdateCheck = updateCheckService,
            VersionControl = versionControl,
            ReferenceAnchors = referenceAnchorService,
            ReferenceMaterialization = referenceMaterializationService,
            ChapterIndex = referenceMaterializationService,
            StoryProfiles = referenceMaterializationService,
            AuthorPacks = authorPacks,
            ReferenceCorpus = referenceCorpusService,
            ReferenceAdvancedMaterials = referenceAdvancedMaterialService,
            ReferenceAdvancedMaterialPipeline = referenceAdvancedMaterialPipeline,
            ReferenceCorpusAnalysis = referenceCorpusAnalysisService,
            ReferenceCorpusAnalysisScheduler = referenceCorpusAnalysisScheduler,
            ReferenceStyleProfiles = referenceStyleProfileService,
            ChapterCorpusCoverage = chapterCorpusCoverageService,
            Approvals = approvalCoordinator,
            Chat = chatService,
            ChatTools = chatToolExecutor,
            AnalysisWorker = referenceCorpusAnalysisWorker,
            TechniqueVectorMaintenanceLoop = referenceCorpusTechniqueVectorMaintenanceLoop,
            MaterializationWorker = referenceMaterializationWorker,
            CoordinatedInitialization = initializationService
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await TechniqueVectorMaintenanceLoop.DisposeAsync();
        }
        finally
        {
            try
            {
                await MaterializationWorker.DisposeAsync();
            }
            finally
            {
                try
                {
                    await AnalysisWorker.DisposeAsync();
                }
                finally
                {
                    Reranker.Dispose();
                    EmbeddingClient.Dispose();
                    _operationGate.Dispose();
                }
            }
        }
    }

    private sealed class DeferredRagIndexRefreshNotifier : IRagIndexRefreshNotifier
    {
        private IRagIndexRefreshNotifier? _target;

        public void SetTarget(IRagIndexRefreshNotifier target)
        {
            _target = target ?? throw new ArgumentNullException(nameof(target));
        }

        public ValueTask MarkNovelIndexStaleAsync(
            long novelId,
            string reason,
            CancellationToken cancellationToken)
        {
            var target = _target;
            return target is null
                ? ValueTask.CompletedTask
                : target.MarkNovelIndexStaleAsync(novelId, reason, cancellationToken);
        }
    }

    private sealed class DeferredSubagentRunner : ISubagentRunner
    {
        private ISubagentRunner? _target;

        public void SetTarget(ISubagentRunner target)
        {
            _target = target ?? throw new ArgumentNullException(nameof(target));
        }

        public ValueTask<SubagentRunResult> RunAsync(
            SubagentRunRequest request,
            CancellationToken cancellationToken)
        {
            var target = _target ?? throw new InvalidOperationException("Subagent runner is not configured.");
            return target.RunAsync(request, cancellationToken);
        }
    }
}
