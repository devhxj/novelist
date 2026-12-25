using System.Runtime.CompilerServices;
using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Novelist.App.Desktop;
using Novelist.App.UI;
using Novelist.App.UI.Components.Chat;
using Novelist.App.UI.Components.Reference;
using Novelist.App.UI.Theme;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

[Collection("AwAUI desktop")]
public sealed class AuthorPackWritingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("author-tests-");
    private const string Portable = """
        {"format":1,"name":"灯影","author":"测试署名","books":1,"techniques":[
          {"dimension":"voice","situation":"人物迟疑","method":"借光线变化表现犹豫","evidence":[{"anchorId":1,"chapter":2,"offset":15}]}]}
        """;

    private async Task<(DesktopAppRuntime Runtime, long Novel, string Pack)> SetupAsync(Writer client)
    {
        var options = new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root.FullName, "config"), DefaultDataDirectory = Path.Combine(_root.FullName, "data"),
            EnableLegacyMigration = false
        };
        var runtime = DesktopAppRuntime.Create(options, completion: client);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, default);
        var novel = await runtime.Novels.CreateNovelAsync(new("河岸", "", "冒险"), default);
        var chapter = await runtime.Chapters.CreateChapterAsync(new(novel.Id, "启程"), default);
        await runtime.Chapters.SaveContentAsync(new(novel.Id, chapter.FilePath, "船靠岸了。"), default);
        await runtime.Chapters.SaveContentAsync(new(novel.Id, "outlines/001.md", "阿兰决定离开。"), default);
        var provider = new ProviderViewPayload("offline", "离线", "https://offline.invalid/v1",
            "chat_completions", "", "offline", "", "", 0, "custom", [],
            [new ModelInfoPayload("test", "测试", 32000, 8192, false, [], false)]);
        await runtime.Llm.SaveConfigAsync(new([provider]), default);
        var pack = await runtime.AuthorPacks.ImportAsync(novel.Id, Encoding.UTF8.GetBytes(Portable), default);
        await runtime.AuthorPacks.BindAsync(novel.Id, null, new(pack.Id, new()), default);
        return (runtime, novel.Id, pack.Id);
    }

    private static ChatInputPayload Request(long novel) => new("", novel, "续写本章", "offline", "test", "", 1)
        { AuthorWriting = true };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProposeOnlyReviewedText(bool approved)
    {
        var client = new Writer();
        var (app, novel, _) = await SetupAsync(client);
        await using var runtime = app;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var approvals = 0;
        var stages = new List<string?>();
        using var watcher = app.Events.Subscribe<AgentEventPayload>("agent:1", e =>
        {
            if (e.Type == 1) stages.Add(e.AgentType);
            if (e.Phase != "awaiting_approval") return;
            approvals++;
            app.Approvals.CompleteAsync(new(e.ToolId!, approved, ""), timeout.Token).GetAwaiter().GetResult();
        });
        var result = await app.Chat.ChatAsync(Request(novel), timeout.Token);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(["author_plan", "author_draft", "author_review", "author_revision"], stages);
        Assert.Equal(1, approvals);
        Assert.All(client.Requests, r =>
        {
            Assert.DoesNotContain(r.Tools ?? [], t => t.Name is "edit" or "run_subagent" or "get_reference_story_profile");
            var data = string.Join("", r.Messages.Select(m => m.Content));
            Assert.Contains("借光线变化表现犹豫", data);
            Assert.Contains("阿兰决定离开", data);
            Assert.DoesNotContain("测试署名", data);
        });
        Assert.Contains(client.Requests[2].Messages, m => m.Content.Contains("初稿内容"));
        Assert.Contains(client.Requests[3].Messages, m => m.Content.Contains("此时不知去向"));
        var content = await app.Chapters.GetContentAsync(novel, "chapters/001.md", default);
        Assert.Equal(approved ? "船靠岸了。阿兰吹熄了灯。" : "船靠岸了。", content);
        Assert.Contains(approved ? "已保存" : "未写入", result.FinalText);
        var history = await app.Chat.GetSessionMessagesAsync(result.SessionId, default);
        Assert.Contains(history, m => m.AgentType == "author_revision" && m.Content.Contains("吹熄"));
        Assert.DoesNotContain(history, m => m.Content.Contains("借光线变化表现犹豫"));
    }

    [Theory]
    [InlineData("change")]
    [InlineData("cancel")]
    [InlineData("disable")]
    [InlineData("outline")]
    [InlineData("strength")]
    public async Task InterruptionPreventsEdits(string mode)
    {
        var client = new Writer();
        var (app, novel, _) = await SetupAsync(client);
        await using var runtime = app;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var approvals = 0;
        using var watcher = app.Events.Subscribe<AgentEventPayload>("agent:1", e =>
        {
            if (e.Phase == "awaiting_approval") { approvals++; cancel.Cancel(); }
        });
        client.BeforeReply = async n =>
        {
            if (n != 2) return;
            if (mode == "cancel") cancel.Cancel();
            if (mode == "change") await app.Chapters.SaveContentAsync(new(novel, "chapters/001.md", "作者刚写的。"), default);
            if (mode == "outline") await app.Chapters.SaveContentAsync(new(novel, "outlines/001.md", "再次调整。"), default);
            if (mode == "strength")
            {
                var binding = (await app.AuthorPacks.GetSelectionAsync(novel, 1, default)).Effective!;
                await app.AuthorPacks.BindAsync(novel, 1, binding with { Strength = new(Dialogue: 8) }, default);
            }
            if (mode == "disable") await app.AuthorPacks.BindAsync(novel, 1, new("", new()), default);
        };
        Task<ChatResultPayload> Run() => app.Chat.ChatAsync(Request(novel), cancel.Token).AsTask();
        if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else
        {
            var error = await Assert.ThrowsAsync<Novelist.Core.Bridge.BridgeRequestException>(Run);
            Assert.Contains("发生变化", error.Message);
        }
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(0, approvals);
        Assert.Equal(mode == "change" ? "作者刚写的。" : "船靠岸了。",
            await app.Chapters.GetContentAsync(novel, "chapters/001.md", default));
    }

    [Fact]
    public async Task DisabledTurnsOmitGuide()
    {
        var client = new Writer();
        var (app, novel, _) = await SetupAsync(client);
        await using var runtime = app;
        var request = Request(novel) with { AuthorWriting = false };
        var first = await app.Chat.ChatAsync(request, default);
        Assert.Contains(client.Requests[0].Messages, m => m.Content.Contains("借光线变化表现犹豫"));
        await app.AuthorPacks.BindAsync(novel, 1, new("", new()), default);
        await app.Chat.ChatAsync(request with { SessionId = first.SessionId }, default);
        Assert.DoesNotContain(client.Requests[1].Messages, m => m.Content.Contains("借光线变化表现犹豫"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Chat.ChatAsync(Request(novel), default).AsTask());
        Assert.Equal(2, client.Requests.Count);
    }

    [Theory]
    [InlineData("voice", "bogus")]
    [InlineData("anchorId\":1", "anchorId\":2")]
    [InlineData("format\":1", "format\":2")]
    [InlineData("灯影", "C:/Users/sensitive/file")]
    public async Task RejectInvalidPackage(string from, string to)
    {
        var (app, novel, _) = await SetupAsync(new Writer());
        await using var runtime = app;
        var data = Encoding.UTF8.GetBytes(Portable.Replace(from, to));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.AuthorPacks.ImportAsync(novel, data, default).AsTask());
        Assert.Single(await app.AuthorPacks.ListAsync(novel, default));
    }

    [Fact]
    public async Task ExportIsAtomicAndNeverOverwrites()
    {
        var target = Path.Combine(_root.FullName, "source.authorpack");
        var data = Encoding.UTF8.GetBytes(Portable);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AuthorPackManager.SaveExportAsync(target, data, cancellation.Token));
        Assert.Empty(_root.GetFiles());
        await AuthorPackManager.SaveExportAsync(target, data, default);
        await Assert.ThrowsAsync<IOException>(() => AuthorPackManager.SaveExportAsync(target, [1,2], default));
        Assert.Single(_root.GetFiles());
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task RenderInstalledSelection()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var (app, novel, id) = await SetupAsync(new Writer());
        await using var runtime = app;
        var state = HeadlessAppState.Create(runtime);
        var manager = new AuthorPackManager { NovelId = novel };
        state.ActiveNovelIdCell.Value = novel;
        var panel = new AuthorPackSelector { NovelId = novel, Chapter = 1 };
        using var builder = AwAppBuilder.Create().UsePlatform(new HeadlessPlatform())
            .UseSoftwareRenderer().UseTableLayout().UseInlineFormatting()
            .UseWindowOptions(new WindowOptions { Title = "作者包", Size = new Size(1080, 540) });
        var layout = new Div
        {
            Style = "display:flex; flex-direction:row; width:100%; height:100%; padding:16px; gap:16px;",
            Children =
            {
                new Div { Style = "width:620px;", Children = { manager } },
                new Div { Style = "width:248px;", Children = { panel } }
            }
        };
        using var host = builder.CreateHost(Context.Provide(runtime, Context.Provide(state, layout)));
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);
        // SQLite 异步读取结束后，在创建无头界面的线程处理待渲染任务。
        var dispatcher = host.Dispatcher!;
        var drain = dispatcher.GetType().GetMethod("Drain")!.CreateDelegate<Action>(dispatcher);
        var wait = dispatcher.GetType().GetMethod("WaitForWork")!.CreateDelegate<Action<TimeSpan>>(dispatcher);
        host.RunFrame();
        for (var i = 0; i < 150 && (panel.SelectedPackId != id || manager.LoadedCount != 1); i++)
        {
            wait(TimeSpan.FromMilliseconds(10));
            drain();
            host.RunFrame();
        }
        Assert.Equal(1, manager.LoadedCount);
        Assert.Equal(id, panel.SelectedPackId);
        host.RunFrame();
        using var collapsed = host.CaptureSnapshot(1f);
        panel.Toggle();
        for (var i = 0; i < 150 && panel.SelectedPackId != id; i++)
        {
            wait(TimeSpan.FromMilliseconds(10));
            drain();
            host.RunFrame();
        }
        Assert.Equal(id, panel.SelectedPackId);
        host.RunFrame();
        using var expanded = host.CaptureSnapshot(1f);
        Assert.NotNull(collapsed);
        Assert.NotNull(expanded);
        var rgba = expanded.ToRgbaUnpremultiplied();
        Assert.False(rgba.SequenceEqual(collapsed.ToRgbaUnpremultiplied()));
        if (Environment.GetEnvironmentVariable("NOVELIST_SNAPSHOT_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "author-packs.rgba"), rgba);
        }
        IEnumerable<Element> Elements() => AwAuiHeadlessUiTests.Descendants(host.Root.RootElement!);
        void Click(string text)
        {
            var button = Elements().First(e => e.TextContent == text && e.HasClass("inline-flex"));
            host.Root.Input.DispatchClick(button);
            host.RunFrame();
        }
        Click("第 1 章");
        Click("轻度");
        Click("细调");
        var fields = Elements().OfType<InputElement>().Where(e => e.Placeholder != "作者包名称").ToArray();
        Assert.Equal(["40", "30", "20", "35", "30"], fields.Select(f => f.Value));
        Assert.Contains(Elements(), e => e.TextContent == "轻度" && e.HasClass("bg-primary"));
        Assert.All(fields, f => Assert.Equal(fields[0].BoundingRect.Top, f.BoundingRect.Top));
        Assert.True(fields[^1].BoundingRect.Right <= 16 + 620 + 16 + 248);
        if (Environment.GetEnvironmentVariable("NOVELIST_SNAPSHOT_DIR") is { Length: > 0 } folder)
        {
            // 让按钮的颜色过渡完成，截图反映当前选中的强度。
            var transition = System.Diagnostics.Stopwatch.StartNew();
            AwAuiHeadlessUiTests.PumpUntil(host, () => transition.ElapsedMilliseconds >= 260);
            using var detail = host.CaptureSnapshot(1f);
            File.WriteAllBytes(Path.Combine(folder, "author-fine.rgba"), detail!.ToRgbaUnpremultiplied());
        }
        Click("保存选择");
        AwAuiHeadlessUiTests.PumpUntil(host, () => panel.SelectedPackId == id);
        var saved = await runtime.AuthorPacks.GetSelectionAsync(novel, 1, default);
        Assert.Equal(new AuthorPackStrength(), saved.Default?.Strength);
        Assert.Equal(new AuthorPackStrength(40, 30, 20, 35, 30), saved.Chapter?.Strength);
    }

    private sealed class Writer : IChatCompletionClient
    {
        public readonly List<ChatCompletionRequest> Requests = [];
        public Func<int, Task>? BeforeReply;
        public async IAsyncEnumerable<ChatCompletionStreamEvent> StreamChatAsync(ChatCompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (BeforeReply is not null) await BeforeReply(Requests.Count);
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(ChatCompletionStreamEventKind.Content, Requests.Count switch
            {
                1 => "先收行李。", 2 => "初稿内容", 3 => "此时不知去向", _ => "船靠岸了。阿兰吹熄了灯。"
            });
        }
        public ValueTask<string> GenerateTextAsync(ChatCompletionRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult("离岸");
    }

    public void Dispose() => _root.Delete(true);
}
