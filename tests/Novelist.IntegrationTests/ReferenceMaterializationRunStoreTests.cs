using System.Text;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class ReferenceMaterializationRunStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CreateRunRequiresConfirmedSplitAndPersistsAllChapterProgressInFrozenBatches()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 12);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(12));
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None));

        var confirmed = await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var created = await store.CreateAsync(CreateSeed(anchor.AnchorId, confirmed.SplitProfileId), CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(created.RunId, page: 1, size: 20, CancellationToken.None);

        Assert.Equal(ReferenceMaterializationRunStates.Queued, created.Status);
        Assert.Equal(12, created.TotalChapters);
        // 批在建 run 时冻结：每批 Concurrent 章（5），尾批收剩余章。
        var batchSize = ReferenceMaterializationBatchSizes.Concurrent;
        Assert.Equal(3, created.TotalChapterBatches);
        Assert.Equal(0, created.CurrentBatchIndex);
        Assert.Equal(1, created.CurrentBatchStartChapter);
        Assert.Equal(batchSize, created.CurrentBatchEndChapter);
        Assert.Equal(12, progress.Total);
        Assert.All(progress.Items, item => Assert.Equal(ReferenceMaterializationChapterStates.Pending, item.Status));
        Assert.Equal(
            Enumerable.Range(0, 12).Select(index => index / batchSize).ToArray(),
            progress.Items.Select(item => item.BatchIndex).ToArray());
    }

    [Fact]
    public async Task ProfileUpgradeKeepsConfirmedRunAndChapterProgressLinked()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        var service = new SqliteReferenceMaterializationService(options);
        await service.ConfirmChapterSplitAsync(new(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId), default);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), default);
        var before = await store.ListChapterProgressAsync(run.RunId, 1, 20, default);

        await using (var connection = await OpenConnectionAsync(options))
        {
            await using var sql = connection.CreateCommand();
            sql.CommandText = """
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN pattern_kind TEXT NOT NULL DEFAULT '';
                ALTER TABLE reference_chapter_split_profiles ADD COLUMN delimiter_template TEXT NOT NULL DEFAULT '';
                UPDATE reference_chapter_split_profiles SET split_mode = 'manual';
                """;
            await sql.ExecuteNonQueryAsync();
        }

        var saved = await service.GetLatestChapterSplitProfileAsync(new(anchor.NovelId, anchor.AnchorId), default);
        Assert.NotNull(saved);
        Assert.Equal(ReferenceChapterSplitProfileStates.Confirmed, saved.Status);
        Assert.Equal(profile.Boundaries, saved.Boundaries);
        var restored = await store.GetAsync(run.RunId, default);
        Assert.NotNull(restored);
        Assert.Equal(saved.SplitProfileId, restored.SplitProfileId);
        Assert.Equal(run.Status, restored.Status);
        var after = await store.ListChapterProgressAsync(run.RunId, 1, 20, default);
        Assert.Equal(2, after.Total);
        Assert.Equal(before.Items, after.Items);
    }

    [Fact]
    public async Task CreateRunFreezesBatchesAtTheConcurrentBatchSize()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));

        // M1：一个租约批覆盖多章，批在建 run 时冻结（2 章不足一批，故只有 1 批）。
        // 逐章值仍保留在契约里，供回滚与兼容旧库。
        var created = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        Assert.Equal(ReferenceMaterializationBatchSizes.Concurrent, created.ChapterBatchSize);
        Assert.Equal(1, created.TotalChapterBatches);
        Assert.Equal(1, ReferenceMaterializationBatchSizes.ChapterWise);
    }

    [Fact]
    public async Task CreateRunCanRetryWhenItsFirstSchemaInitializationFails()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(
            new FailFirstCorpusDatabasePathResolver(new ReferenceCorpusDatabasePathResolver(options)));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None));

        var created = await store.CreateAsync(
            CreateSeed(anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        Assert.Equal(ReferenceMaterializationRunStates.Queued, created.Status);
    }

    [Fact]
    public async Task BuildCandidatesPersistsOnlyChapterLocalNodeEvidenceAndIsIdempotent()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);

        var first = await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var second = await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);

        Assert.True(first.CandidateCount > 0);
        Assert.Equal(first.CandidateCount, second.CandidateCount);
        var chapterOne = Assert.Single(progress.Items, item => item.ChapterIndex == 1);
        Assert.Equal(ReferenceMaterializationChapterStates.LlmQualifying, chapterOne.Status);
        Assert.Equal(first.CandidateCount, chapterOne.CandidateCount);
        Assert.Equal(first.CandidateCount, await CountCandidatesForChapterAsync(options, run.RunId, chapterIndex: 1));
        Assert.Equal(0, await CountCandidateLinksOutsideChapterAsync(options, run.RunId, chapterIndex: 1));
    }

    [Fact]
    public async Task QualificationPersistsOnlyACompleteGroundedDecisionSetAndAdvancesTheChapterToEmbedding()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);

        var work = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var result = new ReferenceMaterializationQualificationResult(
            work.Request.Candidates.Select((candidate, index) => new ReferenceMaterializationCandidateQualification(
                candidate.CandidateId,
                index == 0
                    ? ReferenceMaterializationCandidateDecisions.Accepted
                    : ReferenceMaterializationCandidateDecisions.Rejected,
                [new ReferenceMaterializationQualificationSpan(candidate.SourceNodes[0].NodeId, 0, candidate.SourceNodes[0].Text.Length)],
                new ReferenceMaterializationQualityScores(0.9, 0.8, 0.7, 0.6, 0.5, 0.4),
                new ReferenceMaterializationQualificationTags(["reveal"], [], ["close_third"], ["subtext"]),
                0.85,
                ["complete_exchange"])).ToArray());

        var applied = await store.PersistQualificationAsync(run.RunId, chapterIndex: 1, result, CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var chapter = Assert.Single(progress.Items, item => item.ChapterIndex == 1);

        Assert.Equal(work.Request.Model.ProviderName, work.Model.ProviderName);
        Assert.Equal(work.Request.Model.ModelId, work.Model.ModelId);
        Assert.Equal(work.Request.Candidates.Count, applied.DecidedCount);
        Assert.Equal(1, applied.AcceptedCount);
        Assert.Equal(work.Request.Candidates.Count - 1, applied.RejectedCount);
        Assert.Equal(ReferenceMaterializationChapterStates.Embedding, chapter.Status);
        Assert.Equal(applied.DecidedCount, chapter.DecidedCount);
        Assert.Equal(applied.AcceptedCount, chapter.AcceptedCount);
        Assert.Equal(applied.RejectedCount, chapter.RejectedCount);
        Assert.Equal(0, await CountPendingCandidatesForChapterAsync(options, run.RunId, chapterIndex: 1));
    }

    [Fact]
    public async Task QualificationRejectsPartialDecisionSetsWithoutChangingPendingCandidates()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.PersistQualificationAsync(
                run.RunId,
                chapterIndex: 1,
                new ReferenceMaterializationQualificationResult([]),
                CancellationToken.None));

        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var chapter = Assert.Single(progress.Items, item => item.ChapterIndex == 1);
        Assert.Equal(ReferenceMaterializationChapterStates.LlmQualifying, chapter.Status);
        Assert.Equal(chapter.CandidateCount, await CountPendingCandidatesForChapterAsync(options, run.RunId, chapterIndex: 1));
    }

    [Fact]
    public async Task EmbeddingPersistsOneFiniteFrozenVectorForEveryAcceptedCandidate()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var qualificationWork = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        await store.PersistQualificationAsync(
            run.RunId,
            chapterIndex: 1,
            new ReferenceMaterializationQualificationResult(
                qualificationWork.Request.Candidates.Select(candidate => AcceptedDecision(candidate)).ToArray()),
            CancellationToken.None);

        var embeddingWork = await store.ReadEmbeddingWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8));
        var result = await embedder.EmbedAsync(embeddingWork.Request, CancellationToken.None);
        var persisted = await store.PersistEmbeddingsAsync(run.RunId, chapterIndex: 1, result, CancellationToken.None);

        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var chapter = Assert.Single(progress.Items, item => item.ChapterIndex == 1);
        Assert.Equal(embeddingWork.Request.Items.Count, persisted.VectorCount);
        Assert.Equal(embeddingWork.Request.Items.Count, chapter.VectorCount);
        Assert.Equal(ReferenceMaterializationChapterStates.Indexing, chapter.Status);
        Assert.Equal(embeddingWork.Request.Items.Count, await CountEmbeddingsForChapterAsync(options, run.RunId, chapterIndex: 1));
    }

    [Fact]
    public async Task EmbeddingRejectsMismatchedProviderResponseBeforeAnyPersistence()
    {
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 7));

        var exception = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await embedder.EmbedAsync(
                new ReferenceMaterializationEmbeddingRequest(
                    new ReferenceMaterializationEmbeddingModel("embedding-provider", "embedding-model", 8),
                    [new ReferenceMaterializationEmbeddingItem("candidate-1", "完整的证据文本。")]),
                CancellationToken.None));

        Assert.Equal(ReferenceMaterializationErrorCodes.EmbeddingInvalid, exception.ErrorCode);
    }

    [Fact]
    public async Task EmbeddingAcceptsFrozenWidthWhenTheActiveConfigLeavesDimensionsBlank()
    {
        // 在线 API 允许维度留空，冻结值来自启动时健康检查的实测宽度；
        // 曾经这里拿内置 ONNX 的 512 去比，导致此类配置每次续跑都判配置漂移并无限新建 run。
        var client = new FixedEmbeddingClient(dimensions: 1024);
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "siliconflow", "https://example.invalid", "key", "BAAI/bge-m3", null, null)),
            client);

        var result = await embedder.EmbedAsync(
            new ReferenceMaterializationEmbeddingRequest(
                new ReferenceMaterializationEmbeddingModel("siliconflow", "BAAI/bge-m3", 1024),
                [new ReferenceMaterializationEmbeddingItem("candidate-1", "完整的证据文本。")]),
            CancellationToken.None);

        Assert.Equal(1024, Assert.Single(result.Embeddings).Vector.Count);
        // 冻结维度只用于校验响应，不回灌成请求参数，否则不支持 dimensions 入参的供应商会在正式跑时被拒。
        Assert.Null(client.LastOptions?.Dimensions);
        Assert.Equal(BuiltinOnnxEmbeddingModel.DocumentInputKind, client.LastOptions?.InputKind);
    }

    [Fact]
    public async Task EmbeddingStillRejectsDimensionsDeclaredDifferentlyFromTheFrozenModel()
    {
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 7, null)),
            new FixedEmbeddingClient(dimensions: 7));

        var exception = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await embedder.EmbedAsync(
                new ReferenceMaterializationEmbeddingRequest(
                    new ReferenceMaterializationEmbeddingModel("embedding-provider", "embedding-model", 8),
                    [new ReferenceMaterializationEmbeddingItem("candidate-1", "完整的证据文本。")]),
                CancellationToken.None));

        Assert.Equal(ReferenceMaterializationErrorCodes.RetryRequiresNewRun, exception.ErrorCode);
    }

    [Fact]
    public async Task EmbeddingStagePersistsVectorsFromTheRunFrozenDimensionsWhenConfigOmitsThem()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        // run 行里冻结的是实测维度 8，而当前配置没有声明维度——这正是用户环境里卡住的组合。
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var qualificationWork = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        await store.PersistQualificationAsync(
            run.RunId,
            chapterIndex: 1,
            new ReferenceMaterializationQualificationResult(
                qualificationWork.Request.Candidates.Select(candidate => AcceptedDecision(candidate)).ToArray()),
            CancellationToken.None);

        var embeddingWork = await store.ReadEmbeddingWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", null, null)),
            new FixedEmbeddingClient(dimensions: 8));
        var result = await embedder.EmbedAsync(embeddingWork.Request, CancellationToken.None);
        var persisted = await store.PersistEmbeddingsAsync(run.RunId, chapterIndex: 1, result, CancellationToken.None);

        Assert.Equal(embeddingWork.Request.Items.Count, persisted.VectorCount);
        Assert.Equal(embeddingWork.Request.Items.Count, await CountEmbeddingsForChapterAsync(options, run.RunId, chapterIndex: 1));
    }

    [Fact]
    public async Task GenerationVectorIndexCompletesOnlyWhenTheWholeCurrentBatchHasCompleteVectors()
    {
        var options = CreateOptions();
        // 6 章跨 2 批（批大小 5）：保留"整批都有完整向量才推进下一批"的多批推进语义。
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var embedder = new ReferenceMaterializationEmbeddingProcessor(
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8));

        foreach (var chapterIndex in Enumerable.Range(1, 6))
        {
            await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex, CancellationToken.None);
            var qualification = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex, CancellationToken.None);
            await store.PersistQualificationAsync(
                run.RunId,
                chapterIndex,
                new ReferenceMaterializationQualificationResult(
                    qualification.Request.Candidates.Select(candidate => AcceptedDecision(candidate)).ToArray()),
                CancellationToken.None);
            var embedding = await store.ReadEmbeddingWorkItemAsync(run.RunId, chapterIndex, CancellationToken.None);
            await store.PersistEmbeddingsAsync(
                run.RunId,
                chapterIndex,
                await embedder.EmbedAsync(embedding.Request, CancellationToken.None),
                CancellationToken.None);
        }

        var vec = new RecordingVecProvisioner();
        var indexer = new ReferenceMaterializationVectorIndexer(resolver, vec);
        // 批冻结：先索引批 0（前 5 章），再索引批 1（第 6 章）——每次都要
        // 当前批全部章都已有完整向量，才推进到下一批。
        var firstIndexed = await indexer.IndexCurrentBatchAsync(run.RunId, CancellationToken.None);
        var secondIndexed = await indexer.IndexCurrentBatchAsync(run.RunId, CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);

        Assert.Equal(0, firstIndexed.BatchIndex);
        Assert.Equal(1, secondIndexed.BatchIndex);
        Assert.True(secondIndexed.VectorCount > 0);
        Assert.Equal(secondIndexed.VectorCount, vec.LastRequest?.Vectors.Count);
        Assert.Contains("vec_reference_materialization_", vec.LastRequest?.TableName, StringComparison.Ordinal);
        Assert.All(progress.Items, item => Assert.Equal(ReferenceMaterializationChapterStates.Completed, item.Status));
        Assert.Equal(6, status?.ProcessedChapters);
        Assert.Equal(2, status?.CompletedChapterBatches);
    }

    [Fact]
    public async Task WorkerResolvesOneDatabasePerBatchIncludingVectorIndexing()
    {
        var options = CreateOptions();
        var chapters = ReferenceMaterializationBatchSizes.Concurrent + 1;
        var anchor = await CreateAnchorAsync(options, chapterCount: chapters);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(chapters));
        await new SqliteReferenceMaterializationService(options).ConfirmChapterSplitAsync(
            new(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId), default);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), default);
        var paths = new CountingPathResolver(resolver);
        await using var worker = new ReferenceMaterializationWorker(
            paths, new RecordingAcceptingQualifier(), new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(paths, new RecordingVecProvisioner()));

        Assert.True(await worker.PumpOnceAsync(default));
        Assert.Equal(chapters - 1, (await store.GetAsync(run.RunId, default))?.ProcessedChapters);
        Assert.Equal(1, paths.Resolutions);
        Assert.True(await worker.ProcessRunOnceAsync(run.RunId, default));
        var completed = await store.GetAsync(run.RunId, default);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, completed?.Status);
        Assert.True(completed?.VectorIndexHealthy);
        Assert.Equal(2, paths.Resolutions);
    }

    [Fact]
    public async Task WorkerProcessesTheWholeFrozenBatchBeforeAdvancing()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var qualifier = new RecordingAcceptingQualifier();
        var indexer = new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner());
        var worker = new ReferenceMaterializationWorker(
            resolver,
            qualifier,
            new AcceptingEmbedder(),
            indexer,
            workerId: "test-materialization-worker");

        var before = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Queued, before?.Status);
        Assert.Equal(0, before?.CurrentBatchIndex);

        // 批冻结：一次 pump 推进整个批（2 章同批），批内按自适应并发度并行。
        // 并发度上限受 worker 内部控制，这里只断言"不超起步并发度"——
        // 录制型 qualifier 立即返回，是否真的重叠取决于调用耗时，不做强断言。
        for (var pump = 0; pump < 4; pump++)
        {
            if (!await worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None))
            {
                break;
            }
        }

        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);

        Assert.Equal(2, qualifier.InvocationCount);
        Assert.True(qualifier.MaximumConcurrency <= 2, $"并发度 {qualifier.MaximumConcurrency} 超出起步并发度 2。");
        Assert.All(progress.Items, item => Assert.Equal(ReferenceMaterializationChapterStates.Completed, item.Status));
        Assert.Equal(2, status?.ProcessedChapters);
        // 2 章不足一批（批大小 5），故只完成 1 批。
        Assert.Equal(1, status?.CompletedChapterBatches);
        Assert.Null(status?.CurrentBatchIndex);
        Assert.True(
            status?.Status == ReferenceMaterializationRunStates.Completed,
            $"{status?.LastErrorCode}: {status?.LastErrorMessage}");
        Assert.True(status?.VectorIndexHealthy);
        Assert.Equal(status?.AcceptedCount, await CountPromotedMaterialsAsync(options, run.RunId));
        // 素材库投影：覆盖度、素材检索、风格画像、语料包全部只读 reference_materials，
        // 晋升不写这张表，材料化跑完在界面上就永远是 0 条（2026-09-11 "语料处理成功了但看不到"）。
        var library = await ReadProjectedLibraryMaterialsAsync(options, anchor.AnchorId, status!.GenerationId);
        Assert.Equal(status.AcceptedCount, library.Count);
        Assert.All(library, row =>
        {
            Assert.NotEmpty(row.MaterialType);
            // 来源片段必须真的存在，否则库视图的 segment 连接会静默丢行。
            Assert.NotNull(row.SegmentId);
        });
        Assert.Contains(library, row => row.FunctionTag.Length > 0 || row.TechniqueTag.Length > 0);
        Assert.Equal(status?.GenerationId, await ReadActiveGenerationAsync(options, anchor.AnchorId));
        var materializationService = new SqliteReferenceMaterializationService(options);
        var listed = await materializationService.ListActiveMaterialsAsync(
            new ListActiveReferenceMaterializationMaterialsPayload(anchor.NovelId, anchor.AnchorId, 1, 20),
            CancellationToken.None);
        Assert.Equal(status!.AcceptedCount, checked((int)listed.Total));
        Assert.All(listed.Items, item => Assert.Equal(status.GenerationId, item.GenerationId));
        Assert.All(listed.Items, item =>
        {
            Assert.Equal(["turn_beat"], item.Tags.SceneBeatRoles);
            Assert.Equal(["mistrust"], item.Tags.CharacterRelations);
            Assert.Equal(["reveal"], item.Tags.CausalInformationRoles);
        });
    }

    [Fact]
    public async Task WorkerCompletesRuleRejectedOnlyChaptersWithoutCallingModels()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(
            options,
            chapterCount: 2,
            sourceOverride: "# 第一章\n\n嗯。\n\n# 第二章\n\n他点头。\n");
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "rule-rejection-worker");

        await DrainRunAsync(worker, run.RunId);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var rejectedCandidates = await splitService.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                ReferenceMaterializationCandidateDecisions.Rejected),
            CancellationToken.None);

        Assert.NotNull(status);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, status.Status);
        Assert.Equal(0, status.AcceptedCount);
        Assert.Equal(0, status.VectorCount);
        Assert.Equal(2, status.RejectedCount);
        Assert.Equal(2, rejectedCandidates.Items.Count);
        Assert.All(rejectedCandidates.Items, candidate => Assert.Equal("deterministic_triage", candidate.DecisionOrigin));
        Assert.Contains(rejectedCandidates.Items, candidate => candidate.ReasonCodes.SequenceEqual(["fragment"]));
        Assert.Contains(rejectedCandidates.Items, candidate => candidate.ReasonCodes.SequenceEqual(["generic_action"]));
        Assert.All(progress.Items, item =>
        {
            Assert.Equal(ReferenceMaterializationChapterStates.Completed, item.Status);
            Assert.Equal(1, item.RejectedCount);
            Assert.Equal(0, item.AcceptedCount);
            Assert.Equal(0, item.VectorCount);
        });
    }

    [Fact]
    public async Task ConfirmedReviewCandidateRequalifiesAndReindexesOnlyItsCompletedChapter()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var materialization = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await materialization.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var provisioner = new RecordingVecProvisioner();
        var initialWorker = new ReferenceMaterializationWorker(
            resolver,
            new SingleReviewQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, provisioner),
            workerId: "test-review-initial-worker");

        await DrainRunAsync(initialWorker, run.RunId);
        var initial = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, initial?.Status);
        Assert.Equal(1, initial?.ReviewCount);
        var reviewCandidate = Assert.Single((await materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                ReferenceMaterializationCandidateDecisions.ReviewRequired),
            CancellationToken.None)).Items);
        Assert.NotEmpty(reviewCandidate.SourceSpans);

        var reviewed = await materialization.ReviewMaterializationCandidateAsync(
            new ReviewReferenceMaterializationCandidatePayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                reviewCandidate.CandidateId,
                ReferenceMaterializationCandidateReviewActions.Confirm,
                reviewCandidate.RowVersion),
            CancellationToken.None);

        Assert.True(reviewed.RequalificationQueued);
        Assert.Equal(ReferenceMaterializationCandidateDecisions.Pending, reviewed.Decision);
        Assert.Equal(ReferenceMaterializationRunStates.Running, reviewed.Status.Status);
        // 逐章处理：重开目标章回零，其余已完成章节各占一批。
        Assert.Equal(reviewed.Status.TotalChapterBatches - 1, reviewed.Status.CompletedChapterBatches);
        var conflict = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await materialization.ReviewMaterializationCandidateAsync(
                new ReviewReferenceMaterializationCandidatePayload(
                    anchor.NovelId,
                    anchor.AnchorId,
                    run.RunId,
                    reviewCandidate.CandidateId,
                    ReferenceMaterializationCandidateReviewActions.Confirm,
                    reviewCandidate.RowVersion),
                CancellationToken.None));
        Assert.Equal(ReferenceMaterializationErrorCodes.CandidateReviewConflict, conflict.ErrorCode);
        var reopened = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationChapterStates.LlmQualifying, Assert.Single(reopened.Items, item => item.ChapterIndex == reviewCandidate.ChapterIndex).Status);
        Assert.All(
            reopened.Items.Where(item => item.ChapterIndex != reviewCandidate.ChapterIndex),
            item => Assert.Equal(ReferenceMaterializationChapterStates.Completed, item.Status));

        var resumedWorker = new ReferenceMaterializationWorker(
            resolver,
            new RecordingAcceptingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, provisioner),
            workerId: "test-review-resumed-worker");
        await DrainRunAsync(resumedWorker, run.RunId);
        var completed = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.NotNull(completed);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, completed.Status);
        Assert.Equal(initial!.GenerationId, completed.GenerationId);
        Assert.Equal(completed.AcceptedCount, completed.VectorCount);
        Assert.Equal(0, completed.ReviewCount);
        Assert.Equal(completed.GenerationId, await ReadActiveGenerationAsync(options, anchor.AnchorId));
        var acceptedCandidates = await materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                ReferenceMaterializationCandidateDecisions.Accepted),
            CancellationToken.None);
        Assert.Contains(acceptedCandidates.Items, candidate => candidate.CandidateId == reviewCandidate.CandidateId);
    }

    [Fact]
    public async Task SemanticSearchUsesOnlyTheActiveGenerationVectorIndexWithoutLexicalPrefilter()
    {
        var options = CreateOptions();
        var (anchor, status, vec) = await CreateCompletedGenerationAsync(options);
        var query = "绝不重复的检索意图";
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var results = await search.SearchAsync(anchor.AnchorId, query, maxResults: 10, CancellationToken.None);

        Assert.NotEmpty(results);
        Assert.All(results, result =>
        {
            Assert.Equal(status.GenerationId, result.Material.GenerationId);
            Assert.DoesNotContain(query, result.Material.Text, StringComparison.Ordinal);
            Assert.InRange(result.VectorScore, 0, 1);
        });
        Assert.NotNull(vec.LastSearchRequest);
        Assert.Equal(
            SqliteVecTableProvisioner.BuildReferenceMaterializationVectorTableName(status.GenerationId, 8),
            vec.LastSearchRequest!.TableName);
        Assert.Equal(8, vec.LastSearchRequest.Dimensions);
    }

    [Fact]
    public async Task SemanticSearchFusesIndependentLexicalStructuredTechniqueAndVectorRoutes()
    {
        var options = CreateOptions();
        var (anchor, status, vec) = await CreateCompletedGenerationAsync(
            options,
            "# 第一章\n\nlexicaltoken sets the scene.\n\n# 第二章\n\nlexicaltoken turns the pressure.");
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var results = await search.SearchAsync(anchor.AnchorId, "lexicaltoken reveal subtext", maxResults: 10, CancellationToken.None);

        Assert.NotEmpty(results);
        Assert.All(results, result =>
        {
            Assert.Equal(status.GenerationId, result.Material.GenerationId);
            Assert.NotNull(result.ScoreComponents);
            Assert.True(result.ScoreComponents!.ContainsKey("semantic"));
            Assert.True(result.ScoreComponents.ContainsKey("lexical"));
            Assert.True(result.ScoreComponents.ContainsKey("structured"));
            Assert.True(result.ScoreComponents.ContainsKey("technique"));
            Assert.True(result.ScoreComponents.ContainsKey("quality"));
            Assert.True(result.ScoreComponents.ContainsKey("fused"));
        });
        Assert.Contains(results, result => result.ScoreComponents!["lexical"] > 0);
        Assert.Contains(results, result => result.ScoreComponents!["structured"] > 0);
        Assert.Contains(results, result => result.ScoreComponents!["technique"] > 0);
    }

    [Fact]
    public async Task RerankAppliesAfterMaterialFusionAndKeepsOriginalScores()
    {
        var options = CreateOptions();
        var (anchor, status, vec) = await CreateCompletedGenerationAsync(options,
            "# 第一章\n\n雨声压住窗沿，门外响起第三次敲门。\n\n# 第二章\n\n雨声停下后，屋里更安静了。");
        var handler = new RerankTests.RankingHandler();
        using var service = new RerankService(options, handler);
        var search = new SqliteReferenceMaterializationSemanticSearch(options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8), vec, service);
        var before = await search.SearchAsync(anchor.AnchorId, "雨声", 10, default);
        Assert.True(before.Count > 1);
        await service.SaveConfigAsync(RerankTests.Online with { Candidates = 10, ReturnCount = 1 }, default);
        var hit = Assert.Single(await search.SearchAsync(anchor.AnchorId, "雨声", 10, default));
        Assert.Equal(before.Select(h => h.Material.Text), handler.Documents);
        Assert.Equal(status.GenerationId, hit.Material.GenerationId);
        Assert.Equal(before[^1].Material.MaterialId, hit.Material.MaterialId);
        Assert.Equal(before[^1].VectorScore, hit.VectorScore);
        Assert.Equal(before[^1].ScoreComponents!["fused"], hit.ScoreComponents!["fused"]);
        Assert.Equal((before.Count - 1) * 0.01, hit.ScoreComponents["rerank"]);
    }

    [Fact]
    public async Task SemanticSearchUsesTheLexicalRouteForShortChineseTerms()
    {
        var options = CreateOptions();
        var (anchor, _, vec) = await CreateCompletedGenerationAsync(
            options,
            "# 第一章\n\n雨声压住窗沿，门外响起第三次敲门。\n\n# 第二章\n\n雨声停下后，屋里更安静了。");
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var results = await search.SearchAsync(anchor.AnchorId, "雨声", maxResults: 10, CancellationToken.None);

        Assert.NotEmpty(results);
        Assert.Contains(results, result => result.ScoreComponents!["lexical"] > 0);
    }

    [Fact]
    public async Task SemanticSearchRejectsAnActiveEmbeddingConfigurationThatDriftedFromTheGeneration()
    {
        var options = CreateOptions();
        var (anchor, _, vec) = await CreateCompletedGenerationAsync(options);
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "different-provider", "https://example.invalid", "key", "different-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var exception = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await search.SearchAsync(anchor.AnchorId, "检索意图", maxResults: 10, CancellationToken.None));

        Assert.Equal(ReferenceMaterializationErrorCodes.EmbeddingHealthCheckFailed, exception.ErrorCode);
        Assert.Null(vec.LastSearchRequest);
    }

    [Fact]
    public async Task SemanticSearchReportsVectorIndexFailuresInsteadOfReturningFallbackResults()
    {
        var options = CreateOptions();
        var (anchor, _, vec) = await CreateCompletedGenerationAsync(options);
        vec.SearchException = new InvalidOperationException("sqlite-vec is unavailable");
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var exception = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await search.SearchAsync(anchor.AnchorId, "检索意图", maxResults: 10, CancellationToken.None));

        Assert.Equal(ReferenceMaterializationErrorCodes.VectorIndexFailed, exception.ErrorCode);
        Assert.NotNull(vec.LastSearchRequest);
    }

    [Fact]
    public async Task ActiveMaterialQueriesRejectAGenerationFromThePreviousQualifierSchema()
    {
        var options = CreateOptions();
        var (anchor, status, vec) = await CreateCompletedGenerationAsync(options);
        await SetQualifierVersionAsync(options, status.RunId, "material-qualifier-v1");
        var service = new SqliteReferenceMaterializationService(options);
        var search = new SqliteReferenceMaterializationSemanticSearch(
            options,
            new ReferenceCorpusDatabasePathResolver(options),
            new FixedEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "embedding-provider", "https://example.invalid", "key", "embedding-model", 8, null)),
            new FixedEmbeddingClient(dimensions: 8),
            vec);

        var listed = await service.ListActiveMaterialsAsync(
            new ListActiveReferenceMaterializationMaterialsPayload(anchor.NovelId, anchor.AnchorId, 1, 20),
            CancellationToken.None);
        var exception = await Assert.ThrowsAsync<ReferenceMaterializationException>(async () =>
            await search.SearchAsync(anchor.AnchorId, "检索意图", maxResults: 10, CancellationToken.None));

        Assert.Empty(listed.Items);
        Assert.Equal(0, listed.Total);
        Assert.Equal(ReferenceMaterializationErrorCodes.GenerationIncomplete, exception.ErrorCode);
    }

    [Fact]
    public async Task WorkerFailsTheCurrentBatchAndLeavesLaterBatchesUnclaimedWhenOneChapterFails()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "test-materialization-failing-worker");

        var processed = await worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);

        Assert.True(processed);
        Assert.Equal(ReferenceMaterializationRunStates.Failed, status?.Status);
        Assert.Equal(ReferenceMaterializationErrorCodes.LlmRequestFailed, status?.LastErrorCode);
        Assert.All(progress.Items.Where(item => item.BatchIndex == 0), item =>
            Assert.Equal(ReferenceMaterializationChapterStates.Failed, item.Status));
        var later = Assert.Single(progress.Items, item => item.BatchIndex == 1);
        Assert.Equal(ReferenceMaterializationChapterStates.Pending, later.Status);
        Assert.Equal(0, later.CandidateCount);
    }

    [Fact]
    public async Task WorkerFailsTheRunWhenAnOverlongParagraphCannotBeSplitSafely()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(
            options,
            chapterCount: 2,
            sourceOverride: "# 第一章\n\n" + new string('叙', 1_201) + "\n\n# 第二章\n\n正常正文。\n");
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new RecordingAcceptingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "test-materialization-overlong-candidate-worker");

        Assert.True(await worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None));

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Failed, status?.Status);
        Assert.Equal(ReferenceMaterializationErrorCodes.CandidateWindowInvalid, status?.LastErrorCode);
    }

    [Fact]
    public async Task ExpiredLeaseReclaimKeepsPersistedExtractionOfEmbeddingChapter()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // 中断点：第 1 章提取已持久化（embedding 阶段），租约随后过期。
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "interrupted-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        var work = await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None);
        Assert.NotNull(work);
        await store.PersistChapterExtractionAsync(
            run.RunId,
            1,
            new ReferenceChapterExtractionResult(
            [
                new ReferenceChapterExtractedMaterial(
                    "他推门而入，屋里安静得能听见雨声。",
                    ReferenceMaterializationCandidateTypes.Passage,
                    new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                    new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                    0.9,
                    ["worldbuilding"]),
            ]),
            CancellationToken.None);
        await MarkLeaseExpiredAsync(options, run.RunId);

        // 回收：embedding 章节的提取成果（候选 + 状态）必须原样保留，不再打回 pending 重新提取。
        var reclaimed = await store.ClaimCurrentBatchAsync(run.RunId, "recovery-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(reclaimed);
        var chapter1 = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        var embeddingChapter = Assert.Single(chapter1.Items, item => item.ChapterIndex == 1);
        Assert.True(
            embeddingChapter.Status == ReferenceMaterializationChapterStates.Embedding,
            $"c1 status after reclaim: {embeddingChapter.Status}");
        var c1Candidates = await splitService.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId, anchor.AnchorId, run.RunId, "accepted"), CancellationToken.None);
        Assert.NotEmpty(c1Candidates.Items);
        Assert.Equal(1, embeddingChapter.CandidateCount);
        Assert.Equal(1, embeddingChapter.AcceptedCount);
        await store.ReleaseBatchLeaseAsync(reclaimed, CancellationToken.None);

        // 恢复 worker 从嵌入续跑（extractor 不被再次调用），整本完成。
        var extractor = new StubChapterMaterialExtractor([]);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "lease-recovery-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, run.RunId, maxPumps: 12);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.True(
            status?.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status?.Status}, error={status?.LastErrorCode}:{status?.LastErrorMessage}; chapters=" +
            string.Join(";", (await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None))
                .Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}:{item.VectorCount}")));
        var allChapters = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        Assert.True(
            status?.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status?.Status}, error={status?.LastErrorCode}:{status?.LastErrorMessage}; chapters=" +
            string.Join(";", allChapters.Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}:{item.VectorCount}")));
        Assert.DoesNotContain(extractor.Requests, request => request.ChapterIndex == 1);
    }

    [Fact]
    public async Task ExpiredLeaseReclaimKeepsRoundDecisionsAndResumesWithoutRepayingFinishedRounds()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // 中断点：第 1 章第 1 趟已落库（判定已算完），章节停在 llm_qualifying，租约随后过期。
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "interrupted-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        Assert.NotNull(await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None));
        await store.SaveExtractionPlanAsync(run.RunId, 1, SceneRounds(), CancellationToken.None);
        await store.PersistExtractionRoundAsync(run.RunId, 1, PassageMaterials(), CancellationToken.None);
        await store.AdvanceExtractionRoundAsync(run.RunId, 1, CancellationToken.None);
        await MarkLeaseExpiredAsync(options, run.RunId);

        // 回收：已付趟的判定必须原样保留——分趟路径不会再跑 qualifier 重算，
        // 打回 pending 等于永久丢失判定（章节会以 0 接纳 0 向量"完成"）。
        // 向量行照旧被清掉，由嵌入阶段重建。
        var reclaimed = await store.ClaimCurrentBatchAsync(run.RunId, "recovery-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(reclaimed);
        var keptAccepted = await splitService.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId, anchor.AnchorId, run.RunId, ReferenceMaterializationCandidateDecisions.Accepted),
            CancellationToken.None);
        Assert.Equal(2, keptAccepted.Items.Count);

        // 回收把章节计数清零、判定保留：重放一趟落库必须整表重算计数，实时进度不能
        // 停在 0（旧写法按"新增行"累加，重放时一行都不新增，UI 会一直显示候选 0）。
        await store.PersistExtractionRoundAsync(run.RunId, 1, PassageMaterials(), CancellationToken.None);
        var replayed = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        var replayedChapter = Assert.Single(replayed.Items, item => item.ChapterIndex == 1);
        Assert.Equal(2, replayedChapter.CandidateCount);
        Assert.Equal(2, replayedChapter.DecidedCount);
        await store.ReleaseBatchLeaseAsync(reclaimed, CancellationToken.None);

        var extractor = new StubChapterMaterialExtractor(PassageMaterials());
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "round-reclaim-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, run.RunId, maxPumps: 12);

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        var chapters = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        var chapter1 = Assert.Single(chapters.Items, item => item.ChapterIndex == 1);
        Assert.NotNull(status);
        Assert.True(
            status.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status.Status}, error={status.LastErrorCode}:{status.LastErrorMessage}; chapters=" +
            string.Join(";", chapters.Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}/{item.VectorCount}")));
        Assert.Equal(2, chapter1.AcceptedCount);
        Assert.Equal(2, chapter1.VectorCount);
        // 已完成的第 1 趟不重复请求模型：第 1 章只补跑第 2 趟。
        Assert.Single(extractor.RoundRequests, request => request.ChapterIndex == 1);
    }

    [Fact]
    public async Task LostExtractionDecisionsAreRequalifiedWithoutRepayingFinishedRounds()
    {
        var options = CreateOptions();
        var fixture = await CreateExtractionRunFixtureAsync(options);
        var store = fixture.Store;

        // 老版本留下的坏状态：趟次游标已到底，但候选判定被租约回收打回 pending。
        // 按游标续跑等于零趟不跑，章节会以"候选 2 / 接纳 0 / 向量 0"完成。
        var claim = await store.ClaimCurrentBatchAsync(fixture.RunId, "corrupt-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        Assert.NotNull(await store.BeginChapterExtractionAsync(fixture.RunId, 1, CancellationToken.None));
        await store.SaveExtractionPlanAsync(fixture.RunId, 1, SceneRounds(), CancellationToken.None);
        await store.PersistExtractionRoundAsync(fixture.RunId, 1, PassageMaterials(), CancellationToken.None);
        await store.AdvanceExtractionRoundAsync(fixture.RunId, 1, CancellationToken.None);
        await store.AdvanceExtractionRoundAsync(fixture.RunId, 1, CancellationToken.None);
        await MarkExtractionCandidatesPendingAsync(options, fixture.RunId, 1);
        await store.ReleaseBatchLeaseAsync(claim, CancellationToken.None);

        // 游标不回卷：pending 行归判定阶段所有，重跑趟等于把已付的模型费再付一遍。
        var plan = await store.ReadExtractionPlanAsync(fixture.RunId, 1, CancellationToken.None);
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.RoundIndex);

        var extractor = new StubChapterMaterialExtractor(PassageMaterials());
        var qualifier = new RecordingAcceptingQualifier();
        var worker = new ReferenceMaterializationWorker(
            fixture.Resolver,
            qualifier,
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(fixture.Resolver, new RecordingVecProvisioner()),
            workerId: "requalify-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, fixture.RunId, maxPumps: 12);

        var status = await store.GetAsync(fixture.RunId, CancellationToken.None);
        var chapters = await store.ListChapterProgressAsync(fixture.RunId, 1, 10, CancellationToken.None);
        var chapter1 = Assert.Single(chapters.Items, item => item.ChapterIndex == 1);
        Assert.NotNull(status);
        Assert.True(
            status.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status.Status}, error={status.LastErrorCode}:{status.LastErrorMessage}; chapters=" +
            string.Join(";", chapters.Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}/{item.VectorCount}")));
        Assert.Equal(2, chapter1.CandidateCount);
        Assert.Equal(2, chapter1.AcceptedCount);
        Assert.Equal(2, chapter1.VectorCount);
        // 修复只补判定：第 1 章一趟都不重跑，两条丢失判定由模型重新打分。
        Assert.DoesNotContain(extractor.RoundRequests, request => request.ChapterIndex == 1);
        Assert.True(qualifier.InvocationCount >= 1);
    }

    [Fact]
    public async Task ConfirmedExtractionCandidateIsRequalifiedOnResumeWithoutRepayingRounds()
    {
        var options = CreateOptions();
        var fixture = await CreateExtractionRunFixtureAsync(options);
        var firstPass = await RunPassExtractionToCompletionAsync(fixture, MixedConfidenceMaterials(), "confirm-pass-worker");
        Assert.Equal(ReferenceMaterializationRunStates.Completed, firstPass.Status.Status);
        Assert.Equal(1, firstPass.Chapter1.AcceptedCount);
        Assert.Equal(1, firstPass.Chapter1.ReviewCount);
        var reviewCandidate = Assert.Single((await fixture.Materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                ReferenceMaterializationCandidateDecisions.ReviewRequired),
            CancellationToken.None)).Items);

        var reviewed = await fixture.Materialization.ReviewMaterializationCandidateAsync(
            new ReviewReferenceMaterializationCandidatePayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                reviewCandidate.CandidateId,
                ReferenceMaterializationCandidateReviewActions.Confirm,
                reviewCandidate.RowVersion),
            CancellationToken.None);
        Assert.True(reviewed.RequalificationQueued);
        Assert.Equal(ReferenceMaterializationCandidateDecisions.Pending, reviewed.Decision);

        // 恢复：确认过的候选由判定阶段补打分并重新嵌入，提取一趟都不重跑——
        // 重跑会让模型用新判定覆盖人工结论，还把 6 种类型的模型费再付一遍。
        var extractor = new StubChapterMaterialExtractor(MixedConfidenceMaterials());
        var qualifier = new RecordingAcceptingQualifier();
        var worker = new ReferenceMaterializationWorker(
            fixture.Resolver,
            qualifier,
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(fixture.Resolver, new RecordingVecProvisioner()),
            workerId: "confirm-resume-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, fixture.RunId, maxPumps: 12);

        var status = await fixture.Store.GetAsync(fixture.RunId, CancellationToken.None);
        var chapters = await fixture.Store.ListChapterProgressAsync(fixture.RunId, 1, 10, CancellationToken.None);
        var chapter1 = Assert.Single(chapters.Items, item => item.ChapterIndex == 1);
        Assert.NotNull(status);
        Assert.True(
            status.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status.Status}, error={status.LastErrorCode}:{status.LastErrorMessage}; chapters=" +
            string.Join(";", chapters.Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}/{item.VectorCount}")));
        Assert.Equal(2, chapter1.AcceptedCount);
        Assert.Equal(2, chapter1.VectorCount);
        Assert.Equal(0, chapter1.ReviewCount);
        Assert.DoesNotContain(extractor.RoundRequests, request => request.ChapterIndex == 1);
        Assert.True(qualifier.InvocationCount >= 1);
        // 同代次继续：复核不新起一代材料，确认的候选晋升进原有代次。
        Assert.Equal(firstPass.Status.GenerationId, status.GenerationId);
        var accepted = await fixture.Materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                ReferenceMaterializationCandidateDecisions.Accepted),
            CancellationToken.None);
        Assert.Contains(accepted.Items, item => item.CandidateId == reviewCandidate.CandidateId);
    }

    [Fact]
    public async Task AdjustedReviewBoundarySurvivesRequalificationWithoutModelRecut()
    {
        var options = CreateOptions();
        var fixture = await CreateExtractionRunFixtureAsync(options);
        await RunPassExtractionToCompletionAsync(fixture, MixedConfidenceMaterials(), "boundary-pass-worker");
        var reviewCandidate = Assert.Single((await fixture.Materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                ReferenceMaterializationCandidateDecisions.ReviewRequired),
            CancellationToken.None)).Items);
        var originalSpan = Assert.Single(reviewCandidate.SourceSpans);
        var adjusted = new ReferenceMaterializationCandidateSourceSpanPayload(
            originalSpan.NodeId,
            originalSpan.Start,
            originalSpan.End - 3);

        await fixture.Materialization.ReviewMaterializationCandidateAsync(
            new ReviewReferenceMaterializationCandidatePayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                reviewCandidate.CandidateId,
                ReferenceMaterializationCandidateReviewActions.AdjustBoundary,
                reviewCandidate.RowVersion,
                [adjusted]),
            CancellationToken.None);

        // 判定桩会把证据重切成"去掉尾部 3 字"：人工边界若被覆盖，长度对不上。
        var qualifier = new ReshapingAcceptingQualifier();
        var worker = new ReferenceMaterializationWorker(
            fixture.Resolver,
            qualifier,
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(fixture.Resolver, new RecordingVecProvisioner()),
            workerId: "boundary-resume-worker",
            chapterMaterialExtractor: new StubChapterMaterialExtractor(MixedConfidenceMaterials()));
        await DrainRunAsync(worker, fixture.RunId, maxPumps: 12);

        var status = await fixture.Store.GetAsync(fixture.RunId, CancellationToken.None);
        Assert.NotNull(status);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, status.Status);
        Assert.True(qualifier.InvocationCount >= 1);
        var accepted = await fixture.Materialization.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                fixture.Anchor.NovelId,
                fixture.Anchor.AnchorId,
                fixture.RunId,
                ReferenceMaterializationCandidateDecisions.Accepted),
            CancellationToken.None);
        var reviewed = Assert.Single(accepted.Items, item => item.CandidateId == reviewCandidate.CandidateId);
        Assert.Equal(adjusted.Start, Assert.Single(reviewed.SourceSpans).Start);
        Assert.Equal(adjusted.End, Assert.Single(reviewed.SourceSpans).End);
        Assert.Equal(reviewCandidate.TextPreview[..^3], reviewed.TextPreview);
    }

    [Fact]
    public async Task UndecidedCandidatesBlockPromotionInsteadOfActivatingEmptyGeneration()
    {
        var options = CreateOptions();
        var fixture = await CreateExtractionRunFixtureAsync(options);
        var firstPass = await RunPassExtractionToCompletionAsync(fixture, MixedConfidenceMaterials(), "guard-pass-worker");
        Assert.Equal(1, firstPass.Chapter1.AcceptedCount);

        // 历史损坏形态：章节早已 completed，判定却被抹回 pending，进度计数看起来正常。
        await MarkExtractionCandidatesPendingAsync(options, fixture.RunId, 1);
        await ReopenRunForPromotionAsync(options, fixture.RunId);

        Assert.False(await fixture.Store.PromoteIfReadyAsync(fixture.RunId, CancellationToken.None));
        var status = await fixture.Store.GetAsync(fixture.RunId, CancellationToken.None);
        Assert.NotNull(status);
        Assert.Equal(ReferenceMaterializationRunStates.Failed, status.Status);
        Assert.Equal(ReferenceMaterializationErrorCodes.GenerationIncomplete, status.LastErrorCode);
        Assert.Contains("未判定", status.LastErrorMessage ?? string.Empty);
    }

    private sealed record ExtractionRunFixture(
        SqliteReferenceMaterializationService Materialization,
        SqliteReferenceMaterializationRunStore Store,
        ReferenceCorpusDatabasePathResolver Resolver,
        ReferenceAnchorPayload Anchor,
        string RunId);

    // 分趟提取用的运行夹具：两章来源 + 已确认切分 + 预检通过后的材料化入队。
    private async ValueTask<ExtractionRunFixture> CreateExtractionRunFixtureAsync(AppInitializationOptions options,
        string? chapterText = null)
    {
        var anchor = await CreateRegisteredSourceAnchorAsync(options, chapterText);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4 + (chapterText?.Count(c => c == '\n') ?? 0));
        await service.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        return new ExtractionRunFixture(service, new SqliteReferenceMaterializationRunStore(resolver), resolver, anchor, run.RunId);
    }

    // 跑完整趟流水线到 completed：判定模型一次都不该被调用，用必抛的桩守住这一点。
    private static async ValueTask<(ReferenceMaterializationChapterProgressPayload Chapter1, ReferenceMaterializationStatusPayload Status)>
        RunPassExtractionToCompletionAsync(
            ExtractionRunFixture fixture,
            IReadOnlyList<ReferenceChapterExtractedMaterial> materials,
            string workerId)
    {
        var worker = new ReferenceMaterializationWorker(
            fixture.Resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(fixture.Resolver, new RecordingVecProvisioner()),
            workerId,
            chapterMaterialExtractor: new StubChapterMaterialExtractor(materials));
        await DrainRunAsync(worker, fixture.RunId, maxPumps: 12);
        var status = await fixture.Store.GetAsync(fixture.RunId, CancellationToken.None);
        var chapters = await fixture.Store.ListChapterProgressAsync(fixture.RunId, 1, 10, CancellationToken.None);
        return (
            Assert.Single(chapters.Items, item => item.ChapterIndex == 1),
            status ?? throw new InvalidOperationException("Materialization run disappeared."));
    }

    // 两趟划分六种章节提取类型（与规划侧校验同形）。
    private static List<ReferenceChapterExtractionRound> SceneRounds() =>
    [
        new(
            [
                ReferenceMaterializationCandidateTypes.Passage,
                ReferenceMaterializationCandidateTypes.DialogueExchange,
                ReferenceMaterializationCandidateTypes.ActionReaction,
            ],
            "scene kinds"),
        new(
            [
                ReferenceMaterializationCandidateTypes.Emotion,
                ReferenceMaterializationCandidateTypes.Hook,
                ReferenceMaterializationCandidateTypes.Payoff,
            ],
            "beat kinds"),
    ];

    private static List<ReferenceChapterExtractedMaterial> PassageMaterials() =>
    [
        new(
            "他推门而入，屋里安静得能听见雨声。",
            ReferenceMaterializationCandidateTypes.Passage,
            new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
            new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
            0.9,
            ["worldbuilding"]),
        new(
            "雨声压住窗沿，他想起昨夜的电话。",
            ReferenceMaterializationCandidateTypes.Emotion,
            new ReferenceMaterializationQualificationTags([], [], [], []),
            new ReferenceMaterializationQualityScores(0.8, 0.6, 0.7, 0.5, 0.6, 0.4),
            0.8,
            []),
    ];

    // 分趟落库即定判定：一条高置信直接接纳，一条低置信进复核队列。
    private static List<ReferenceChapterExtractedMaterial> MixedConfidenceMaterials() =>
    [
        new(
            "他推门而入，屋里安静得能听见雨声。",
            ReferenceMaterializationCandidateTypes.Passage,
            new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
            new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
            0.9,
            ["worldbuilding"]),
        new(
            "雨声压住窗沿，他想起昨夜的电话。",
            ReferenceMaterializationCandidateTypes.Emotion,
            new ReferenceMaterializationQualificationTags([], [], [], []),
            new ReferenceMaterializationQualityScores(0.4, 0.3, 0.4, 0.2, 0.3, 0.2),
            0.3,
            []),
    ];

    // 直写老版本的损坏形态：判定被打回 pending、来源冒充窗口构建器、置信度清空。
    private static async ValueTask MarkExtractionCandidatesPendingAsync(
        AppInitializationOptions options,
        string runId,
        int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_material_candidates
            SET decision = $pending,
                decision_origin = 'candidate_window_builder',
                quality_score = NULL,
                confidence = NULL,
                row_version = row_version + 1
            WHERE run_id = $run_id
              AND candidate_key LIKE 'chapter-extract:' || $chapter_index || ':%';
            """;
        command.Parameters.AddWithValue("$pending", ReferenceMaterializationCandidateDecisions.Pending);
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        Assert.Equal(2, await command.ExecuteNonQueryAsync(CancellationToken.None));
    }

    // 直写"整轮已收尾、等待晋升"的运行形态，用来单独验证晋升守卫。
    private static async ValueTask ReopenRunForPromotionAsync(AppInitializationOptions options, string runId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_materialization_runs
            SET status = $running, current_batch_index = NULL, completed_at = NULL, activated_at = NULL
            WHERE run_id = $run_id;
            """;
        command.Parameters.AddWithValue("$running", ReferenceMaterializationRunStates.Running);
        command.Parameters.AddWithValue("$run_id", runId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(CancellationToken.None));
    }

    [Fact]
    public async Task WorkerStartupSweepExpiresOnlyLeasesOfDeadProcesses()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);

        // 模拟崩溃残留：死进程 PID 持有未过期租约；活进程（本测试进程）持有一份对照。
        var deadClaim = await store.ClaimCurrentBatchAsync(
            run.RunId,
            $"materialization-worker:99999999:{Guid.NewGuid():N}",
            TimeSpan.FromMinutes(30),
            CancellationToken.None);
        Assert.NotNull(deadClaim);

        // 直接调用清扫（不启动泵循环）：StartAsync 会随即开跑真实处理，
        // 与测试的目录清理赛跑。
        var sweepTest = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()));
        await sweepTest.ExpireLeasesOfDeadWorkersAsync(CancellationToken.None);
        await sweepTest.DisposeAsync();

        // 死进程租约被启动清扫立即过期：无需等 30 分钟自然过期即可回收。
        var reclaimed = await store.ClaimCurrentBatchAsync(
            run.RunId,
            $"materialization-worker:{Environment.ProcessId}:{Guid.NewGuid():N}",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        Assert.NotNull(reclaimed);
        await store.ReleaseBatchLeaseAsync(reclaimed, CancellationToken.None);

        // workerId 解析：标准格式可解析，自定义格式不判定。
        Assert.True(ReferenceMaterializationWorker.TryParseWorkerProcessId(
            $"materialization-worker:123:abc", out var parsed));
        Assert.Equal(123, parsed);
        Assert.False(ReferenceMaterializationWorker.TryParseWorkerProcessId("custom-worker", out _));
    }

    [Fact]
    public async Task ClaimReclaimsAnExpiredLeaseAndResetsOnlyTheCurrentIncompleteBatch()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var firstClaim = await store.ClaimCurrentBatchAsync(
            run.RunId,
            "expired-owner",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        Assert.NotNull(firstClaim);
        await store.BuildCandidatesForChapterAsync(run.RunId, firstClaim!.ChapterIndexes[0], CancellationToken.None);
        await MarkLeaseExpiredAsync(options, run.RunId);

        var reclaimed = await store.ClaimCurrentBatchAsync(
            run.RunId,
            "recovery-owner",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var pendingCandidates = await splitService.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                ReferenceMaterializationCandidateDecisions.Pending),
            CancellationToken.None);

        Assert.NotNull(reclaimed);
        // 批冻结：过期租约只重置被中断的那一批（批 0 = 前 Concurrent 章），
        // 后续批不受影响——这正是"只重置当前未完成批"的语义。
        var batchSize = ReferenceMaterializationBatchSizes.Concurrent;
        Assert.Equal(Enumerable.Range(1, batchSize).ToArray(), reclaimed!.ChapterIndexes);
        Assert.NotEmpty(pendingCandidates.Items);
        Assert.All(pendingCandidates.Items, item =>
        {
            Assert.Empty(item.Tags.NarrativeFunctions);
            Assert.Empty(item.Tags.Techniques);
        });
        Assert.All(progress.Items.Where(item => item.BatchIndex == 0), item =>
        {
            Assert.Equal(ReferenceMaterializationChapterStates.Pending, item.Status);
            Assert.Equal(0, item.CandidateCount);
            Assert.Equal(0, item.DecidedCount);
            Assert.Equal(0, item.VectorCount);
        });
        var later = Assert.Single(progress.Items, item => item.BatchIndex == 1);
        Assert.Equal(ReferenceMaterializationChapterStates.Pending, later.Status);
    }

    [Fact]
    public async Task FailChapterAsyncMarksOnlyTheNamedChapterAndKeepsTheBatchAlive()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var claim = await store.ClaimCurrentBatchAsync(
            run.RunId, "isolation-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        Assert.Equal(5, claim!.ChapterIndexes.Count);

        await store.FailChapterAsync(claim, 3, "test_failure", "章节 3 故意失败", CancellationToken.None);

        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var failed = Assert.Single(progress.Items, item =>
            item.Status == ReferenceMaterializationChapterStates.Failed);
        Assert.Equal(3, failed.ChapterIndex);
        Assert.Equal("test_failure", failed.LastErrorCode);

        // 同批其余章不受牵连——这正是"一章失败判死整批"的反面。
        Assert.All(
            progress.Items.Where(item => item.ChapterIndex != 3),
            item => Assert.Equal(ReferenceMaterializationChapterStates.Pending, item.Status));

        // run 未被终结：仍可继续推进，失败章等着被重做。
        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Running, status?.Status);

        // 租约保留：批内其余章还能在同一租约下继续跑（别的 worker 抢不走）。
        var contended = await store.ClaimCurrentBatchAsync(
            run.RunId, "another-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Null(contended);
    }

    [Fact]
    public async Task ConcurrentBatchAttemptsEveryChapterEvenWhenAllOfThemFail()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "test-materialization-worker");

        await worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None);

        // 批 0 的 5 章各自独立失败并被记录，而不是"第一章失败就整批停摆"。
        // 这是章级失败隔离在并发下的可观测效果。
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        var batch = progress.Items.Where(item => item.BatchIndex == 0).ToArray();
        Assert.Equal(5, batch.Length);
        Assert.All(batch, item =>
            Assert.Equal(ReferenceMaterializationChapterStates.Failed, item.Status));
        Assert.All(batch, item => Assert.False(string.IsNullOrEmpty(item.LastErrorCode)));
    }

    [Fact]
    public async Task RebatchRegroupsOnlyChaptersThatHaveNotStarted()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 12);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(12));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);

        // 建 run 时按批大小 5 分组：12 章 → 批 0/1/2。
        var before = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 20, CancellationToken.None);
        Assert.Equal(3, before.Items.Max(item => item.BatchIndex) + 1);

        var result = await store.RebatchPendingChaptersAsync(run.RunId, 10, CancellationToken.None);

        // 全部章节都还没开始，故 12 章整体重排成 2 批。
        Assert.True(result.Applied);
        Assert.Equal(12, result.RebatchedChapters);
        Assert.Equal(2, result.AddedBatches);

        var after = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 20, CancellationToken.None);
        // 新批号从原最大批号 +1 起算，不与旧分组撞号。
        Assert.All(after.Items.Take(10), item => Assert.Equal(3, item.BatchIndex));
        Assert.All(after.Items.Skip(10), item => Assert.Equal(4, item.BatchIndex));

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(10, status?.ChapterBatchSize);
    }

    [Fact]
    public async Task RebatchAcceptsAnyBatchSizeInTheAdjustableRange()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 12);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(12));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);

        // 滑块给到 1-5，其中 2/3/4 过去被 schema 白名单拒绝；约束移除后必须都可用。
        foreach (var size in new[] { 2, 3, 4 })
        {
            var result = await store.RebatchPendingChaptersAsync(run.RunId, size, CancellationToken.None);
            Assert.True(result.Applied, $"批大小 {size} 应当可用。");
            Assert.Equal(12, result.RebatchedChapters);
            Assert.Equal((12 + size - 1) / size, result.AddedBatches);
        }
    }

    [Fact]
    public async Task RebatchRejectsABatchSizeOutsideTheAdjustableRange()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);

        // 白名单已移除，但边界仍然要守：0 无意义，11 超出可调上界。
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.RebatchPendingChaptersAsync(run.RunId, 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.RebatchPendingChaptersAsync(run.RunId, 11, CancellationToken.None));
    }

    [Fact]
    public async Task WorkerHeartbeatKeepsALongRunningBatchLeaseOwnedUntilTheBatchCompletes()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 2);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var qualifier = new BlockingQualifier();
        await using var worker = new ReferenceMaterializationWorker(
            resolver,
            qualifier,
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "heartbeat-owner",
            leaseDuration: TimeSpan.FromMilliseconds(600));

        var processing = worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None).AsTask();
        await qualifier.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(900));
        var contender = await store.ClaimCurrentBatchAsync(
            run.RunId,
            "contending-owner",
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Null(contender);
        qualifier.Release();
        Assert.True(await processing);
    }

    [Fact]
    public async Task ExplicitRetryResetsOnlyTheFailedCurrentBatchAndKeepsTheFrozenGeneration()
    {
        var options = CreateOptions();
        var anchor = await CreateAnchorAsync(options, chapterCount: 6);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("provider", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding-provider", "embedding-model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, FixtureHeadingLines(6));
        await service.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "failing-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        await store.BuildCandidatesForChapterAsync(run.RunId, claim!.ChapterIndexes[0], CancellationToken.None);
        await store.FailCurrentBatchAsync(
            claim,
            ReferenceMaterializationErrorCodes.LlmRequestFailed,
            "Provider timed out.",
            CancellationToken.None);

        var retried = await service.RetryMaterializationAsync(
            new RetryReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, run.RunId),
            CancellationToken.None);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);

        Assert.Equal(1, preflight.CallCount);
        Assert.Equal(ReferenceMaterializationRunStates.Running, retried.Status);
        Assert.Equal(run.GenerationId, retried.GenerationId);
        Assert.All(progress.Items.Where(item => item.BatchIndex == 0), item =>
            Assert.Equal(ReferenceMaterializationChapterStates.Pending, item.Status));
        var later = Assert.Single(progress.Items, item => item.BatchIndex == 1);
        Assert.Equal(ReferenceMaterializationChapterStates.Pending, later.Status);
        Assert.Equal(0, later.CandidateCount);
    }

    [Fact]
    public async Task WorkerSplitsLargeChapterQualificationIntoBoundedModelBatches()
    {
        var options = CreateOptions();
        var repeated = string.Join(
            "\n\n",
            Enumerable.Range(1, 41).Select(index => $"“第{index}次别开门。”她把钥匙攥进掌心，门外响起第三次敲门，她仍没有回答。"));
        var anchor = await CreateAnchorAsync(
            options,
            chapterCount: 2,
            sourceOverride: $"# 第一章\n\n{repeated}\n\n# 第二章\n\n她终于说出了真相。\n");
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5 + repeated.Count(c => c == '\n'));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var qualifier = new RecordingAcceptingQualifier();
        var worker = new ReferenceMaterializationWorker(
            resolver,
            qualifier,
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "test-materialization-batch-worker");

        await DrainRunAsync(worker, run.RunId);
        var progress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);

        Assert.True(qualifier.InvocationCount >= 3);
        Assert.InRange(qualifier.MaximumCandidateBatchSize, 1, ReferenceMaterializationChatCompletionQualifier.MaxCandidatesPerRequest);
        Assert.All(progress.Items, item => Assert.Equal(ReferenceMaterializationChapterStates.Completed, item.Status));
    }

    [Fact]
    public async Task QualificationWorkItemDoesNotReadCandidatesOutsideTheFrozenModelBatch()
    {
        var options = CreateOptions();
        var repeated = string.Join(
            "\n\n",
            Enumerable.Range(1, 40).Select(index => $"第{index}段的冲突在门外持续升级，她把钥匙攥进掌心，没有立刻回答。"));
        var anchor = await CreateAnchorAsync(
            options,
            chapterCount: 2,
            sourceOverride: $"# 第一章\n\n{repeated}\n\n# 第二章\n\n她终于说出了真相。\n");
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5 + repeated.Count(c => c == '\n'));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        await CorruptSixthPendingCandidateEvidenceAsync(options, run.RunId, chapterIndex: 1);

        var work = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);

        Assert.Equal(ReferenceMaterializationChatCompletionQualifier.MaxCandidatesPerRequest, work.Request.Candidates.Count);
    }

    [Fact]
    public async Task QualificationPersistenceDoesNotReadCandidatesOutsideTheFrozenModelBatch()
    {
        var options = CreateOptions();
        var repeated = string.Join(
            "\n\n",
            Enumerable.Range(1, 40).Select(index => $"第{index}段的冲突在门外持续升级，她把钥匙攥进掌心，没有立刻回答。"));
        var anchor = await CreateAnchorAsync(
            options,
            chapterCount: 2,
            sourceOverride: $"# 第一章\n\n{repeated}\n\n# 第二章\n\n她终于说出了真相。\n");
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5 + repeated.Count(c => c == '\n'));
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var store = new SqliteReferenceMaterializationRunStore(new ReferenceCorpusDatabasePathResolver(options));
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        await store.BuildCandidatesForChapterAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        var work = await store.ReadQualificationWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        await CorruptSixthPendingCandidateEvidenceAsync(options, run.RunId, chapterIndex: 1);

        var persisted = await store.PersistQualificationAsync(
            run.RunId,
            chapterIndex: 1,
            new ReferenceMaterializationQualificationResult(work.Request.Candidates.Select(AcceptedDecision).ToArray()),
            CancellationToken.None);

        Assert.Equal(work.Request.Candidates.Count, persisted.DecidedCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task WorkerUsesChapterExtractionAndSkipsHallucinatedExcerptsForRegisteredSources()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // extractor 提供一条逐字摘录 + 一条幻觉摘录；FailingQualifier 若被调用说明走错了管线。
        StubChapterMaterialExtractor extractor = new(
        [
            new ReferenceChapterExtractedMaterial(
                "他推门而入，屋里安静得能听见雨声。",
                ReferenceMaterializationCandidateTypes.Passage,
                new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                0.9,
                ["worldbuilding"]),
            new ReferenceChapterExtractedMaterial(
                "这句摘录在原文中并不存在。",
                ReferenceMaterializationCandidateTypes.Hook,
                new ReferenceMaterializationQualificationTags([], [], [], []),
                new ReferenceMaterializationQualityScores(0.5, 0.5, 0.5, 0.5, 0.5, 0.5),
                0.4,
                []),
        ]);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "chapter-extraction-worker",
            chapterMaterialExtractor: extractor);

        await DrainRunAsync(worker, run.RunId);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.NotNull(status);
        var allProgress = await store.ListChapterProgressAsync(run.RunId, page: 1, size: 10, CancellationToken.None);
        Assert.True(
            status.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status.Status}, error={status.LastErrorCode}:{status.LastErrorMessage}, " +
            string.Join(";", allProgress.Items.Select(item => $"c{item.ChapterIndex}:{item.Status}:{item.CandidateCount}/{item.AcceptedCount}")));
        Assert.Equal(1, status.AcceptedCount);
        Assert.Equal(1, status.VectorCount);
        Assert.Equal(0, status.ReviewCount);
        var candidates = await splitService.ListMaterializationCandidatesAsync(
            new ListReferenceMaterializationCandidatesPayload(
                anchor.NovelId,
                anchor.AnchorId,
                run.RunId,
                ReferenceMaterializationCandidateDecisions.Accepted),
            CancellationToken.None);
        var accepted = Assert.Single(candidates.Items);
        Assert.Equal("他推门而入，屋里安静得能听见雨声。", accepted.TextPreview);
        Assert.Equal("chapter_extraction", accepted.DecisionOrigin);
        // 计划分轮：每章一轮（桩计划为整章单轮），逐轮提取而非一次性提取。
        Assert.Equal(2, extractor.RoundRequests.Count);
    }

    [Fact]
    public async Task WorkerResumesInterruptedEmbeddingChapterWithoutReExtracting()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // 模拟中断点：提取已持久化（章节停在 embedding），嵌入未完成，批次租约已释放。
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "resume-worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        var work = await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None);
        Assert.NotNull(work);
        await store.PersistChapterExtractionAsync(
            run.RunId,
            1,
            new ReferenceChapterExtractionResult(
            [
                new ReferenceChapterExtractedMaterial(
                    "他推门而入，屋里安静得能听见雨声。",
                    ReferenceMaterializationCandidateTypes.Passage,
                    new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                    new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                    0.9,
                    ["worldbuilding"]),
            ]),
            CancellationToken.None);
        await store.ReleaseBatchLeaseAsync(claim, CancellationToken.None);

        // 修复重试：不重新提取（extractor 保持零调用），从嵌入阶段续跑直至整本完成。
        var extractor = new StubChapterMaterialExtractor([]);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "resume-worker-2",
            chapterMaterialExtractor: extractor);
        for (var pump = 0; pump < 5; pump++)
        {
            if (!await worker.ProcessRunOnceAsync(run.RunId, CancellationToken.None))
            {
                break;
            }
        }

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.NotNull(status);
        Assert.True(
            status.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status.Status}, error={status.LastErrorCode}:{status.LastErrorMessage}");
        // 第 1 章停在 embedding 中断后不重新提取（无任何轮请求），只提取第 2 章。
        Assert.DoesNotContain(extractor.RoundRequests, request => request.ChapterIndex == 1);
        var round = Assert.Single(extractor.RoundRequests);
        Assert.Equal(2, round.ChapterIndex);
        Assert.True(status.VectorCount >= 1);
    }

    [Fact]
    public async Task EmbedExactExcerptsInReadingOrder()
    {
        const string chapter = "风里夹着潮气。屋里安静得能听见雨声。雨声压住窗沿，他想起昨夜的电话。";
        var fixture = await CreateExtractionRunFixtureAsync(CreateOptions(), chapter);
        var store = fixture.Store;
        Assert.NotNull(await store.BeginChapterExtractionAsync(fixture.RunId, 1, default));
        string[] excerpts = ["夹着潮气。屋里安静得能听见雨声。雨声压住", "屋里安静得能听见雨声。雨声压住窗沿，", "他想起昨夜的电话"];
        var sample = PassageMaterials()[0];
        var materials = excerpts.Reverse().Select(s => sample with { Excerpt = s }).ToArray();
        await store.PersistChapterExtractionAsync(fixture.RunId, 1, new(materials), default);

        var work = await store.ReadEmbeddingWorkItemAsync(fixture.RunId, 1, default);
        Assert.Equal(excerpts, work.Request.Items.Select(i => i.Text));
        var candidates = await store.ListCandidatesAsync(fixture.RunId, ReferenceMaterializationCandidateDecisions.Accepted, 1, 10, default);
        Assert.Equal(excerpts, candidates.Items.Select(c => c.TextPreview));
    }

    [Fact]
    public async Task PublishOnlyUnambiguousExcerptsAcrossParagraphs()
    {
        const string repeated = "千万别忘记那扇门。";
        // 摘录前和摘录内各有一个 UTF-16 代理对，确保两个端点都按原文代码单元定位。
        const string excerpt = "“船还没来？”\n\n　　“𠮷叔已经走了。”";
        var fixture = await CreateExtractionRunFixtureAsync(CreateOptions(), $"𠮷祥抬头问。{excerpt}她转身。{repeated}{repeated}");
        var sample = PassageMaterials()[0];
        var (_, status) = await RunPassExtractionToCompletionAsync(fixture,
            [sample with { Excerpt = excerpt }, sample with { Excerpt = repeated }], "paragraphs");
        Assert.Equal(ReferenceMaterializationRunStates.Completed, status.Status);
        var active = await fixture.Store.ListActiveMaterialsAsync(fixture.Anchor.AnchorId, 1, 10, null, default);
        Assert.Equal(excerpt, Assert.Single(active.Items).Text);
    }

    [Fact]
    public async Task KeepStrongestExtractionAcrossPasses()
    {
        var fixture = await CreateExtractionRunFixtureAsync(CreateOptions());
        var store = fixture.Store;
        Assert.NotNull(await store.BeginChapterExtractionAsync(fixture.RunId, 1, default));
        var strong = PassageMaterials()[0];
        var weak = MixedConfidenceMaterials()[1] with { Excerpt = strong.Excerpt };
        var lowerQuality = weak with { Confidence = strong.Confidence };
        foreach (var material in new[] { weak, lowerQuality, strong, lowerQuality, weak })
            await store.PersistExtractionRoundAsync(fixture.RunId, 1, [material], default);
        var items = await store.ListCandidatesAsync(fixture.RunId, ReferenceMaterializationCandidateDecisions.Accepted, 1, 10, default);
        var candidate = Assert.Single(items.Items);
        Assert.Equal(strong.MaterialType, candidate.CandidateType);
        Assert.Equal(strong.Confidence, candidate.Confidence);
        Assert.Equal(strong.Excerpt, candidate.TextPreview);
        Assert.Equal(strong.ReasonCodes, candidate.ReasonCodes);
        Assert.Equal(1, candidate.SourceNodeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectChangedChapterBeforeSavingExcerpts(bool emptied)
    {
        var options = CreateOptions();
        var fixture = await CreateExtractionRunFixtureAsync(options);
        Assert.NotNull(await fixture.Store.BeginChapterExtractionAsync(fixture.RunId, 1, default));
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_text_nodes SET text = CASE WHEN $emptied THEN '   ' ELSE replace(text, '昨夜', '明早') END
            WHERE node_type = 'chapter' AND chapter_index = 1 AND anchor_id = $anchor;
            """;
        command.Parameters.AddWithValue("$emptied", emptied);
        command.Parameters.AddWithValue("$anchor", fixture.Anchor.AnchorId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.PersistExtractionRoundAsync(fixture.RunId, 1, PassageMaterials(), default).AsTask());
        command.CommandText = "SELECT COUNT(*) FROM reference_material_candidates WHERE run_id = $run;";
        command.Parameters.AddWithValue("$run", fixture.RunId);
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ReplayedExtractionPreservesManualRejection()
    {
        var fixture = await CreateExtractionRunFixtureAsync(CreateOptions());
        var store = fixture.Store;
        await RunPassExtractionToCompletionAsync(fixture, MixedConfidenceMaterials(), "manual-rejection");
        var review = Assert.Single((await store.ListCandidatesAsync(fixture.RunId,
            ReferenceMaterializationCandidateDecisions.ReviewRequired, 1, 10, default)).Items);
        await store.ReviewCandidateAsync(fixture.RunId, review.CandidateId, ReferenceMaterializationCandidateReviewActions.Reject,
            review.RowVersion, null, default);
        await store.PersistExtractionRoundAsync(fixture.RunId, 1, PassageMaterials(), default);
        var rejected = Assert.Single((await store.ListCandidatesAsync(fixture.RunId,
            ReferenceMaterializationCandidateDecisions.Rejected, 1, 10, default)).Items);
        Assert.Equal(review.CandidateId, rejected.CandidateId);
        Assert.Equal(review.RowVersion + 1, rejected.RowVersion);
        Assert.Equal(review.SourceSpans, rejected.SourceSpans);
    }

    [Fact]
    public async Task ChapterExtractionPersistsVerbatimMaterialsAndSkipsHallucinatedOnes()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);

        // 旧 profile 的孤儿节点在再次入队时被尽力清理（不被候选证据引用即删）。
        var databasePath = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        await using (var orphan = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()))
        {
            await orphan.OpenAsync(CancellationToken.None);
            await using var insert = orphan.CreateCommand();
            insert.CommandText = """
                INSERT INTO reference_text_nodes (
                  node_id, anchor_id, parent_node_id, node_type, sequence_index, depth,
                  chapter_index, start_offset, end_offset, char_len, text_hash, text, created_at)
                VALUES (
                  'split-node:old-profile:c1', $anchor_id, NULL, 'chapter', 1, 1, 1,
                  0, 10, 10, 'orphan', '孤儿节点', '2026-09-07T00:00:00Z');
                """;
            insert.Parameters.AddWithValue("$anchor_id", anchor.AnchorId);
            await insert.ExecuteNonQueryAsync(CancellationToken.None);
        }

        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        await using (var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()))
        {
            await verify.OpenAsync(CancellationToken.None);
            await using var count = verify.CreateCommand();
            count.CommandText = """
                SELECT COUNT(*) FROM reference_text_nodes
                WHERE anchor_id = $anchor_id AND node_id = 'split-node:old-profile:c1';
                """;
            count.Parameters.AddWithValue("$anchor_id", anchor.AnchorId);
            Assert.Equal(0, Convert.ToInt32(await count.ExecuteScalarAsync(CancellationToken.None)));
        }

        var work = await store.BeginChapterExtractionAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        Assert.NotNull(work);
        Assert.Contains("他推门而入", work!.ChapterText, StringComparison.Ordinal);
        var materials = new List<ReferenceChapterExtractedMaterial>
        {
            new(
                "他推门而入，屋里安静得能听见雨声。",
                ReferenceMaterializationCandidateTypes.Passage,
                new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                0.9,
                ["worldbuilding"]),
            new(
                "这句摘录在原文中并不存在。",
                ReferenceMaterializationCandidateTypes.Hook,
                new ReferenceMaterializationQualificationTags([], [], [], []),
                new ReferenceMaterializationQualityScores(0.5, 0.5, 0.5, 0.5, 0.5, 0.5),
                0.4,
                []),
        };
        var persisted = await store.PersistChapterExtractionAsync(run.RunId, chapterIndex: 1, new ReferenceChapterExtractionResult(materials), CancellationToken.None);

        Assert.Equal(1, persisted.CandidateCount);
        Assert.Equal(1, persisted.AcceptedCount);
        Assert.Equal(1, persisted.SkippedCount);
        var embeddingWork = await store.ReadEmbeddingWorkItemAsync(run.RunId, chapterIndex: 1, CancellationToken.None);
        Assert.NotEmpty(embeddingWork.Request.Items);
    }

    [Fact]
    public async Task LegacyRangePlanIsDiscardedAndReplannedWhileKeepingCandidates()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // 模拟 alpha.13 的中断点：第 1 章停在 llm_qualifying，库里是旧格式
        //（字符区间）计划与第 1 轮已落库的候选。
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "alpha13-worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        var work = await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None);
        Assert.NotNull(work);
        await UpdateExtractionPlanRawAsync(
            options,
            run.RunId,
            1,
            """[{"start":0,"end":20,"focus":"chapter segment"},{"start":20,"end":40,"focus":"chapter segment"}]""",
            roundCount: 2,
            roundIndex: 1);
        await store.PersistExtractionRoundAsync(
            run.RunId,
            1,
            [new ReferenceChapterExtractedMaterial(
                "他推门而入，屋里安静得能听见雨声。",
                ReferenceMaterializationCandidateTypes.Passage,
                new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                0.9,
                ["worldbuilding"])],
            CancellationToken.None);
        await store.ReleaseBatchLeaseAsync(claim, CancellationToken.None);

        // 旧格式计划读回应作废：ReadExtractionPlanAsync 返回 null。
        Assert.Null(await store.ReadExtractionPlanAsync(run.RunId, 1, CancellationToken.None));

        // 恢复跑：worker 检测到无（有效）计划即重规划，新计划为类型分组；
        // 已落库候选凭 upsert 幂等保留——不重复计数、不白费。
        var extractor = new StubChapterMaterialExtractor(
        [
            new ReferenceChapterExtractedMaterial(
                "他推门而入，屋里安静得能听见雨声。",
                ReferenceMaterializationCandidateTypes.Passage,
                new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                0.9,
                ["worldbuilding"]),
        ]);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "replan-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, run.RunId, maxPumps: 12);

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, status?.Status);
        var chapters = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        var chapter1 = chapters.Items.Single(item => item.ChapterIndex == 1);
        // 同一摘录重复提取只落一条候选：幂等合并保留旧候选，不重复计数。
        Assert.Equal(1, chapter1.CandidateCount);
        var replanned = await store.ReadExtractionPlanAsync(run.RunId, 1, CancellationToken.None);
        Assert.NotNull(replanned);
        Assert.True(
            replanned!.Rounds.Count > 0 && replanned.Rounds.All(round => round.MaterialTypes.Count > 0),
            "replanned plan must group material kinds, not character ranges");
    }

    [Theory]
    [InlineData("""[{"start":0,"end":20,"focus":"legacy"}]""")]                                     // 旧格式（字符区间）
    [InlineData("""[{"material_types":["emotion"],"focus":"feelings"}]""")]                          // 遗漏五种类型
    [InlineData("""[{"material_types":["passage","passage"],"focus":"dup"}]""")]                     // 重复类型
    [InlineData("""[{"material_types":["transition"],"focus":"legacy kind"}]""")]                    // legacy 窗口类型
    [InlineData("""[{"material_types":[""],"focus":"empty kind"}]""")]                              // 空类型名
    [InlineData("""[{"focus":"missing types"}]""")]                                                  // 缺 material_types
    [InlineData("""[{"material_types":"not-array","focus":"wrong kind"}]""")]                       // 类型非数组
    [InlineData("[]")]                                                                               // 空计划
    public async Task CorruptPersistedPlanIsDiscardedInsteadOfThrowing(string planJson)
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "corrupt-plan-worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        var work = await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None);
        Assert.NotNull(work);
        // 损坏 JSON 直写：读取侧必须吞掉（返回 null），而不是抛异常炸掉整批。
        await UpdateExtractionPlanRawAsync(options, run.RunId, 1, planJson, roundCount: 6, roundIndex: 3);
        await store.ReleaseBatchLeaseAsync(claim, CancellationToken.None);

        var plan = await store.ReadExtractionPlanAsync(run.RunId, 1, CancellationToken.None);
        Assert.Null(plan);
    }

    [Theory]
    [InlineData("""{"broken json""", 0)]      // 损坏 JSON
    [InlineData("not-json-at-all", 0)]        // 非 JSON
    [InlineData("""[]""", 1)]                 // 空计划 + round_index 越界
    [InlineData("null", 0)]                   // JSON null 根
    public void TryParseExtractionPlanRejectsStructuralGarbageWithoutThrowing(string planJson, int roundIndex)
    {
        var rounds = new List<ReferenceChapterExtractionRound>();
        Assert.False(SqliteReferenceMaterializationRunStore.TryParseExtractionPlan(planJson, roundIndex, rounds));
        Assert.Empty(rounds);
    }

    [Fact]
    public async Task SaveExtractionPlanRejectsBrokenPartitionsInsteadOfPersistingThem()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var claim = await store.ClaimCurrentBatchAsync(run.RunId, "save-plan-worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(claim);
        Assert.NotNull(await store.BeginChapterExtractionAsync(run.RunId, 1, CancellationToken.None));

        // extractor 实现错误的三种形态：遗漏类型、重复类型、legacy 窗口类型。
        // 写入侧必须拒绝落库（fail fast），而不是让坏计划进库或进模型载荷。
        var brokenPlans = new[]
        {
            new List<ReferenceChapterExtractionRound>
            {
                new(["emotion"], "only emotion"),
            },
            new List<ReferenceChapterExtractionRound>
            {
                new(["passage", "passage"], "duplicated"),
            },
            new List<ReferenceChapterExtractionRound>
            {
                new(ReferenceMaterializationCandidateTypes.All, "window kinds"),
            },
        };
        foreach (var broken in brokenPlans)
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => store.SaveExtractionPlanAsync(run.RunId, 1, broken, CancellationToken.None).AsTask());
        }

        // 库里没有留下任何坏计划：读取仍是 null（待重规划），而不是半写状态。
        Assert.Null(await store.ReadExtractionPlanAsync(run.RunId, 1, CancellationToken.None));
        await store.ReleaseBatchLeaseAsync(claim, CancellationToken.None);
    }

    // 直写提取计划原始 JSON（迁移测试用：模拟 alpha.13 旧格式落库）。
    private static async Task UpdateExtractionPlanRawAsync(
        AppInitializationOptions options,
        string runId,
        int chapterIndex,
        string planJson,
        int roundCount,
        int roundIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_materialization_chapter_progress
            SET extraction_plan_json = $plan_json,
                extraction_round_count = $round_count,
                extraction_round_index = $round_index
            WHERE run_id = $run_id AND chapter_index = $chapter_index;
            """;
        command.Parameters.AddWithValue("$plan_json", planJson);
        command.Parameters.AddWithValue("$round_count", roundCount);
        command.Parameters.AddWithValue("$round_index", roundIndex);
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    [Fact]
    public async Task BlankChapterTextCompletesAsEmptyChapterInsteadOfFailingTheBatch()
    {
        var options = CreateOptions();
        var anchor = await CreateRegisteredSourceAnchorAsync(options);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 4);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);
        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var preflight = new RecordingPreflight(new ReferenceMaterializationModelPreflightResult(
            new ReferenceMaterializationModelIdentityPayload("llm", "model"),
            new ReferenceMaterializationModelIdentityPayload("embedding", "model", 8)));
        var service = new SqliteReferenceMaterializationService(options, modelPreflight: preflight);
        var run = await service.EnqueueMaterializationAsync(
            new EnqueueReferenceMaterializationPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        // 坏数据防御：第 1 章的章文本节点被写成全空白（绕过前置拆分的不变量）。
        var databasePath = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        var chapterNodeId = $"split-node:{profile.SplitProfileId}:c1";
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync(CancellationToken.None);
            await using var blank = connection.CreateCommand();
            blank.CommandText = "UPDATE reference_text_nodes SET text = '   ' WHERE node_id = $node_id;";
            blank.Parameters.AddWithValue("$node_id", chapterNodeId);
            Assert.Equal(1, await blank.ExecuteNonQueryAsync(CancellationToken.None));
        }

        // 空白章不该把 run 判死，也不该为它调用模型：走零候选空章收尾；
        // 第 2 章正文正常，带一条摘录走完整管线，整本完成。
        var extractor = new StubChapterMaterialExtractor(
        [
            new ReferenceChapterExtractedMaterial(
                "门外响起第三次敲门。",
                ReferenceMaterializationCandidateTypes.Passage,
                new ReferenceMaterializationQualificationTags(["worldbuilding"], [], [], []),
                new ReferenceMaterializationQualityScores(0.9, 0.7, 0.8, 0.6, 0.7, 0.5),
                0.9,
                ["worldbuilding"]),
        ]);
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new FailingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, new RecordingVecProvisioner()),
            workerId: "blank-chapter-worker",
            chapterMaterialExtractor: extractor);
        await DrainRunAsync(worker, run.RunId, maxPumps: 12);

        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.True(
            status?.Status == ReferenceMaterializationRunStates.Completed,
            $"run status={status?.Status}, error={status?.LastErrorCode}:{status?.LastErrorMessage}");
        Assert.DoesNotContain(extractor.RoundRequests, request => request.ChapterIndex == 1);
        var chapters = await store.ListChapterProgressAsync(run.RunId, 1, 10, CancellationToken.None);
        var chapter1 = chapters.Items.Single(item => item.ChapterIndex == 1);
        Assert.Equal(0, chapter1.CandidateCount);
    }

    private sealed class StubChapterMaterialExtractor(
        IReadOnlyList<ReferenceChapterExtractedMaterial> materials) : IReferenceChapterMaterialExtractor
    {
        public List<ReferenceChapterExtractionRequest> Requests { get; } = [];

        public ValueTask<IReadOnlyList<ReferenceChapterExtractionRound>> PlanChapterExtractionAsync(
            ReferenceChapterExtractionRequest request,
            CancellationToken cancellationToken)
        {
            // 桩计划：单趟全类型（材料一次性返回，模拟短章场景）。
            // 趟计划只产出六种章节提取类型——legacy 窗口类型（transition 等）
            // 属于旧管线，混入会让读取校验正确地拒绝该计划。
            return ValueTask.FromResult<IReadOnlyList<ReferenceChapterExtractionRound>>(
            [
                new ReferenceChapterExtractionRound(
                    ReferenceMaterializationCandidateTypes.ChapterExtractionKinds,
                    "all kinds"),
            ]);
        }

        public ValueTask<ReferenceChapterExtractionResult> ExtractChapterRoundAsync(
            ReferenceChapterExtractionRequest request,
            ReferenceChapterExtractionRound round,
            CancellationToken cancellationToken)
        {
            RoundRequests.Add((request.ChapterIndex, string.Join(',', round.MaterialTypes)));
            Requests.Add(request);
            return ValueTask.FromResult(new ReferenceChapterExtractionResult(materials, 1));
        }

        public List<(int ChapterIndex, string PassTypes)> RoundRequests { get; } = [];
    }

    private async ValueTask<ReferenceAnchorPayload> CreateRegisteredSourceAnchorAsync(AppInitializationOptions options,
        string? chapterText = null)
    {
        await new FileSystemAppInitializationService(options).InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("章节提取来源登记", "", ""), CancellationToken.None);
        var anchors = new SqliteReferenceAnchorService(options, novels);
        chapterText ??= "他推门而入，屋里安静得能听见雨声。雨声压住窗沿，他想起昨夜的电话。";
        var content = $"第1章 开端\n{chapterText}\n\n第2章 结束\n门外响起第三次敲门。\n";
        return await anchors.RegisterMaterializationSourceFromContentAsync(
            new CreateReferenceAnchorFromContentPayload(
                novel.Id,
                "章节提取来源",
                null,
                "extraction.txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(content))),
            CancellationToken.None);
    }

    // Each generated chapter occupies four lines, starting with its heading.
    private static int[] FixtureHeadingLines(int count) =>
        Enumerable.Range(0, count).Select(i => 1 + i * 4).ToArray();

    private async ValueTask<ReferenceAnchorPayload> CreateAnchorAsync(
        AppInitializationOptions options,
        int chapterCount,
        string? sourceOverride = null)
    {
        await new FileSystemAppInitializationService(options).InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("运行仓库", "", ""), CancellationToken.None);
        var sourceDirectory = Path.Combine(_root, "sources");
        Directory.CreateDirectory(sourceDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "run-store.md");
        var source = sourceOverride ?? string.Join(
            "\n\n",
            Enumerable.Range(1, chapterCount).Select(index => $"# 第{index}章\n\n第 {index} 章正文。"));
        await File.WriteAllTextAsync(sourcePath, source);
        var anchors = new SqliteReferenceAnchorService(options, novels);
        return await anchors.CreateAnchorAsync(
            new CreateReferenceAnchorPayload(novel.Id, "运行仓库来源", null, sourcePath, "markdown", "user_provided"),
            CancellationToken.None);
    }

    private async ValueTask<(ReferenceAnchorPayload Anchor, ReferenceMaterializationStatusPayload Status, SearchableVecProvisioner Vec)> CreateCompletedGenerationAsync(
        AppInitializationOptions options,
        string? sourceOverride = null)
    {
        var anchor = await CreateAnchorAsync(options, chapterCount: 2, sourceOverride);
        var splitService = new SqliteReferenceMaterializationService(options);
        var profile = await ChapterIndexFixture.AnalyzeAsync(options, anchor, 1, 5);
        await splitService.ConfirmChapterSplitAsync(
            new ConfirmReferenceChapterSplitPayload(anchor.NovelId, anchor.AnchorId, profile.SplitProfileId),
            CancellationToken.None);

        var resolver = new ReferenceCorpusDatabasePathResolver(options);
        var store = new SqliteReferenceMaterializationRunStore(resolver);
        var run = await store.CreateAsync(CreateSeed(anchor.AnchorId, profile.SplitProfileId), CancellationToken.None);
        var vec = new SearchableVecProvisioner();
        var worker = new ReferenceMaterializationWorker(
            resolver,
            new RecordingAcceptingQualifier(),
            new AcceptingEmbedder(),
            new ReferenceMaterializationVectorIndexer(resolver, vec),
            workerId: "test-materialization-semantic-search-worker");

        await DrainRunAsync(worker, run.RunId);
        var status = await store.GetAsync(run.RunId, CancellationToken.None);
        Assert.NotNull(status);
        Assert.Equal(ReferenceMaterializationRunStates.Completed, status.Status);
        Assert.Equal(status.AcceptedCount, vec.LastProvisionRequest?.Vectors.Count);
        return (anchor, status, vec);
    }

    // 逐章处理：一次 ProcessRunOnceAsync 只推进一章，排水整个 run 需要循环调用。
    // 最后一轮通常返回 false（无章可认领且无晋升）；此处只要中途没抛异常即视为排空成功。
    private static async Task DrainRunAsync(
        ReferenceMaterializationWorker worker,
        string runId,
        int maxPumps = 20)
    {
        for (var pump = 0; pump < maxPumps; pump++)
        {
            if (!await worker.ProcessRunOnceAsync(runId, CancellationToken.None))
            {
                return;
            }
        }
    }

    private static ReferenceMaterializationRunSeed CreateSeed(long anchorId, string profileId)
    {
        return new ReferenceMaterializationRunSeed(
            RunId: Guid.NewGuid().ToString("N"),
            AnchorId: anchorId,
            SplitProfileId: profileId,
            GenerationId: Guid.NewGuid().ToString("N"),
            PolicyVersion: "policy-v1",
            CandidateVersion: "candidate-v1",
            QualifierVersion: ReferenceMaterializationChatCompletionQualifier.SchemaVersion,
            Llm: new ReferenceMaterializationModelIdentityPayload("provider", "model"),
            Embedding: new ReferenceMaterializationModelIdentityPayload("embedding-provider", "embedding-model", 8),
            StartedAt: DateTimeOffset.UtcNow);
    }

    private static async ValueTask<int> CountCandidatesForChapterAsync(AppInitializationOptions options, string runId, int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(DISTINCT candidate.candidate_id)
            FROM reference_material_candidates candidate
            JOIN reference_material_candidate_nodes candidate_node ON candidate_node.candidate_id = candidate.candidate_id
            JOIN reference_text_nodes node ON node.node_id = candidate_node.node_id
            WHERE candidate.run_id = $run_id
              AND node.chapter_index = $chapter_index;
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask SetQualifierVersionAsync(
        AppInitializationOptions options,
        string runId,
        string qualifierVersion)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_materialization_runs
            SET qualifier_version = $qualifier_version
            WHERE run_id = $run_id;
            """;
        command.Parameters.AddWithValue("$qualifier_version", qualifierVersion);
        command.Parameters.AddWithValue("$run_id", runId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(CancellationToken.None));
    }

    private static async ValueTask<int> CountCandidateLinksOutsideChapterAsync(AppInitializationOptions options, string runId, int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM reference_material_candidates candidate
            JOIN reference_material_candidate_nodes candidate_node ON candidate_node.candidate_id = candidate.candidate_id
            JOIN reference_text_nodes node ON node.node_id = candidate_node.node_id
            WHERE candidate.run_id = $run_id
              AND node.chapter_index <> $chapter_index;
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask<int> CountPendingCandidatesForChapterAsync(AppInitializationOptions options, string runId, int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(DISTINCT candidate.candidate_id)
            FROM reference_material_candidates candidate
            JOIN reference_material_candidate_nodes candidate_node ON candidate_node.candidate_id = candidate.candidate_id
            JOIN reference_text_nodes node ON node.node_id = candidate_node.node_id
            WHERE candidate.run_id = $run_id
              AND node.chapter_index = $chapter_index
              AND candidate.decision = $decision;
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        command.Parameters.AddWithValue("$decision", ReferenceMaterializationCandidateDecisions.Pending);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask CorruptSixthPendingCandidateEvidenceAsync(
        AppInitializationOptions options,
        string runId,
        int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        string? candidateId;
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = """
                SELECT candidate.candidate_id
                FROM reference_material_candidates candidate
                JOIN reference_material_candidate_nodes candidate_node ON candidate_node.candidate_id = candidate.candidate_id
                JOIN reference_text_nodes node ON node.node_id = candidate_node.node_id
                WHERE candidate.run_id = $run_id
                  AND candidate.decision = $decision
                  AND node.chapter_index = $chapter_index
                GROUP BY candidate.candidate_id
                ORDER BY MIN(node.start_offset), MIN(node.end_offset), candidate.candidate_id
                LIMIT 1 OFFSET $skip;
                """;
            select.Parameters.AddWithValue("$run_id", runId);
            select.Parameters.AddWithValue("$decision", ReferenceMaterializationCandidateDecisions.Pending);
            select.Parameters.AddWithValue("$chapter_index", chapterIndex);
            select.Parameters.AddWithValue("$skip", ReferenceMaterializationChatCompletionQualifier.MaxCandidatesPerRequest);
            candidateId = (string?)await select.ExecuteScalarAsync(CancellationToken.None);
        }

        Assert.False(string.IsNullOrWhiteSpace(candidateId));
        await using var update = connection.CreateCommand();
        update.CommandText = """
            UPDATE reference_material_candidate_nodes
            SET evidence_end = 2147483647
            WHERE candidate_id = $candidate_id;
            """;
        update.Parameters.AddWithValue("$candidate_id", candidateId);
        Assert.True(await update.ExecuteNonQueryAsync(CancellationToken.None) > 0);
    }

    private static ReferenceMaterializationCandidateQualification AcceptedDecision(
        ReferenceMaterializationQualificationCandidate candidate)
    {
        return new ReferenceMaterializationCandidateQualification(
            candidate.CandidateId,
            ReferenceMaterializationCandidateDecisions.Accepted,
            candidate.SourceNodes.Select(node => new ReferenceMaterializationQualificationSpan(node.NodeId, 0, node.Text.Length)).ToArray(),
            new ReferenceMaterializationQualityScores(0.9, 0.8, 0.7, 0.6, 0.5, 0.4),
            new ReferenceMaterializationQualificationTags(["reveal"], [], ["close_third"], ["subtext"])
            {
                SceneBeatRoles = ["turn_beat"],
                CharacterRelations = ["mistrust"],
                CausalInformationRoles = ["reveal"]
            },
            0.85,
            ["complete_exchange"]);
    }

    private static ReferenceMaterializationCandidateQualification ReviewRequiredDecision(
        ReferenceMaterializationQualificationCandidate candidate) => new(
        candidate.CandidateId,
        ReferenceMaterializationCandidateDecisions.ReviewRequired,
        candidate.SourceNodes.Select(node => new ReferenceMaterializationQualificationSpan(node.NodeId, 0, node.Text.Length)).ToArray(),
        new ReferenceMaterializationQualityScores(0.6, 0.6, 0.6, 0.6, 0.6, 0.6),
        new ReferenceMaterializationQualificationTags(["reveal"], [], ["close_third"], ["subtext"])
        {
            SceneBeatRoles = ["turn_beat"],
            CharacterRelations = ["mistrust"],
            CausalInformationRoles = ["reveal"]
        },
        0.5,
        ["requires_review"]);

    private static async ValueTask<int> CountEmbeddingsForChapterAsync(AppInitializationOptions options, string runId, int chapterIndex)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM reference_materialization_candidate_embeddings embedding
            JOIN reference_material_candidates candidate ON candidate.candidate_id = embedding.candidate_id
            JOIN reference_material_candidate_nodes candidate_node ON candidate_node.candidate_id = candidate.candidate_id
            JOIN reference_text_nodes node ON node.node_id = candidate_node.node_id
            WHERE embedding.run_id = $run_id
              AND node.chapter_index = $chapter_index;
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$chapter_index", chapterIndex);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    private static async ValueTask<int> CountPromotedMaterialsAsync(AppInitializationOptions options, string runId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM reference_materialization_materials WHERE run_id = $run_id;";
        command.Parameters.AddWithValue("$run_id", runId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StartupReconcileBackfillsLibraryProjectionForGenerationsCompletedBeforeProjectionExisted()
    {
        // 升级场景：代次早已完成并激活，但素材库里没有它的投影（这段代码之前跑完的 run）。
        // 启动恢复必须把成果补投进素材库，否则界面永远是 0 条，而重跑要再付一次材料化的钱。
        var options = CreateOptions();
        var completed = await CreateCompletedGenerationAsync(options);
        var generationId = completed.Status.GenerationId;
        Assert.NotEmpty(await ReadProjectedLibraryMaterialsAsync(options, completed.Anchor.AnchorId, generationId));

        await using (var connection = await OpenConnectionAsync(options))
        {
            await using var delete = connection.CreateCommand();
            delete.CommandText = """
                DELETE FROM reference_materials
                WHERE anchor_id = $anchor_id
                  AND materialization_generation_id = $generation_id;
                """;
            delete.Parameters.AddWithValue("$anchor_id", completed.Anchor.AnchorId);
            delete.Parameters.AddWithValue("$generation_id", generationId);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
        }

        Assert.Empty(await ReadProjectedLibraryMaterialsAsync(options, completed.Anchor.AnchorId, generationId));

        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        await new SqliteReferenceAnchorService(options, novels)
            .ReconcileRecoverableProcessingAsync(CancellationToken.None);

        var restored = await ReadProjectedLibraryMaterialsAsync(options, completed.Anchor.AnchorId, generationId);
        Assert.Equal(completed.Status.AcceptedCount, restored.Count);
        Assert.Contains(restored, row => row.FunctionTag.Length > 0 || row.TechniqueTag.Length > 0);
    }

    private sealed record ProjectedLibraryMaterial(
        string MaterialType,
        string FunctionTag,
        string TechniqueTag,
        string? SegmentId);

    // 只取本代次投影出来的行：素材库同时承载锚点构建管线的素材，不能按 anchor 全量计数。
    private static async ValueTask<IReadOnlyList<ProjectedLibraryMaterial>> ReadProjectedLibraryMaterialsAsync(
        AppInitializationOptions options,
        long anchorId,
        string generationId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT material.material_type, material.function_tag, material.technique_tag,
                   (SELECT segment.segment_id
                    FROM reference_source_segments segment
                    WHERE segment.segment_id = material.source_segment_id)
            FROM reference_materials material
            WHERE material.anchor_id = $anchor_id
              AND material.materialization_generation_id = $generation_id
              AND material.archived_at IS NULL
            ORDER BY material.material_id;
            """;
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        command.Parameters.AddWithValue("$generation_id", generationId);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        var rows = new List<ProjectedLibraryMaterial>();
        while (await reader.ReadAsync(CancellationToken.None))
        {
            rows.Add(new ProjectedLibraryMaterial(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return rows;
    }

    private static async ValueTask<string?> ReadActiveGenerationAsync(AppInitializationOptions options, long anchorId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT active_generation_id FROM reference_anchor_materialization_state WHERE anchor_id = $anchor_id;";
        command.Parameters.AddWithValue("$anchor_id", anchorId);
        return (string?)await command.ExecuteScalarAsync(CancellationToken.None);
    }

    private static async ValueTask MarkLeaseExpiredAsync(AppInitializationOptions options, string runId)
    {
        await using var connection = await OpenConnectionAsync(options);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE reference_materialization_run_leases
            SET lease_expires_at = $lease_expires_at
            WHERE run_id = $run_id;
            """;
        command.Parameters.AddWithValue("$lease_expires_at", DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
        command.Parameters.AddWithValue("$run_id", runId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(CancellationToken.None));
    }

    private static async ValueTask<SqliteConnection> OpenConnectionAsync(AppInitializationOptions options)
    {
        var path = Path.Combine(options.DefaultDataDirectory, "reference-anchor", "index.sqlite");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(CancellationToken.None);
        return connection;
    }

    private AppInitializationOptions CreateOptions()
    {
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data"),
            EnableLegacyMigration = false
        };
    }

    private sealed class CountingPathResolver(IReferenceCorpusDatabasePathResolver inner) : IReferenceCorpusDatabasePathResolver
    {
        private int _resolutions;
        public int Resolutions => Volatile.Read(ref _resolutions);

        public ValueTask<string> ResolveAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _resolutions);
            return inner.ResolveAsync(cancellationToken);
        }
    }

    private sealed class FailFirstCorpusDatabasePathResolver(IReferenceCorpusDatabasePathResolver inner)
        : IReferenceCorpusDatabasePathResolver
    {
        private int _remainingFailures = 1;

        public ValueTask<string> ResolveAsync(CancellationToken cancellationToken) =>
            Interlocked.Exchange(ref _remainingFailures, 0) == 1
                ? ValueTask.FromException<string>(new InvalidOperationException("Transient database-path resolution failure."))
                : inner.ResolveAsync(cancellationToken);
    }

    private sealed class FixedEmbeddingConfigurationService(EmbeddingRequestOptions options) : IEmbeddingConfigurationService
    {
        public ValueTask<EmbeddingRequestOptions?> GetActiveEmbeddingOptionsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<EmbeddingRequestOptions?>(options);
        }
    }

    private sealed class FixedEmbeddingClient(int dimensions) : IEmbeddingClient
    {
        public EmbeddingRequestOptions? LastOptions { get; private set; }

        public ValueTask<EmbeddingBatchResult> EmbedAsync(
            IReadOnlyList<string> inputs,
            EmbeddingRequestOptions options,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastOptions = options;
            var items = inputs.Select((_, index) => new EmbeddingItemResult(
                index,
                Enumerable.Range(0, dimensions).Select(value => (float)(index + value + 1)).ToArray())).ToArray();
            return ValueTask.FromResult(new EmbeddingBatchResult(options.ModelId, dimensions, items, new EmbeddingUsage(0, 0)));
        }
    }

    private sealed class RecordingVecProvisioner : ISqliteVecTableProvisioner
    {
        public SqliteVecProvisionRequest? LastRequest { get; private set; }

        public ValueTask ProvisionAsync(
            string databasePath,
            SqliteVecProvisionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SearchableVecProvisioner : ISqliteVecTableProvisioner, ISqliteVecQueryProvider
    {
        public SqliteVecProvisionRequest? LastProvisionRequest { get; private set; }

        public SqliteVecSearchRequest? LastSearchRequest { get; private set; }

        public Exception? SearchException { get; set; }

        public ValueTask ProvisionAsync(
            string databasePath,
            SqliteVecProvisionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastProvisionRequest = request;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<SqliteVecSearchRecord>> SearchAsync(
            string databasePath,
            SqliteVecSearchRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastSearchRequest = request;
            if (SearchException is not null)
            {
                throw SearchException;
            }
            var records = (LastProvisionRequest?.Vectors ?? [])
                .Take(request.TopK)
                .Select((vector, index) => new SqliteVecSearchRecord(vector.RowId, 0.1 + index * 0.1))
                .ToArray();
            return ValueTask.FromResult<IReadOnlyList<SqliteVecSearchRecord>>(records);
        }
    }

    private sealed class RecordingPreflight(ReferenceMaterializationModelPreflightResult result) : IReferenceMaterializationModelPreflight
    {
        public int CallCount { get; private set; }

        public ValueTask<ReferenceMaterializationModelPreflightResult> VerifyAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class BlockingQualifier : IReferenceMaterializationQualifier
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public async ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(
            ReferenceMaterializationQualificationRequest input,
            CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new ReferenceMaterializationQualificationResult(
                input.Candidates.Select(candidate => AcceptedDecision(candidate)).ToArray());
        }
    }

    private sealed class RecordingAcceptingQualifier : IReferenceMaterializationQualifier
    {
        private int _active;
        private int _maximumConcurrency;
        private int _maximumCandidateBatchSize;
        private int _invocationCount;

        public int MaximumConcurrency => Volatile.Read(ref _maximumConcurrency);
        public int MaximumCandidateBatchSize => Volatile.Read(ref _maximumCandidateBatchSize);
        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public async ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(
            ReferenceMaterializationQualificationRequest input,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocationCount);
            UpdateMaximum(ref _maximumCandidateBatchSize, input.Candidates.Count);
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(ref _maximumConcurrency, active);

            try
            {
                await Task.Delay(80, cancellationToken);
                return new ReferenceMaterializationQualificationResult(
                    input.Candidates.Select(candidate => AcceptedDecision(candidate)).ToArray());
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static void UpdateMaximum(ref int destination, int value)
        {
            while (true)
            {
                var observed = Volatile.Read(ref destination);
                if (observed >= value || Interlocked.CompareExchange(ref destination, value, observed) == observed)
                {
                    return;
                }
            }
        }
    }

    // 判定桩：全部接纳，但故意把证据边界重切成"尾部去掉 3 字"。
    // 用来分辨人工调整的边界是被保留还是被模型重新裁切。
    private sealed class ReshapingAcceptingQualifier : IReferenceMaterializationQualifier
    {
        public int InvocationCount { get; private set; }

        public ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(
            ReferenceMaterializationQualificationRequest input,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            return ValueTask.FromResult(new ReferenceMaterializationQualificationResult(
                input.Candidates.Select(candidate => new ReferenceMaterializationCandidateQualification(
                    candidate.CandidateId,
                    ReferenceMaterializationCandidateDecisions.Accepted,
                    candidate.SourceNodes.Select(node =>
                        new ReferenceMaterializationQualificationSpan(node.NodeId, 0, Math.Max(1, node.Text.Length - 3))).ToArray(),
                    new ReferenceMaterializationQualityScores(0.9, 0.8, 0.7, 0.6, 0.5, 0.4),
                    new ReferenceMaterializationQualificationTags(["reveal"], [], ["close_third"], ["subtext"]),
                    0.85,
                    ["complete_exchange"])).ToArray()));
        }
    }

    private sealed class SingleReviewQualifier : IReferenceMaterializationQualifier
    {
        private int _reviewed;

        public ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(
            ReferenceMaterializationQualificationRequest input,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ReferenceMaterializationQualificationResult(
                input.Candidates.Select(candidate => Interlocked.CompareExchange(ref _reviewed, 1, 0) == 0
                    ? ReviewRequiredDecision(candidate)
                    : AcceptedDecision(candidate)).ToArray()));
        }
    }

    private sealed class AcceptingEmbedder : IReferenceMaterializationEmbedder
    {
        public ValueTask<ReferenceMaterializationEmbeddingResult> EmbedAsync(
            ReferenceMaterializationEmbeddingRequest input,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ReferenceMaterializationEmbeddingResult(
                input.Items.Select(item => new ReferenceMaterializationCandidateEmbedding(
                    item.CandidateId,
                    Enumerable.Range(1, input.Model.Dimensions).Select(value => (float)value).ToArray())).ToArray()));
        }
    }

    private sealed class FailingQualifier : IReferenceMaterializationQualifier
    {
        public ValueTask<ReferenceMaterializationQualificationResult> QualifyAsync(
            ReferenceMaterializationQualificationRequest input,
            CancellationToken cancellationToken)
        {
            _ = input;
            _ = cancellationToken;
            throw new InvalidOperationException("provider rejected the qualification request");
        }
    }
}
