using System.Runtime.CompilerServices;
using Novelist.Agent;
using Novelist.App.Desktop;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceMaterializationChapterSplitTests
{
    private const string WindowBookTitle = "第一章 初见";
    private static string ThreeWindows() => WindowBookTitle + "\n" +
        string.Concat(Enumerable.Repeat("正文\n", 767)) + "终章\n尾声。";

    [Theory]
    [InlineData("resume", 1)]
    [InlineData("corrupt", 2)]
    [InlineData("restart", 3)]
    [InlineData("model", 3)]
    [InlineData("reasoning", 3)]
    public async Task RestartAfterFailureReusesOnlyMatchingValidatedWindows(string scenario, int expectedCalls)
    {
        var failed = new IndexClient((_, turn) => turn switch
        {
            1 => Submit("[1]"),
            2 => Submit("[]"),
            _ => Submit("[1]")
        });
        var (service, request, _, _) = await SetupBookAsync(ThreeWindows(), failed);
        await Assert.ThrowsAsync<ReferenceMaterializationException>(() => service.AnalyzeBookAsync(request, default).AsTask());
        var settings = new FileSystemAppSettingsService(CreateOptions());
        if (scenario == "model") await settings.SetSelectedModelAsync("provider/other", "", default);
        if (scenario == "reasoning") await settings.SetSelectedModelAsync("provider/model", "high", default);
        if (scenario == "corrupt")
        {
            await using var db = await OpenConnectionAsync(CreateOptions());
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE reference_chapter_index_windows SET headings = '385,385' WHERE first_line = 385";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var next = new IndexClient((req, _) =>
        {
            var prompt = req.Messages.Single(m => m.Role == "user").Content;
            return Submit(prompt.Contains("本段 1–") ? "[1]" : prompt.Contains("本段 385–") ? "[]" : "[769]");
        });
        var recovered = new SqliteReferenceMaterializationService(CreateOptions(),
            indexAnalyzer: new ReferenceChapterIndexAnalyzer(settings, next));
        Assert.Equal(new ChapterIndexResumeInfo(2, 3, "provider/model"),
            await recovered.GetResumeInfoAsync(request.NovelId, request.AnchorId, default));
        var preview = await recovered.AnalyzeBookAsync(request with { RequestId = Guid.NewGuid(), Restart = scenario == "restart" }, default);
        Assert.Equal(expectedCalls, next.Requests.Count);
        Assert.Equal([WindowBookTitle, "终章"], preview.Boundaries.Select(b => b.Title));
        Assert.Null(await recovered.GetResumeInfoAsync(request.NovelId, request.AnchorId, default));
        var confirmed = await recovered.ConfirmChapterSplitAsync(new(request.NovelId, request.AnchorId, preview.SplitProfileId), default);
        Assert.Equal(ReferenceChapterSplitProfileStates.Confirmed, confirmed.Status);
    }

    [Fact]
    public async Task CancelledWindowLeavesPreviousPreviewAndRejectsConcurrentIndexingAcrossServices()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new IndexClient((_, turn) => Submit(turn is 1 or 4 ? "[1]" : turn == 2 ? "[]" : "[769]"),
            async (turn, token) =>
            {
                if (turn != 5) return;
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            });
        var (service, request, path, _) = await SetupBookAsync(ThreeWindows(), client);
        var preview = await service.AnalyzeBookAsync(request, default);
        using var cancellation = new CancellationTokenSource();
        var next = new IndexClient((_, turn) => Submit(turn == 1 ? "[]" : "[769]"));
        var other = new SqliteReferenceMaterializationService(CreateOptions(), indexAnalyzer:
            new ReferenceChapterIndexAnalyzer(new FileSystemAppSettingsService(CreateOptions()), next));
        var running = service.AnalyzeBookAsync(request, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.AnalyzeBookAsync(request, default).AsTask());
        }
        finally { cancellation.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(next.Requests);
        Assert.Equal(preview.SplitProfileId, (await service.GetLatestChapterSplitProfileAsync(new(request.NovelId, request.AnchorId), default))!.SplitProfileId);
        Assert.Equal(1, (await other.GetResumeInfoAsync(request.NovelId, request.AnchorId, default))!.Completed);
        var bytes = await File.ReadAllBytesAsync(path);
        await File.AppendAllTextAsync(path, "变化");
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.AnalyzeBookAsync(request, default).AsTask());
        await File.WriteAllBytesAsync(path, bytes);
        var resumed = await other.AnalyzeBookAsync(request, default);
        Assert.Equal(2, resumed.ChapterCount);
        Assert.Equal(2, next.Requests.Count);
    }

    [Fact]
    public async Task HarnessIndexesAllWindowsAndPersistsOnlySourceBoundaries()
    {
        var source = "# 第一章 初见\r\n" + string.Concat(Enumerable.Repeat(new string('甲', 300) + "\r\n", 400))
            + "卷二·归来\r\n乙。";
        var client = new IndexClient((request, turn) =>
        {
            if (turn == 1) return new("read-1", "read_lines", """{"first":402,"last":403}""");
            var prompt = request.Messages.Single(m => m.Role == "user").Content;
            var lines = turn == 2 ? "[1]" : prompt.Contains("402|卷二·归来") ? "[402]" : "[]";
            return Submit(lines);
        });
        var (service, input, _, events) = await SetupBookAsync(source, client);
        var updates = new List<ReferenceChapterSplitProgress>();
        using var subscription = events.Subscribe<ReferenceChapterSplitProgress>(
            ReferenceChapterSplitProgress.EventName, updates.Add);

        var profile = await service.AnalyzeBookAsync(input, default);
        Assert.Equal(ReferenceChapterSplitModes.Agent, profile.SplitMode);
        Assert.Equal("provider", profile.ModelProvider);
        Assert.Equal("model", profile.ModelId);
        Assert.Equal(ReferenceChapterSplitProfileStates.Validated, profile.Status);
        Assert.Equal(["第一章 初见", "卷二·归来"], profile.Boundaries.Select(h => h.Title));
        var normalized = source.Replace("\r\n", "\n");
        Assert.Equal(normalized.Length, profile.Boundaries[^1].ContentEnd);
        var second = profile.Boundaries[1];
        Assert.Equal(normalized.IndexOf("卷二", StringComparison.Ordinal), second.HeadingStart);
        Assert.Equal("乙。", normalized[second.ContentStart..second.ContentEnd]);
        Assert.Equal(2, await CountBoundariesAsync(CreateOptions(), profile.SplitProfileId));
        Assert.True(client.Requests.Count >= 4);
        Assert.All(client.Requests, request =>
        {
            Assert.True(request.RequireToolCall);
            Assert.False(request.AllowParallelToolCalls);
            Assert.Equal(8192, request.MaxOutputTokens);
            Assert.Equal(["read_lines", "submit_headings"], request.Tools!.Select(t => t.Name));
            Assert.Contains(request.Messages, m => m.Role == "system" && m.Content.Contains("小说拆章子代理"));
        });
        Assert.Contains(client.Requests[1].Messages, m => m.ToolCallId == "read-1" && m.Content.Contains("乙。"));
        Assert.Contains(client.Requests[1].Messages, m => m.ToolCalls?.Single().Name == "read_lines");
        Assert.Contains(updates, e => e.Stage == "核对原文");
        Assert.All(updates, e => Assert.Equal(input.RequestId, e.RequestId));
        Assert.Equal(403, updates[^1].ThroughLine);
        Assert.Equal(2, updates[^1].HeadingCount);
        var confirmed = await service.ConfirmChapterSplitAsync(
            new(input.NovelId, input.AnchorId, profile.SplitProfileId), default);
        Assert.Equal(ReferenceChapterSplitProfileStates.Confirmed, confirmed.Status);
    }

    [Theory]
    [InlineData("[0]")]
    [InlineData("[5]")]
    [InlineData("[3,1]")]
    [InlineData("[1,1]")]
    [InlineData("[1,2]")]
    [InlineData("[4]")]
    [InlineData("[]")]
    [InlineData("[1],\"path\":\"file\"")]
    public async Task InvalidIndexNeverBecomesPreview(string lines)
    {
        var client = new IndexClient((_, _) => Submit(lines));
        var (service, input, _, _) = await SetupBookAsync("一\n正文\n二\n尾声", client);
        await Assert.ThrowsAsync<ReferenceMaterializationException>(() => service.AnalyzeBookAsync(input, default).AsTask());
        Assert.Null(await service.GetLatestChapterSplitProfileAsync(new(input.NovelId, input.AnchorId), default));
        Assert.Null(await service.GetResumeInfoAsync(input.NovelId, input.AnchorId, default));
    }

    [Fact]
    public async Task DuplicateLinkedContentsAreExcludedAndSingleChapterCanBeConfirmed()
    {
        var client = new IndexClient((_, _) => Submit("[2,3,4,6]"));
        var (service, input, _, _) = await SetupBookAsync("目录\n一 (text1.html)\n二 (text2.html)\n一\n正文\n二\n尾声", client);
        var profile = await service.AnalyzeBookAsync(input, default);
        Assert.Equal(["一", "二"], profile.Boundaries.Select(h => h.Title));
        var single = new IndexClient((_, _) => Submit("[1]"));
        var (other, request, _, _) = await SetupBookAsync("独章\n正文", single);
        var one = await other.AnalyzeBookAsync(request, default);
        Assert.Single(one.Boundaries);
        var result = await other.ConfirmChapterSplitAsync(new(request.NovelId, request.AnchorId, one.SplitProfileId), default);
        Assert.Equal(ReferenceChapterSplitProfileStates.Confirmed, result.Status);
    }

    [Fact]
    public async Task CancelledOrStaleHarnessRunLeavesNoProfile()
    {
        using var cancel = new CancellationTokenSource();
        string? sourcePath = null;
        var client = new IndexClient((_, turn) =>
        {
            if (turn == 1) cancel.Cancel();
            else File.AppendAllText(sourcePath!, "新内容");
            return Submit("[1]");
        });
        var (service, input, path, _) = await SetupBookAsync("独章\n正文", client);
        sourcePath = path;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.AnalyzeBookAsync(input, cancel.Token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AnalyzeBookAsync(input, default).AsTask());
        Assert.Null(await service.GetLatestChapterSplitProfileAsync(new(input.NovelId, input.AnchorId), default));
    }

    [Fact]
    public async Task ReadOnlyLoopStopsAtTheHarnessBudgetWithoutPersistingAnything()
    {
        var client = new IndexClient((_, turn) => new($"read-{turn}", "read_lines", """{"first":1,"last":2}"""));
        var (service, input, _, _) = await SetupBookAsync("独章\n正文", client);
        await Assert.ThrowsAsync<ReferenceMaterializationException>(() => service.AnalyzeBookAsync(input, default).AsTask());
        Assert.InRange(client.Requests.Count, 2, 5);
        Assert.Null(await service.GetLatestChapterSplitProfileAsync(new(input.NovelId, input.AnchorId), default));
    }

    [Fact]
    public async Task ChangedAuthorizationOrExcessiveInputPreventsAnyModelRequest()
    {
        var client = new IndexClient((_, _) => Submit("[1]"));
        var (service, input, _, _) = await SetupBookAsync("章名\n正文", client);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AnalyzeBookAsync(input with { SourceHash = "old-version" }, default).AsTask());
        var analyzer = new ReferenceChapterIndexAnalyzer(new FileSystemAppSettingsService(CreateOptions()), client);
        var book = string.Concat(Enumerable.Repeat("行\n", 512 * 384 + 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            analyzer.AnalyzeAsync(input, book, _ => ValueTask.CompletedTask, default).AsTask());
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task OnlyFullBookExecutorsCanStartIndexing()
    {
        Assert.Equal([ReferenceChapterSplitModes.Agent, ReferenceChapterSplitModes.Agy], ReferenceChapterSplitModes.All);
        var client = new IndexClient((_, _) => throw new InvalidOperationException());
        var (service, request, _, _) = await SetupBookAsync("初见\n雨。\n归途\n雪。", client);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AnalyzeBookAsync(request with { Mode = "unknown" }, default).AsTask());
        Assert.Empty(client.Requests);
        Assert.Null(await service.GetLatestChapterSplitProfileAsync(new(request.NovelId, request.AnchorId), default));
    }

    [Fact]
    public async Task HarnessLocatesMixedHeadingsInBomSourceWithFullWidthSpaces()
    {
        const string book = "第一辑　夜雨\r\n窗外下起了雨。\r\nChapter 2 — Dawn\r\n天亮了。";
        var (service, request, _, _) = await SetupBookAsync(book, new IndexClient((_, _) => Submit("[1,3]")));
        var profile = await service.AnalyzeBookAsync(request, default);
        Assert.Equal(["第一辑　夜雨", "Chapter 2 — Dawn"], profile.Boundaries.Select(b => b.Title));
        var normalized = book.Replace("\r\n", "\n");
        Assert.Equal(["窗外下起了雨。", "天亮了。"], profile.Boundaries.Select(b => normalized[b.ContentStart..b.ContentEnd]));
    }

    [Fact]
    public async Task SavedIndexIncludesLateChaptersForPagedReview()
    {
        var book = string.Concat(Enumerable.Range(1, 32).Select(i => $"章 {i}\n正文。\n"));
        var lines = "[" + string.Join(",", Enumerable.Range(0, 32).Select(i => 2 * i + 1)) + "]";
        var (service, input, _, _) = await SetupBookAsync(book, new IndexClient((_, _) => Submit(lines)));
        var preview = await service.AnalyzeBookAsync(input, default);
        var restored = await service.GetLatestChapterSplitProfileAsync(new(input.NovelId, input.AnchorId), default);
        Assert.Equal(32, preview.Boundaries.Count);
        Assert.Equal("章 32", restored!.Boundaries[^1].Title);
    }

    [Fact]
    public async Task ExplicitExternalModeUsesOnlyTheSelectedExecutorAndSameValidation()
    {
        var external = new External();
        var client = new IndexClient((_, _) => throw new InvalidOperationException());
        var (service, input, path, _) = await SetupBookAsync("第一章\n正文\n终章\n最后", client, external);
        var profile = await service.AnalyzeBookAsync(input with { Mode = ReferenceChapterSplitModes.Agy }, default);
        Assert.Equal("agy", profile.ModelProvider);
        Assert.Equal(2, profile.ChapterCount);
        Assert.Empty(client.Requests);
        Assert.DoesNotContain(path, external.Prompt);
        Assert.Contains("3|终章", external.Prompt);
    }

    [Fact]
    public async Task AgyProcessReceivesOnlyPipedInputAndCleansUpAfterSuccessOrCancellation()
    {
        var directories = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new AgyChapterAgent((directory, schema) =>
        {
            directories.Add(directory);
            Assert.Empty(Directory.EnumerateFiles(directory));
            var info = AgyChapterAgent.CreateStartInfo(directory, schema);
            Assert.DoesNotContain(info.ArgumentList, arg => arg.Contains("本段内容"));
            info.ArgumentList.Clear();
            var block = directories.Count == 2;
            const string result = """{"event":"result","result":{"status":"SUCCESS","structured_output":{"lines":[1]}}}""";
            if (OperatingSystem.IsWindows())
            {
                info.FileName = "powershell.exe";
                info.ArgumentList.Add("-NoProfile");
                info.ArgumentList.Add("-NonInteractive");
                info.ArgumentList.Add("-Command");
                info.ArgumentList.Add(block ? "Start-Sleep -Seconds 30" :
                    "if (([Console]::ReadLine() | ConvertFrom-Json).message.content -ne '本段内容') { exit 2 }; " +
                    $"Write-Output '{result}'");
            }
            else
            {
                info.FileName = "/bin/sh";
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add(block ? "sleep 30" : $"read -r input && echo '{result}'");
            }
            if (block) waiting.SetResult();
            return info;
        });
        Assert.Equal("""{"lines":[1]}""", await executor.RunAsync("本段内容", "{}", default));
        using var cancellation = new CancellationTokenSource();
        var running = executor.RunAsync("本段内容", "{}", cancellation.Token).AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.CancelAfter(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.All(directories, d => Assert.False(Directory.Exists(d)));
    }

    [Fact]
    public void AgyResultMustBeUniqueAndSuccessful()
    {
        const string ok = """{"event":"result","result":{"status":"SUCCESS","structured_output":{"lines":[1]}}}""";
        Assert.Equal("""{"lines":[1]}""", AgyChapterAgent.ParseResult("{\"event\":\"message\"}\n" + ok));
        Assert.Throws<InvalidOperationException>(() => AgyChapterAgent.ParseResult(ok + "\n" + ok));
        Assert.Throws<InvalidOperationException>(() => AgyChapterAgent.ParseResult(ok.Replace("SUCCESS", "ERROR")));
        Assert.Throws<InvalidOperationException>(() => AgyChapterAgent.ParseResult("""{"event":"message"}"""));
        var info = AgyChapterAgent.CreateStartInfo(_root, "{}");
        Assert.Contains("--sandbox", info.ArgumentList);
        Assert.Contains("--input-format", info.ArgumentList);
        Assert.Contains(info.ArgumentList, a => a.Contains("read_file(*)") && a.Contains("command(*)"));
        Assert.DoesNotContain("--dangerously-skip-permissions", info.ArgumentList);
        Assert.False(info.UseShellExecute);
    }

    private async Task<(SqliteReferenceMaterializationService, ReferenceChapterIndexRequest, string, InProcessAppEventBus)>
        SetupBookAsync(string source, IChatCompletionClient client, IExternalChapterAgent? external = null)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        await settings.SetSelectedModelAsync("provider/model", "", default);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("拆章" + Guid.NewGuid().ToString("N"), "", ""), default);
        var path = CreateSourceFileWithBom($"{novel.Id}.md", source);
        var anchor = await new SqliteReferenceAnchorService(options, novels).RegisterMaterializationSourceAsync(
            new(novel.Id, "全书拆章", null, path, "text", "user_provided"), default);
        var events = new InProcessAppEventBus();
        var service = new SqliteReferenceMaterializationService(options, events: events,
            indexAnalyzer: new ReferenceChapterIndexAnalyzer(settings, client, external));
        return (service, new(novel.Id, anchor.AnchorId, Guid.NewGuid(), ReferenceChapterSplitModes.Agent, anchor.SourceFileHash), path, events);
    }

    private static ChatToolCall Submit(string lines) => new("submit", "submit_headings", "{\"lines\":" + lines + "}");

    private sealed class External : IExternalChapterAgent
    {
        public string Prompt { get; private set; } = "";
        public ValueTask<string> RunAsync(string prompt, string jsonSchema, CancellationToken cancellationToken)
        {
            Prompt = prompt;
            return ValueTask.FromResult("""{"lines":[1,3]}""");
        }
    }

    private sealed class IndexClient(Func<ChatCompletionRequest, int, ChatToolCall> respond,
        Func<int, CancellationToken, Task>? beforeResponse = null) : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (beforeResponse is not null) await beforeResponse(Requests.Count, cancellationToken);
            await Task.Yield();
            yield return new(ChatCompletionStreamEventKind.Thinking, "核对");
            yield return new(ChatCompletionStreamEventKind.ToolCall, ToolCall: respond(request, Requests.Count));
        }

        public ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
