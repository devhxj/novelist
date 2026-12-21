using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class RagIndexServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StandardEmbeddingClientPostsBatchInputsAndParsesDimensionsUsage()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent("""
                {
                  "object": "list",
                  "model": "embed-v1",
                  "data": [
                    { "object": "embedding", "index": 1, "embedding": [0.4, 0.5, 0.6] },
                    { "object": "embedding", "index": 0, "embedding": [0.1, 0.2, 0.3] }
                  ],
                  "usage": { "prompt_tokens": 9, "total_tokens": 9 }
                }
                """)
        });
        var client = new StandardEmbeddingClient(new HttpClient(handler));

        var result = await client.EmbedAsync(
            ["第一段", "第二段"],
            new EmbeddingRequestOptions(
                ProviderKey: "custom",
                EndpointUrl: "https://api.example.com/v1",
                ApiKey: "sk-secret",
                ModelId: "embed-v1",
                Dimensions: 3,
                User: "novelist-test"),
            CancellationToken.None);

        Assert.Equal("embed-v1", result.Model);
        Assert.Equal(3, result.Dimensions);
        Assert.Equal(9, result.Usage.TotalTokens);
        Assert.Equal([0.1f, 0.2f, 0.3f], result.Items[0].Vector);
        Assert.Equal([0.4f, 0.5f, 0.6f], result.Items[1].Vector);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.example.com/v1/embeddings", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-secret", request.Headers.Authorization?.ToString());

        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.Equal("embed-v1", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("float", body.RootElement.GetProperty("encoding_format").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("dimensions").GetInt32());
        Assert.Equal("novelist-test", body.RootElement.GetProperty("user").GetString());
        Assert.Equal("第一段", body.RootElement.GetProperty("input")[0].GetString());
        Assert.Equal("第二段", body.RootElement.GetProperty("input")[1].GetString());
    }

    [Fact]
    public async Task EmbeddingRetriesKeepTheSameBodyAndHeaders()
    {
        var attempts = 0;
        var handler = new RecordingHttpMessageHandler(request =>
        {
            Assert.Equal("application/json; charset=utf-8", request.Content!.Headers.ContentType?.ToString());
            Assert.Equal("Bearer test-key", request.Headers.Authorization?.ToString());
            return ++attempts switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                2 => throw new HttpRequestException("temporary failure"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent("""{"data":[{"index":0,"embedding":[0.2,0.3]}]}""")
                }
            };
        });
        using var http = new HttpClient(handler);
        var client = new StandardEmbeddingClient(http);
        var options = new EmbeddingRequestOptions("custom", "https://example.invalid/v1", "test-key", "embed", null, null);

        var result = await client.EmbedAsync(["中文段落"], options, CancellationToken.None);

        Assert.Equal(2, result.Dimensions);
        Assert.Equal(3, handler.Requests.Distinct().Count());
        var body = JsonElement.Parse(Assert.Single(handler.RequestBodies.Distinct()));
        Assert.Equal("中文段落", body.GetProperty("input")[0].GetString());
        Assert.False(body.TryGetProperty("dimensions", out _));
        Assert.False(body.TryGetProperty("user", out _));
    }

    [Fact]
    public async Task StandardEmbeddingClientNormalizesKnownEndpointSuffixesBeforePosting()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent("""
                {
                  "model": "embed-v1",
                  "data": [
                    { "index": 0, "embedding": [0.1, 0.2, 0.3] }
                  ],
                  "usage": { "prompt_tokens": 1, "total_tokens": 1 }
                }
                """)
        });
        var client = new StandardEmbeddingClient(new HttpClient(handler));

        foreach (var endpoint in new[]
        {
            "api.example.com/v1/responses",
            "https://api.example.com/v1/models",
            "https://api.example.com/v1/embeddings/",
            "https://api.example.com/v1/chat/completions"
        })
        {
            await client.EmbedAsync(
                ["第一段"],
                new EmbeddingRequestOptions(
                    ProviderKey: "custom",
                    EndpointUrl: endpoint,
                    ApiKey: "sk-secret",
                    ModelId: "embed-v1",
                    Dimensions: 3,
                    User: null),
                CancellationToken.None);
        }

        Assert.Equal(
            Enumerable.Repeat("https://api.example.com/v1/embeddings", 4).ToArray(),
            handler.Requests.Select(request => request.RequestUri!.ToString()).ToArray());
    }

    [Fact]
    public async Task StandardEmbeddingClientRejectsEmptyInputsAndRedactsProviderErrors()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage((HttpStatusCode)429)
        {
            Content = JsonContent("""{"error":{"message":"bad key sk-secret"}}""")
        });
        var client = new StandardEmbeddingClient(new HttpClient(handler));
        var options = new EmbeddingRequestOptions(
            "custom",
            "https://api.example.com/v1/embeddings",
            "sk-secret",
            "embed-v1",
            Dimensions: null,
            User: null);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await client.EmbedAsync(["ok", ""], options, CancellationToken.None));

        var error = await Assert.ThrowsAsync<BridgeRequestException>(async () =>
            await client.EmbedAsync(["ok"], options, CancellationToken.None));

        Assert.Equal(BridgeErrorCodes.LlmProviderError, error.Code);
        Assert.True(error.Retryable);
        Assert.DoesNotContain("sk-secret", error.Message);
    }

    [Fact]
    public async Task RebuildNovelIndexChunksChapterContentPersistsStateAndProvisionsSqliteVecTable()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var chapters = new FileSystemChapterContentService(options, novels);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("向量测试", "", ""), CancellationToken.None);
        var first = await chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, first.FilePath, "第一段内容。\n\n第二段内容包含更多线索。"),
            CancellationToken.None);

        var provisioner = new RecordingSqliteVecTableProvisioner();
        var index = new SqliteRagIndexService(
            options,
            novels,
            chapters,
            new StaticEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "custom",
                "https://api.example.com/v1/embeddings",
                "sk-secret",
                "embed-v1",
                3,
                null)),
            new DeterministicEmbeddingClient(dimensions: 3),
            provisioner);

        var state = await index.RebuildNovelAsync(novel.Id, CancellationToken.None);

        Assert.Equal("ready", state.Status);
        Assert.Equal(novel.Id, state.NovelId);
        Assert.Equal("custom", state.ProviderKey);
        Assert.Equal("embed-v1", state.ModelId);
        Assert.Equal(3, state.Dimensions);
        Assert.Equal("paragraph-v1", state.ChunkerVersion);
        Assert.Equal("vec_novel_1_3", state.VectorTable);
        Assert.Equal(2, state.ChunkCount);
        Assert.True(string.IsNullOrEmpty(state.LastError));

        var chunks = await index.GetIndexedChunksAsync(novel.Id, CancellationToken.None);
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, chunk => Assert.Equal(novel.Id, chunk.NovelId));
        Assert.Contains(chunks, chunk => chunk.Content == "第一段内容。");
        Assert.Contains(chunks, chunk => chunk.Content == "第二段内容包含更多线索。");

        var provision = Assert.Single(provisioner.Provisions);
        Assert.Equal("vec_novel_1_3", provision.TableName);
        Assert.Equal(3, provision.Dimensions);
        Assert.Equal(2, provision.Vectors.Count);
    }

    [Fact]
    public async Task RebuildNovelIndexRecordsMissingConfigurationInsteadOfCallingEmbeddingApi()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var chapters = new FileSystemChapterContentService(options, novels);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("无配置", "", ""), CancellationToken.None);
        var chapter = await chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "需要建立索引的内容。"),
            CancellationToken.None);
        var embedding = new DeterministicEmbeddingClient(dimensions: 3);
        var index = new SqliteRagIndexService(
            options,
            novels,
            chapters,
            new StaticEmbeddingConfigurationService(null),
            embedding,
            new RecordingSqliteVecTableProvisioner());

        var state = await index.RebuildNovelAsync(novel.Id, CancellationToken.None);

        Assert.Equal("missing_config", state.Status);
        Assert.Equal(1, state.ChunkCount);
        Assert.Equal(0, state.Dimensions);
        Assert.Contains("Embedding provider is not configured", state.LastError, StringComparison.Ordinal);
        Assert.Empty(embedding.Requests);
    }

    [Fact]
    public async Task RebuildNovelIndexDoesNotMarkReadyWhenContentChangesDuringEmbedding()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var chapters = new FileSystemChapterContentService(options, novels);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("竞态索引", "", ""), CancellationToken.None);
        var chapter = await chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "旧内容。"),
            CancellationToken.None);
        var provisioner = new RecordingSqliteVecTableProvisioner();
        var embedding = new MutatingEmbeddingClient(
            dimensions: 3,
            onFirstEmbed: async () =>
            {
                await chapters.SaveContentAsync(
                    new SaveContentPayload(novel.Id, chapter.FilePath, "新内容。"),
                    CancellationToken.None);
            });
        var index = new SqliteRagIndexService(
            options,
            novels,
            chapters,
            new StaticEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "custom",
                "https://api.example.com/v1/embeddings",
                "sk-secret",
                "embed-v1",
                3,
                null)),
            embedding,
            provisioner);

        var state = await index.RebuildNovelAsync(novel.Id, CancellationToken.None);

        Assert.Equal("stale", state.Status);
        Assert.Contains("changed during rebuild", state.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(provisioner.Provisions);
        var chunks = await index.GetIndexedChunksAsync(novel.Id, CancellationToken.None);
        var chunk = Assert.Single(chunks);
        Assert.Equal("新内容。", chunk.Content);
    }

    [Fact]
    public async Task RebuildNovelIndexPropagatesCancellationWithoutRecordingFailedState()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var chapters = new FileSystemChapterContentService(options, novels);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("取消索引", "", ""), CancellationToken.None);
        var chapter = await chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "第一章"), CancellationToken.None);
        await chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "需要向量化的内容。"),
            CancellationToken.None);
        var provisioner = new RecordingSqliteVecTableProvisioner();
        var index = new SqliteRagIndexService(
            options,
            novels,
            chapters,
            new StaticEmbeddingConfigurationService(new EmbeddingRequestOptions(
                "custom",
                "https://api.example.com/v1/embeddings",
                "sk-secret",
                "embed-v1",
                3,
                null)),
            new CancelingEmbeddingClient(),
            provisioner);

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await index.RebuildNovelAsync(novel.Id, CancellationToken.None));

        Assert.Empty(provisioner.Provisions);
        Assert.Null(await index.GetIndexStateAsync(novel.Id, CancellationToken.None));
    }

    [Fact]
    public async Task LocalChunksKeepLongChineseParagraphAndUseCosineAtDefaultMemoryThreshold()
    {
        var (options, novels, chapters, id) = await SampleAsync(new string('雨', 479) + "🌙" + new string('风', 480) + "归来。");
        var config = new MutableConfig();
        var vec = new TestVectors();
        var index = new SqliteRagIndexService(options, novels, chapters, config,
            new DeterministicEmbeddingClient(512), vec, vec);
        var state = await index.RebuildNovelAsync(id, default);
        Assert.Equal("ready", state.Status);
        Assert.Equal(3, state.ChunkCount);
        var chunks = await index.GetIndexedChunksAsync(id, default);
        Assert.Equal([0, 480, 960], chunks.Select(c => c.StartPosition));
        Assert.EndsWith("🌙", chunks[0].Content);
        Assert.Equal("归来。", chunks[^1].Content);
        var memory = new RagStoryMemorySearchService(options, novels, chapters, index, index);
        var result = await memory.SearchAsync(new(id, "他何时返乡", 1, 0, [], []), default);
        var hit = Assert.Single(result.Results);
        Assert.Equal("归来。", hit.Content);
        Assert.Equal(0.6, hit.Relevance, 4);
    }

    [Fact]
    public async Task DifferentProfileNeverQueriesOldVectorsAndSwitchingBackCanReuseThem()
    {
        var (options, novels, chapters, id) = await SampleAsync("正文。");
        var config = new MutableConfig();
        var vec = new TestVectors();
        var client = new DeterministicEmbeddingClient(512);
        var index = new SqliteRagIndexService(options, novels, chapters, config, client, vec, vec);
        var original = config.Current;
        var ready = await index.RebuildNovelAsync(id, default);
        Assert.Equal("ready", ready.Status);
        foreach (var changed in new[]
        {
            original with { ModelId = "bge-m3", Dimensions = 1024 },
            original with { Dimensions = 1024 },
            original with { OnnxModelPath = "other.onnx" },
            original with { OnnxVocabPath = "other.txt" },
            original with { ProviderKey = "other" }
        })
        {
            config.Current = changed;
            Assert.Equal("stale", (await index.GetIndexStateAsync(id, default))!.Status);
            Assert.Empty(await index.SearchAsync(id, "正文", 1, default));
        }
        Assert.Single(client.Requests);
        var search = new FileSystemWorkspaceSearchService(options, novels, chapters, ragIndex: index, semanticSearch: index);
        var degraded = await search.SearchAllAsync(id, "正文", default);
        Assert.True(degraded.SemanticDegraded);
        Assert.Contains(degraded.Results, hit => hit.Type == "content");
        Assert.DoesNotContain(degraded.Results, hit => hit.Type == "rag");
        config.Current = original;
        Assert.Equal(ready, await index.GetIndexStateAsync(id, default));
        Assert.Single(await index.SearchAsync(id, "正文", 1, default));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("change")]
    public async Task InterruptedVectorWriteRollsBackChunksAndState(string mode)
    {
        var (options, novels, chapters, id) = await SampleAsync("旧版标题下的段落。");
        var config = new MutableConfig();
        var original = config.Current;
        var vec = new TestVectors();
        var index = new SqliteRagIndexService(options, novels, chapters, config, new DeterministicEmbeddingClient(512), vec, vec);
        var old = await index.RebuildNovelAsync(id, default);
        Assert.Equal("ready", old.Status);
        await chapters.SaveContentAsync(new(id, "chapters/001.md", "新版正文。"), default);
        using var cancel = new CancellationTokenSource();
        vec.OnWrite = () =>
        {
            if (mode == "cancel") cancel.Cancel();
            else if (mode == "change") config.Current = original with { OnnxVocabPath = "other.txt" };
            else throw new InvalidOperationException("写入失败");
        };
        if (mode == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.RebuildNovelAsync(id, cancel.Token).AsTask());
        else
            Assert.NotEqual("ready", (await index.RebuildNovelAsync(id, cancel.Token)).Status);
        config.Current = original;
        Assert.Equal(old, await index.GetIndexStateAsync(id, default));
        Assert.Equal("旧版标题下的段落。", Assert.Single(await index.GetIndexedChunksAsync(id, default)).Content);
        vec.OnWrite = null;
        Assert.Equal("ready", (await index.RebuildNovelAsync(id, default)).Status);
        Assert.Equal("新版正文。", Assert.Single(await index.GetIndexedChunksAsync(id, default)).Content);
    }

    [Fact]
    public async Task RealVecRowsAndChunksSurviveFailureAfterVectorWrite()
    {
        var (options, novels, chapters, id) = await SampleAsync("旧段。");
        var config = new MutableConfig { Current = new("local", "", "", "test", 3, null) };
        var index = new SqliteRagIndexService(options, novels, chapters, config, new DeterministicEmbeddingClient(3));
        var ready = await index.RebuildNovelAsync(id, default);
        Assert.Equal("ready", ready.Status);
        var before = Assert.Single(await index.SearchAsync(id, "旧段。", 1, default));
        Assert.Equal(0, before.Distance);
        await chapters.SaveContentAsync(new(id, "chapters/001.md", "这次应当完整回滚的不同长度正文。"), default);
        var path = Path.Combine(options.DefaultDataDirectory, "rag", "index.sqlite");
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var trigger = db.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER reject_publish BEFORE UPDATE ON rag_index_state
                BEGIN SELECT RAISE(ABORT, 'injected publication failure'); END;
                """;
            await trigger.ExecuteNonQueryAsync();
        }
        var failed = await index.RebuildNovelAsync(id, default);
        Assert.Equal("failed", failed.Status);
        Assert.Contains("injected publication failure", failed.LastError);
        Assert.Equal(ready, await index.GetIndexStateAsync(id, default));
        Assert.Equal(before, Assert.Single(await index.SearchAsync(id, "旧段。", 1, default)));
    }

    [Fact]
    public async Task ConcurrentRebuildIsRejectedAndChangedConfigurationPreventsPublication()
    {
        var (options, novels, chapters, id) = await SampleAsync("正文。");
        var config = new MutableConfig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new MutatingEmbeddingClient(512, async () =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var vec = new RecordingSqliteVecTableProvisioner();
        var index = new SqliteRagIndexService(options, novels, chapters, config, client, vec);
        var building = index.RebuildNovelAsync(id, default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => index.RebuildNovelAsync(id, default).AsTask());
        config.Current = config.Current with { ModelId = "bge-m3", Dimensions = 1024 };
        resume.SetResult();
        Assert.Equal("stale", (await building).Status);
        Assert.Empty(vec.Provisions);
        Assert.Null(await index.GetIndexStateAsync(id, default));
    }

    private async Task<(AppInitializationOptions, FileSystemNovelService, FileSystemChapterContentService, long)> SampleAsync(string body)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var novels = new FileSystemNovelService(options, new FileSystemAppSettingsService(options));
        var chapters = new FileSystemChapterContentService(options, novels);
        var novel = await novels.CreateNovelAsync(new("检索测试", "", ""), default);
        var chapter = await chapters.CreateChapterAsync(new(novel.Id, "第一章"), default);
        await chapters.SaveContentAsync(new(novel.Id, chapter.FilePath, body), default);
        return (options, novels, chapters, novel.Id);
    }

    private sealed class MutableConfig : IEmbeddingConfigurationService
    {
        public EmbeddingRequestOptions Current { get; set; } =
            new("onnx", "", "", BuiltinOnnxEmbeddingModel.ModelId, 512, null, "onnx");
        public ValueTask<EmbeddingRequestOptions?> GetActiveEmbeddingOptionsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<EmbeddingRequestOptions?>(Current);
        }
    }

    private sealed class TestVectors : ISqliteVecTableProvisioner, ISqliteVecQueryProvider
    {
        public Action? OnWrite { get; set; }
        private long _row;
        public ValueTask ProvisionAsync(string databasePath, SqliteVecProvisionRequest request, CancellationToken token)
        {
            OnWrite?.Invoke();
            token.ThrowIfCancellationRequested();
            _row = request.Vectors[^1].RowId;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<SqliteVecSearchRecord>> SearchAsync(string databasePath, SqliteVecSearchRequest request,
            CancellationToken token) => ValueTask.FromResult<IReadOnlyList<SqliteVecSearchRecord>>([new(_row, Math.Sqrt(0.8))]);
    }

    [Fact]
    public async Task WorkspaceSearchRebuildUsesInjectedRagIndexService()
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        var novels = new FileSystemNovelService(options, settings);
        var chapters = new FileSystemChapterContentService(options, novels);
        var world = new FileSystemWorldEntityService(options, novels);
        var planning = new FileSystemPlanningService(options, novels);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("桥接索引", "", ""), CancellationToken.None);
        var index = new RecordingRagIndexService();
        var search = new FileSystemWorkspaceSearchService(options, novels, chapters, world, planning, index);

        await search.RebuildNovelIndexAsync(novel.Id, CancellationToken.None);

        Assert.Equal([novel.Id], index.RebuiltNovelIds);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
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

    private static StringContent JsonContent(string json)
    {
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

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

    private sealed class StaticEmbeddingConfigurationService : IEmbeddingConfigurationService
    {
        private readonly EmbeddingRequestOptions? _options;

        public StaticEmbeddingConfigurationService(EmbeddingRequestOptions? options)
        {
            _options = options;
        }

        public ValueTask<EmbeddingRequestOptions?> GetActiveEmbeddingOptionsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_options);
        }
    }

    private sealed class DeterministicEmbeddingClient : IEmbeddingClient
    {
        private readonly int _dimensions;

        public DeterministicEmbeddingClient(int dimensions)
        {
            _dimensions = dimensions;
        }

        public List<IReadOnlyList<string>> Requests { get; } = [];

        public ValueTask<EmbeddingBatchResult> EmbedAsync(
            IReadOnlyList<string> inputs,
            EmbeddingRequestOptions options,
            CancellationToken cancellationToken)
        {
            Requests.Add(inputs.ToArray());
            var items = inputs
                .Select((input, index) => new EmbeddingItemResult(
                    index,
                    Enumerable.Range(0, _dimensions)
                        .Select(offset => (float)(input.Length + offset))
                        .ToArray()))
                .ToArray();
            return ValueTask.FromResult(new EmbeddingBatchResult(
                options.ModelId,
                _dimensions,
                items,
                new EmbeddingUsage(0, inputs.Sum(input => input.Length))));
        }
    }

    private sealed class MutatingEmbeddingClient : IEmbeddingClient
    {
        private readonly int _dimensions;
        private readonly Func<ValueTask> _onFirstEmbed;
        private int _called;

        public MutatingEmbeddingClient(int dimensions, Func<ValueTask> onFirstEmbed)
        {
            _dimensions = dimensions;
            _onFirstEmbed = onFirstEmbed;
        }

        public async ValueTask<EmbeddingBatchResult> EmbedAsync(
            IReadOnlyList<string> inputs,
            EmbeddingRequestOptions options,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _called, 1) == 0)
            {
                await _onFirstEmbed();
            }

            var items = inputs
                .Select((_, index) => new EmbeddingItemResult(
                    index,
                    Enumerable.Range(0, _dimensions).Select(offset => (float)(index + offset + 1)).ToArray()))
                .ToArray();
            return new EmbeddingBatchResult(
                options.ModelId,
                _dimensions,
                items,
                new EmbeddingUsage(0, inputs.Count));
        }
    }

    private sealed class CancelingEmbeddingClient : IEmbeddingClient
    {
        public ValueTask<EmbeddingBatchResult> EmbedAsync(
            IReadOnlyList<string> inputs,
            EmbeddingRequestOptions options,
            CancellationToken cancellationToken)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class RecordingSqliteVecTableProvisioner : ISqliteVecTableProvisioner
    {
        public List<SqliteVecProvisionRequest> Provisions { get; } = [];

        public ValueTask ProvisionAsync(
            string databasePath,
            SqliteVecProvisionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Provisions.Add(request);
            Assert.Contains("create virtual table", request.CreateTableSql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"embedding float[{request.Dimensions}]", request.CreateTableSql, StringComparison.Ordinal);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingRagIndexService : IRagIndexService
    {
        public List<long> RebuiltNovelIds { get; } = [];

        public ValueTask<RagIndexStatePayload?> GetIndexStateAsync(long novelId, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<RagIndexStatePayload?>(null);
        }

        public ValueTask<IReadOnlyList<RagChunkPayload>> GetIndexedChunksAsync(long novelId, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IReadOnlyList<RagChunkPayload>>([]);
        }

        public ValueTask<RagIndexStatePayload> RebuildNovelAsync(long novelId, CancellationToken cancellationToken)
        {
            RebuiltNovelIds.Add(novelId);
            return ValueTask.FromResult(new RagIndexStatePayload(
                novelId,
                "",
                "",
                0,
                "paragraph-v1",
                "ready",
                0,
                "",
                "",
                DateTimeOffset.UtcNow));
        }
    }
}
