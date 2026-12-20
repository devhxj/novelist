using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Novelist.Agent;
using Novelist.App.UI.State;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.App.Desktop;

/// <summary>发布包自检。只使用进程新建的临时书库，不读取用户配置或执行旧版迁移。</summary>
internal static class DesktopSmokeTest
{
    public static int Run(string[] args)
    {
        var root = Directory.CreateTempSubdirectory("novelist-smoke-");
        try
        {
            var options = new AppInitializationOptions
            {
                ConfigDirectory = Path.Combine(root.FullName, "config"),
                DefaultDataDirectory = Path.Combine(root.FullName, "data"),
                EnableLegacyMigration = false
            };
            var novelId = CreateWorkspaceAsync(options).GetAwaiter().GetResult();
            var timer = Stopwatch.StartNew();
            var passed = false;
            new AwAuiDesktopApplication().Run(args, options, state =>
            {
                var host = state.Host ?? throw new InvalidOperationException("窗口宿主不可用。");
                var dispatcher = host.Dispatcher ?? throw new InvalidOperationException("窗口调度器不可用。");
                state.ViewModeCell.Subscribe(mode =>
                {
                    if (mode == RootViewMode.Loading)
                    {
                        return;
                    }

                    // 隐藏窗口可能不会收到系统绘制请求，等工作区数据就绪后显式渲染一帧。
                    dispatcher.Post(() =>
                    {
                        host.RunFrame();
                        passed = mode == RootViewMode.Workspace && state.ActiveNovelIdCell.Peek() == novelId;
                        DesktopLaunchLog.Write($"Smoke test reached {mode} in {timer.ElapsedMilliseconds} ms (passed={passed}).");
                        state.CloseWindow();
                    });
                }, fireImmediately: true);
            }, CancellationToken.None);
            return passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Desktop smoke test failed.", ex);
            return 1;
        }
        finally
        {
            for (var attempt = 0; root.Exists; attempt++)
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    root.Delete(recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 6)
                {
                    // Closing a worker may briefly leave SQLite file handles pending on Windows.
                    Thread.Sleep(50 * (attempt + 1));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    DesktopLaunchLog.Write("Could not remove the temporary smoke test directory.", ex);
                    break;
                }
            }
        }
    }

    private static async Task CheckLocalEmbeddingsAsync(DesktopAppRuntime runtime, long novelId, bool m3)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        if (m3) await runtime.Embedding.SaveConfigAsync(new("onnx", "", "", "bge-m3", null, "", "onnx"), token);
        var options = await runtime.Embedding.GetActiveEmbeddingOptionsAsync(token)
            ?? throw new InvalidOperationException("缺少本地向量配置。");
        if (options.ModelId != (m3 ? BuiltinOnnxEmbeddingModel.M3ModelId : BuiltinOnnxEmbeddingModel.ModelId))
            throw new InvalidOperationException("本地向量模型配置不匹配。");
        if (!m3)
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "runtime", "models");
            options = options with
            {
                OnnxModelPath = Path.Combine(assets, "model.onnx"),
                OnnxVocabPath = Path.Combine(assets, "vocab.txt")
            };
        }
        const string match = "为躲避追杀，他连夜逃出了家乡。";
        var documents = await runtime.EmbeddingClient.EmbedAsync(
            ["宫里的厨师准备了一桌丰盛的酒菜。", match, "城外的桃花开了。"], options, token);
        var query = await runtime.EmbeddingClient.EmbedAsync(["他为何离开故乡？"],
            options with { InputKind = BuiltinOnnxEmbeddingModel.QueryInputKind }, token);
        var vector = query.Items.Single().Vector;
        var width = documents.Dimensions;
        var similarity = vector.Zip(documents.Items[1].Vector, (a, b) => a * b).Sum();
        if (width != (m3 ? 1024 : 512) || !float.IsFinite(similarity) ||
            (m3 && (query.Usage.TotalTokens != 8 || Math.Abs(similarity - 0.722742) > 0.001)))
            throw new InvalidOperationException($"{options.ModelId} 中文向量与参考输出不匹配。{width} / {similarity}");
        if (!m3)
            await runtime.Embedding.SaveConfigAsync(new("onnx", "", "", options.ModelId, width, "", "onnx",
                options.OnnxModelPath, options.OnnxVocabPath), token);
        var previous = await runtime.RagIndex.GetIndexStateAsync(novelId, token);
        if (previous is not null && previous.Status != "stale")
            throw new InvalidOperationException("切换模型后旧索引仍可用。");
        var state = await runtime.RagIndex.RebuildNovelAsync(novelId, token);
        if (state.Status != "ready" || state.Dimensions != width || state.ChunkCount != 3)
            throw new InvalidOperationException($"作品索引自检失败。{state.Status} {state.LastError}");
        var memory = await runtime.StoryMemory.SearchAsync(new(novelId, "他为何离开故乡？", 1, 0, [], []), token);
        var workspace = await runtime.Search.SearchAllAsync(novelId, "他为何离开故乡？", token);
        if (memory.Results.Single().Content != match || workspace.SemanticDegraded ||
            workspace.Results.FirstOrDefault(r => r.Type == "rag")?.Relevance is not >= 0.5 ||
            Math.Abs(memory.Results[0].Relevance - similarity) > 0.001)
            throw new InvalidOperationException($"{options.ModelId} 中文检索未命中预期段落。");
        DesktopLaunchLog.Write($"{options.ModelId} sqlite-vec smoke passed. Dimensions={width}, similarity={similarity:F6}.");
    }

    private static async Task<long> CreateWorkspaceAsync(AppInitializationOptions options)
    {
        await using var runtime = DesktopAppRuntime.Create(options, completion: new OfflineChatClient());
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var hasSmall = File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "models", "model.onnx"));
        var hasM3 = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NOVELIST_BGE_M3_DIR"));
        if (hasSmall || hasM3)
        {
            var sample = await runtime.Novels.CreateNovelAsync(new("检索自检", "", ""), default);
            var page = await runtime.Chapters.CreateChapterAsync(new(sample.Id, "行踪"), default);
            await runtime.Chapters.SaveContentAsync(new(sample.Id, page.FilePath,
                "宫里的厨师准备了一桌丰盛的酒菜。\n\n为躲避追杀，他连夜逃出了家乡。\n\n城外的桃花开了。"), default);
            if (hasSmall) await CheckLocalEmbeddingsAsync(runtime, sample.Id, false);
            if (hasM3) await CheckLocalEmbeddingsAsync(runtime, sample.Id, true);
        }
        var novel = await runtime.Novels.CreateNovelAsync(new CreateNovelPayload("夜航", "", "悬疑"), default);
        var chapter = await runtime.Chapters.CreateChapterAsync(new CreateChapterPayload(novel.Id, "启航"), default);
        var original = await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, default);
        const string content = "夜色沉入海面。";
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, content, ChapterContentBaselineHash.Compute(original)), default);
        if (await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, default) != content ||
            (await runtime.VersionControl.GetLogAsync(novel.Id, null, 1, default)).Count == 0)
        {
            throw new InvalidOperationException("章节回读或版本历史验证失败。");
        }

        await runtime.ReferenceAnchors.GetAnchorsAsync(novel.Id, default);
        await runtime.Chat.GetSessionsAsync(new GetSessionsPayload(novel.Id, 1, 20, ""), default);
        await runtime.Llm.GetModelsAsync(default);
        var tools = runtime.ChatTools.GetToolDefinitions(novel.Id);
        if (!tools.Any(tool => tool.Name == "edit"))
        {
            throw new InvalidOperationException("编辑工具注册失败。");
        }

        var read = await runtime.ChatTools.ExecuteAsync(
            new ChatToolExecutionContext(novel.Id, "smoke", 1),
            new ChatToolCall("read-1", "read", """{"path":"chapters/001.md"}"""), default);
        if (!read.Success)
        {
            throw new InvalidOperationException($"读取工具自检失败。{read.Error}");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var rejected = false;
        using var subscription = runtime.Events.Subscribe<AgentEventPayload>("agent:1", ev =>
        {
            if (ev.Phase == "awaiting_approval" && ev.ToolId == "edit-1")
            {
                rejected = runtime.Approvals.CompleteAsync(
                    new ToolApprovalDecisionPayload("edit-1", false, "自检拒绝写入"), timeout.Token).GetAwaiter().GetResult();
            }
        });
        var edit = await runtime.ChatTools.ExecuteAsync(
            new ChatToolExecutionContext(novel.Id, "smoke", 1),
            new ChatToolCall("edit-1", "edit", """{"path":"chapters/001.md","change_type":"full_replace","new_content":"待审批正文"}"""),
            timeout.Token);
        if (!rejected || edit.Success || await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, default) != content)
        {
            throw new InvalidOperationException($"拒绝写入自检失败。{edit.Error}");
        }

        await runtime.Settings.SetSelectedModelAsync("offline/smoke", "", timeout.Token);
        var indexer = new ReferenceChapterIndexAnalyzer(runtime.Settings, new OfflineChapterClient());
        var index = await indexer.AnalyzeAsync(
            new(novel.Id, 1, Guid.NewGuid(), ReferenceChapterSplitModes.Agent, "smoke"),
            "# 启航\n有风。\n卷二·归航\n风停。", _ => ValueTask.CompletedTask, timeout.Token);
        if (!index.HeadingLines.SequenceEqual([1, 3]))
            throw new InvalidOperationException("MAF 拆章工具自检失败。");

        var provider = new ProviderViewPayload("offline", "离线测试", "https://offline.invalid/v1",
            "chat_completions", "", "offline", "", "", 0, "custom", [],
            [new ModelInfoPayload("smoke", "自检", 32000, 4096, false, [], false)]);
        await runtime.Llm.SaveConfigAsync(new([provider]), timeout.Token);
        var completed = new List<string?>();
        using var progress = runtime.Events.Subscribe<AgentEventPayload>("agent:1", evt =>
        {
            if (evt.Type == 1) completed.Add(evt.AgentType);
        });
        var result = await runtime.Chat.ChatAsync(new("", novel.Id, "先查跨章记忆，再审稿", "offline", "smoke", ""), timeout.Token);
        if (result.FinalText != "已审阅" || !completed.SequenceEqual(["memory", "review"]))
            throw new InvalidOperationException("MAF 检索与审稿工作流自检失败。");
        return novel.Id;
    }

    private sealed class OfflineChatClient : IChatCompletionClient
    {
        private int _turn;

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return ++_turn switch
            {
                1 => new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("task", "run_subagent",
                    """{"agent_type":"memory_review","instruction":"检查启航章节"}""")),
                2 => new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("source", "read",
                    """{"path":"chapters/001.md","include_lines":false}""")),
                3 when request.Messages.Any(m => m.ToolCallId == "source" && System.Text.Json.JsonElement.Parse(m.Content)
                    .GetProperty("data").GetProperty("content").GetString() == "夜色沉入海面。") =>
                    new(ChatCompletionStreamEventKind.Content, "fact-1"),
                4 when request.Messages.Any(m => m.Role == "user" && m.Content.Contains("fact-1")) =>
                    new(ChatCompletionStreamEventKind.Content, "review-1"),
                5 when request.Messages.Any(m => m.ToolCallId == "task" && m.Content.Contains("review-1")) =>
                    new(ChatCompletionStreamEventKind.Content, "已审阅"),
                _ => throw new InvalidOperationException("工作流未按顺序交付检索和审阅结果。")
            };
        }

        public ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult("审阅自检");
    }

    private sealed class OfflineChapterClient : IChatCompletionClient
    {
        private int _turn;

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            var call = ++_turn switch
            {
                1 => new ChatToolCall("read", "read_lines", """{"first":3,"last":4}"""),
                2 when request.Messages.Any(m => m.ToolCallId == "read" && m.Content.Contains("归航")) =>
                    new ChatToolCall("submit", "submit_headings", """{"lines":[1,3]}"""),
                _ => throw new InvalidOperationException("未收到原文读取结果。")
            };
            yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: call);
        }

        public ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
