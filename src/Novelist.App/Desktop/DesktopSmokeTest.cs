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
    private const string Written = "夜色沉入海面。灯塔远了。";
    private const string ClosingDraft = Written + "海风渐起。";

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
                        if (passed)
                        {
                            // 在防抖触发前关闭真实窗口，验证最后一次修改也能落盘。
                            const string path = "chapters/001.md";
                            state.EditorTabsCell.Value = [new("file:" + path, "file", path, "启航", ClosingDraft, true,
                                ChapterContentBaselineHash.Compute(Written))];
                            state.ActiveTabIdCell.Value = "file:" + path;
                        }
                        state.CloseWindow();
                    });
                }, fireImmediately: true);
            }, CancellationToken.None);
            return passed && CheckClosingDraftAsync(options, novelId).GetAwaiter().GetResult() ? 0 : 1;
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

    private static async Task<bool> CheckClosingDraftAsync(AppInitializationOptions options, long novelId)
    {
        await using var runtime = DesktopAppRuntime.Create(options, completion: new OfflineChatClient());
        return await runtime.Chapters.GetContentAsync(novelId, "chapters/001.md", default) == ClosingDraft;
    }

    private static async Task CheckLocalEmbeddingsAsync(DesktopAppRuntime runtime, long novelId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var options = await runtime.Embedding.GetActiveEmbeddingOptionsAsync(token)
            ?? throw new InvalidOperationException("缺少本地向量配置。");
        if (options.ModelId != BuiltinOnnxEmbeddingModel.ModelId)
            throw new InvalidOperationException("本地向量模型配置不匹配。");
        var assets = Path.Combine(AppContext.BaseDirectory, "runtime", "models");
        options = options with
        {
            OnnxModelPath = Path.Combine(assets, "model.onnx"),
            OnnxVocabPath = Path.Combine(assets, "vocab.txt")
        };
        const string match = "为躲避追杀，他连夜逃出了家乡。";
        var documents = await runtime.EmbeddingClient.EmbedAsync(
            ["宫里的厨师准备了一桌丰盛的酒菜。", match, "城外的桃花开了。"], options, token);
        var query = await runtime.EmbeddingClient.EmbedAsync(["他为何离开故乡？"],
            options with { InputKind = BuiltinOnnxEmbeddingModel.QueryInputKind }, token);
        var vector = query.Items.Single().Vector;
        var width = documents.Dimensions;
        var similarity = vector.Zip(documents.Items[1].Vector, (a, b) => a * b).Sum();
        if (width != BuiltinOnnxEmbeddingModel.Dimensions || !float.IsFinite(similarity))
            throw new InvalidOperationException($"{options.ModelId} 中文向量与参考输出不匹配。{width} / {similarity}");
        await runtime.Embedding.SaveConfigAsync(new("onnx", "", "", options.ModelId, width, "", "onnx",
            options.OnnxModelPath, options.OnnxVocabPath), token);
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

        var rerankDirectory = Path.Combine(assets, "bge-reranker-base-int8");
        if (Directory.Exists(rerankDirectory))
        {
            await runtime.Reranker.SaveConfigAsync(new("onnx", Candidates: 3, ModelDirectory: rerankDirectory,
                ReturnCount: 1), token);
            var ranked = await runtime.StoryMemory.SearchAsync(new(novelId, "他为何离开故乡？", 0, 0.01, [], []), token);
            if (ranked.Results.Single() is not { Content: match, RerankScore: > 0 })
                throw new InvalidOperationException("本地重排未命中预期段落。");
            DesktopLaunchLog.Write("BGE reranker smoke passed.");
        }
    }

    private static async Task<long> CreateWorkspaceAsync(AppInitializationOptions options)
    {
        await using var runtime = DesktopAppRuntime.Create(options, completion: new OfflineChatClient());
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var hasSmall = File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "models", "model.onnx"));
        if (hasSmall)
        {
            var sample = await runtime.Novels.CreateNovelAsync(new("检索自检", "", ""), default);
            var page = await runtime.Chapters.CreateChapterAsync(new(sample.Id, "行踪"), default);
            await runtime.Chapters.SaveContentAsync(new(sample.Id, page.FilePath,
                "宫里的厨师准备了一桌丰盛的酒菜。\n\n为躲避追杀，他连夜逃出了家乡。\n\n城外的桃花开了。"), default);
            await CheckLocalEmbeddingsAsync(runtime, sample.Id);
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

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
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

        var sourcePath = Path.Combine(options.DefaultDataDirectory, "smoke-story.txt");
        await File.WriteAllTextAsync(sourcePath, "启航\n船夫阿七把信压在杯底。\n归航\n药师阿七沉默着取出信。", timeout.Token);
        var anchor = await runtime.ReferenceAnchors.RegisterMaterializationSourceAsync(
            new(novel.Id, "离线范本", "甲", sourcePath, "text", "user_provided"), timeout.Token);
        var split = await runtime.ChapterIndex.AnalyzeBookAsync(new(novel.Id, anchor.AnchorId, Guid.NewGuid(),
            ReferenceChapterSplitModes.Agent, anchor.SourceFileHash), timeout.Token);
        await runtime.ReferenceMaterialization.ConfirmChapterSplitAsync(
            new(novel.Id, anchor.AnchorId, split.SplitProfileId), timeout.Token);
        await runtime.StoryProfiles.BuildStoryProfileAsync(novel.Id, anchor.AnchorId, split.SplitProfileId, null, timeout.Token);
        var profile = await runtime.StoryProfiles.GetStoryProfileAsync(novel.Id, anchor.AnchorId, split.SplitProfileId, null, timeout.Token);
        if (profile is null || profile.Usage.Sum(item => item.Requests) != 4 ||
            profile.Usage.Sum(item => item.ReportedTokens) != 20 || profile.CharacterHistory("阿七").Any() ||
            profile.CharacterHistory("#2").SingleOrDefault()?.Observation.PersonIdentity != "药师")
            throw new InvalidOperationException("画像用量或同名人物回读自检失败。");
        var style = await runtime.ChatTools.ExecuteAsync(new(novel.Id, "smoke", 1), new("style", "get_reference_story_profile",
            $$"""{"anchor_id":{{anchor.AnchorId}},"section":"author","through_chapter":1}"""), timeout.Token);
        if (!style.Success || style.Data?.GetString()?.Contains("动作代替回答") != true)
            throw new InvalidOperationException("画像提取或只读查询自检失败。");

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
        var pack = await runtime.AuthorPacks.BuildAsync(new(novel.Id, "留白", [anchor.AnchorId]), null, timeout.Token);
        var reused = 0;
        pack = await runtime.AuthorPacks.BuildAsync(new(novel.Id, "留白", [anchor.AnchorId], pack.Id, pack.Version),
            p => reused = p.ReusedBooks, timeout.Token);
        if (reused != 1 || pack.Version != 2)
            throw new InvalidOperationException("作者包增量更新自检失败。");
        var portable = await runtime.AuthorPacks.ExportAsync(novel.Id, pack.Id, timeout.Token);
        var copy = await runtime.AuthorPacks.ImportAsync(novel.Id, portable, timeout.Token);
        await runtime.AuthorPacks.BindAsync(novel.Id, null, new(copy.Id, new()), timeout.Token);
        var guide = await runtime.AuthorPacks.ResolveAsync(novel.Id, chapter.ChapterNumber, "对话", timeout.Token);
        if (guide is null || !guide.Guidance.Contains("动作传达言外之意") || guide.Guidance.Contains("阿七") ||
            (hasSmall && !guide.RankedByScene))
            throw new InvalidOperationException("作者包安装与检索自检失败。");
        completed.Clear();
        using var write = runtime.Events.Subscribe<AgentEventPayload>("agent:1", ev =>
        {
            if (ev.Phase == "awaiting_approval" && ev.ToolId?.StartsWith("writing-", StringComparison.Ordinal) == true)
                runtime.Approvals.CompleteAsync(new(ev.ToolId, true, ""), timeout.Token).GetAwaiter().GetResult();
        });
        var written = await runtime.Chat.ChatAsync(new("", novel.Id, "描写远航", "offline", "smoke", "", chapter.ChapterNumber)
            { AuthorWriting = true }, timeout.Token);
        if (!written.FinalText.Contains("已保存") ||
            !completed.SequenceEqual(["author_plan", "author_draft", "author_review", "author_revision"]) ||
            await runtime.Chapters.GetContentAsync(novel.Id, chapter.FilePath, timeout.Token) != Written)
            throw new InvalidOperationException("作者包创作与审批自检失败。");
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
            if (request.Tools?.Any(tool => tool.Name == "submit_headings") == true)
            {
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall:
                    new("split", "submit_headings", """{"lines":[1,3]}"""));
                yield break;
            }
            if (request.Tools?.Any(tool => tool.Name == "submit_story_review") == true)
            {
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall:
                    new("review", "submit_story_review", """{"verdicts":[{"id":"c0","status":"supported"},{"id":"a0","status":"supported"}]}"""));
                yield break;
            }
            if (request.Tools?.Any(tool => tool.Name == "submit_story_notes") == true)
            {
                var second = request.Messages.Last().Content.Contains("药师阿七沉默着取出信。");
                var quote = second ? "药师阿七沉默着取出信。" : "船夫阿七把信压在杯底。";
                yield return new(ChatCompletionStreamEventKind.Usage, "", System.Text.Json.JsonElement.Parse("""{"total_tokens":10}"""));
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall:
                    new("notes", "submit_story_notes", $$$"""
                    {"notes":{"characters":[{"person":"阿七","personIdentity":"{{{(second ? "药师" : "船夫")}}}",
                    "alias":"","goal":"","action":"{{{(second ? "取信" : "藏信")}}}","knowledge":"","target":"",
                    "targetIdentity":"","relationship":"","inference":"","quote":"{{{quote}}}"}],
                    "events":[],"craft":[{"feature":"subtext","label":"withheld_answer",
                    "situation":"信件出现时","method":"动作代替回答","effect":"留下悬念","quote":"{{{quote}}}"}]}}
                    """));
                yield break;
            }
            if (request.Tools?.Any(t => t.Name == "submit_author_techniques") == true)
            {
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: new("a", "submit_author_techniques",
                    """
                    {"items":[{"dimension":"dialogue","situation":"试探","method":"用动作传达言外之意","refs":[1]},
                    {"dimension":"rhythm","situation":"停顿","method":"在对话中插入短句","refs":[2]}]}
                    """));
                yield break;
            }
            if (request.Tools?.Any(t => t.Name == "review_author_techniques") == true)
            {
                yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall:
                    new("r", "review_author_techniques", """{"accepted":[1,2]}"""));
                yield break;
            }
            if (request.Messages.Any(m => m.Content.Contains("用动作传达言外之意")))
            {
                yield return new(ChatCompletionStreamEventKind.Content, "夜色沉入海面。灯塔远了。");
                yield break;
            }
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
