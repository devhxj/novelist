using System.Text;
using System.Text.Json;
using Novelist.Agent;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceBookTests
{
    [Fact]
    public async Task RankAuthorTechniquesOfflineWithinSelection()
    {
        var pack = new AuthorPack("p", 1, "对白", "作者", 1, "model", [],
        [
            new("dialogue", "在路上闲谈", "相互打趣", [new(1, 1, 10), new(2, 2, 20)]),
            new("dialogue", "故人重逢", "先问一句家常", [new(1, 3, 30)]),
            new("dialogue", "故人重逢时心存怨恨", "冷嘲热讽", [new(2, 1, 15)]),
            new("plot", "故人重逢", "安排意外", [new(1, 2, 25)])
        ]);
        var binding = new AuthorPackBinding(pack.Id, new(Plot: 0), SourceId: 1);
        var retrieval = new AuthorPackRetrieval(null, null, null);
        var guide = await retrieval.ResolveAsync(pack, binding, "故人重逢时心存怨恨", default);
        Assert.True(guide.RankedByScene);
        const string reunion = "对白风格 70/100 · 单书观察 · 故人重逢 → 先问一句家常";
        const string chatting = "对白风格 70/100 · 2 部作品共性 · 在路上闲谈 → 相互打趣";
        Assert.Equal([reunion, chatting], guide.Guidance.Split('\n'));
        var fallback = await retrieval.ResolveAsync(pack, binding, "一场雷雨", default);
        Assert.False(fallback.RankedByScene);
        Assert.Equal([chatting, reunion], fallback.Guidance.Split('\n'));
        Assert.Equal(fallback, await retrieval.ResolveAsync(pack, binding, "", default));
    }

    [Fact]
    public async Task AuthorPackCacheInvalidation()
    {
        var story = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(story);
        var options = CreateOptions();
        var settings = new FileSystemAppSettingsService(options);
        var anchors = new SqliteReferenceAnchorService(options, new FileSystemNovelService(options));
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        var client = new IndexClient((_, n) => n % 2 == 1
            ? new("build", "submit_author_techniques", """
                {"items":[{"dimension":"voice","situation":"对峙","method":"言语克制","refs":[1]}]}
                """)
            : new("review", "review_author_techniques", """{"accepted":[1]}"""));
        var packs = new AuthorPackService(new ReferenceCorpusDatabasePathResolver(options), anchors, service,
            new AuthorPackAnalyzer(settings, client));
        var request = new BuildAuthorPack(book.NovelId, "测试", [book.AnchorId]);
        var pack = await packs.BuildAsync(request, null, default);
        var progress = new List<AuthorPackProgress>();
        async Task Update(bool force = false)
        {
            progress.Clear();
            pack = await packs.BuildAsync(request with
                { Id = pack.Id, ExpectedVersion = pack.Version, ForceRebuild = force }, progress.Add, default);
        }
        await Update();
        Assert.Equal(1, progress[^1].ReusedBooks);
        Assert.Equal(2, client.Requests.Count);
        await Update(true);
        Assert.Equal(0, progress[^1].ReusedBooks);
        Assert.Equal(4, client.Requests.Count);
        await settings.SetSelectedModelAsync("provider/model", "high", default);
        await Update();
        Assert.Equal(6, client.Requests.Count);
        await settings.SetSelectedModelAsync("provider/new", "high", default);
        await Update();
        Assert.Equal(8, client.Requests.Count);
        await using var db = await OpenConnectionAsync(options);
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE author_book_summaries SET document=json_set(document,'$[0].method','伪造的写法')";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await Update();
        Assert.Equal(10, client.Requests.Count);
        Assert.Equal("言语克制", Assert.Single(pack.Techniques).Method);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => packs.BuildAsync(
            request with { Id = pack.Id, ExpectedVersion = pack.Version }, p =>
            {
                if (p.Stage == "核对并保存") cancellation.Cancel();
            }, cancellation.Token).AsTask());
        Assert.Equal(pack.Version, Assert.Single(await packs.ListAsync(book.NovelId, default)).Version);
        await anchors.DeleteAnchorAsync(book.NovelId, book.AnchorId, default);
        command.CommandText = "SELECT COUNT(*) FROM author_book_summaries";
        Assert.Equal(0L, await command.ExecuteScalarAsync());
        Assert.False(Assert.Single(await packs.ListAsync(book.NovelId, default)).Available);
    }

    [Fact]
    public async Task AuthorPackMergePreservesOffsets()
    {
        var options = CreateOptions();
        var chapters = Enumerable.Range(1, 100).Select(i => new ReferenceStoryEvidence<ReferenceStoryEvent>(
            i, i * 100, new("", $"第{i}次出发", "", $"旅人走过第{i}座桥。"))).ToArray();
        var profile = new ReferenceStoryProfile(88, "split", "model", 100, [], chapters, []);
        var client = new IndexClient((request, n) =>
        {
            if (n % 2 == 0) return new("review", "review_author_techniques", """{"accepted":[1]}""");
            var refs = n switch { 1 => "[1]", 3 => "[4]", _ => "[1,2]" };
            if (n == 3) Assert.Contains("第100座桥", request.Messages.Last().Content);
            if (n == 5) Assert.DoesNotContain("第100座桥", request.Messages.Last().Content);
            return new("extract", "submit_author_techniques", $$$"""
                {"items":[{"dimension":"plot","situation":"过渡","method":"用重复的行动串起旅程","refs":{{{refs}}}}]}
                """);
        });
        var analyzer = new AuthorPackAnalyzer(new FileSystemAppSettingsService(options), client);
        var checks = 0;
        var result = await analyzer.AnalyzeAsync(new("offline", "test", ""),
            [new(new(88, "旅途", "hash", "split", "generation"), profile)], null,
            _ => { checks++; return ValueTask.CompletedTask; }, default);
        Assert.Equal(6, checks);
        Assert.Equal([100, 10000], Assert.Single(result).Evidence.Select(e => e.Offset));
    }

    [Fact]
    public async Task AuthorPackUpdatesAndTransfer()
    {
        var story = StoryClient((_, n) => n % 2 == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(story);
        var options = CreateOptions();
        var settings = new FileSystemAppSettingsService(options);
        var anchors = new SqliteReferenceAnchorService(options, new FileSystemNovelService(options));
        var novel = book.NovelId;
        var other = await anchors.RegisterMaterializationSourceAsync(
            new(novel, "另一书", "甲", CreateSourceFile("second.txt", Story + "窗外日光很亮。"), "text", "user_provided"), default);
        var p = await service.AnalyzeBookAsync(ChapterIndexFixture.Request(other), default);
        await service.ConfirmChapterSplitAsync(new(novel, other.AnchorId, p.SplitProfileId), default);
        var client = new IndexClient((request, n) =>
        {
            var prompt = request.Messages.Last().Content;
            if (n % 2 == 1)
            {
                Assert.Equal("submit_author_techniques", Assert.Single(request.Tools!).Name);
                if (prompt.Contains(FirstQuote))
                {
                    Assert.DoesNotContain("书2", prompt);
                    return new("single", "submit_author_techniques", """
                        {"items":[{"dimension":"character","situation":"两人对峙","method":"用取放物件代替直白回答","refs":[1]},
                         {"dimension":"dialogue","situation":"被追问","method":"先沉默再回答","refs":[2]}]}
                        """);
                }
                Assert.DoesNotContain("阿七", prompt);
                Assert.Contains("用取放物件代替直白回答", prompt);
                return new("build", "submit_author_techniques", """
                    {"items":[{"dimension":"character","situation":"两人对峙","method":"用取放物件代替直白回答","refs":[1,3]},
                     {"dimension":"dialogue","situation":"被追问","method":"先沉默再回答","refs":[1]},
                     {"dimension":"plot","situation":"被追问","method":"无依据的示例","refs":[3]}]}
                    """);
            }
            Assert.Equal("review_author_techniques", Assert.Single(request.Tools!).Name);
            return new("review", "review_author_techniques", """{"accepted":[1,2]}""");
        });
        AuthorPackService Packs() => new(new ReferenceCorpusDatabasePathResolver(options), anchors, service,
            new AuthorPackAnalyzer(settings, client));
        var packs = Packs();
        var build = new BuildAuthorPack(novel, "作者包一", [book.AnchorId, other.AnchorId]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => packs.BuildAsync(build, null, default).AsTask());
        Assert.Empty(client.Requests);
        await service.BuildStoryProfileAsync(novel, book.AnchorId, split, null, default);
        await service.BuildStoryProfileAsync(novel, other.AnchorId, p.SplitProfileId, null, default);
        var seed = await packs.BuildAsync(build with { AnchorIds = [book.AnchorId] }, null, default);
        Assert.Equal(2, client.Requests.Count);
        using var interrupted = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => packs.BuildAsync(
            build with { Id = seed.Id, ExpectedVersion = 1 }, step =>
            {
                if (step.Stage == "跨书归纳") interrupted.Cancel();
            }, interrupted.Token).AsTask());
        Assert.Equal(4, client.Requests.Count);
        Assert.Single(Assert.Single(await packs.ListAsync(novel, default)).Sources);
        var steps = new List<AuthorPackProgress>();
        var pack = await Packs().BuildAsync(build with { Id = seed.Id, ExpectedVersion = 1 }, steps.Add, default);
        Assert.Equal(2, steps.Count(s => s.Stage.StartsWith("复用《", StringComparison.Ordinal)));
        Assert.Equal(6, client.Requests.Count);
        Assert.All(client.Requests.Skip(4), request => Assert.DoesNotContain(FirstQuote, request.Messages.Last().Content));
        Assert.Equal(2, pack.Techniques.Length);
        Assert.Equal([book.AnchorId, other.AnchorId], pack.Techniques[0].Evidence.Select(e => e.AnchorId));
        Assert.Empty(await packs.ListAsync(0, default));
        Assert.Empty(await packs.ListAsync(novel + 1, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            packs.BindAsync(novel + 1, null, new(pack.Id, new()), default).AsTask());
        var binding = new AuthorPackBinding(pack.Id, new(Character: 83));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            packs.BindAsync(novel, null, binding with { Strength = new(Character: 0, Dialogue: 0) }, default).AsTask());
        await packs.BindAsync(novel, null, binding, default);
        var guide = await Packs().ResolveAsync(novel, 1, "质问", default);
        Assert.NotNull(guide);
        Assert.Contains("83/100", guide.Guidance);
        Assert.Contains("2 部作品共性", guide.Guidance);
        Assert.Contains("先沉默再回答", guide.Guidance);
        Assert.DoesNotContain("无依据的示例", guide.Guidance);
        Assert.DoesNotContain("阿七", guide.Guidance);
        await packs.BindAsync(novel, 1, binding with { SourceId = other.AnchorId, Review = false }, default);
        var scoped = await packs.ResolveAsync(novel, 1, "对峙", default);
        Assert.NotNull(scoped);
        Assert.False(scoped.Review);
        Assert.DoesNotContain("先沉默再回答", scoped.Guidance);
        Assert.Equal(guide, await packs.ResolveAsync(novel, 2, "质问", default));
        await packs.BindAsync(novel, 1, new("", new()), default);
        Assert.Null(await packs.ResolveAsync(novel, 1, "质问", default));
        await packs.BindAsync(novel, 1, null, default);
        Assert.Equal(guide, await packs.ResolveAsync(novel, 1, "质问", default));
        var updated = await packs.BuildAsync(build with { Id = pack.Id, ExpectedVersion = 2, Name = "改名",
            AnchorIds = [other.AnchorId, book.AnchorId] }, null, default);
        Assert.Equal(3, updated.Version);
        Assert.Equal("改名", updated.Name);
        Assert.Equal(6, client.Requests.Count);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            packs.BuildAsync(build with { Id = pack.Id, ExpectedVersion = 3, ForceRebuild = true }, p =>
            {
                if (p.Stage == "提炼写法") cancel.Cancel();
            }, cancel.Token).AsTask());
        Assert.Equal(3, Assert.Single(await packs.ListAsync(novel, default)).Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            packs.BuildAsync(build with { Id = pack.Id, ExpectedVersion = 1 }, null, default).AsTask());
        Assert.Equal(6, client.Requests.Count);
        var data = await packs.ExportAsync(novel, pack.Id, default);
        var raw = Encoding.UTF8.GetString(data);
        Assert.DoesNotContain(pack.Id, raw);
        Assert.DoesNotContain(split, raw);
        Assert.DoesNotContain(book.SourceFileHash, raw);
        Assert.DoesNotContain("quote", raw);
        var imported = await packs.ImportAsync(0, data, default);
        Assert.NotEqual(pack.Id, imported.Id);
        Assert.True(imported.Imported);
        Assert.Equal(2, imported.Sources.Length);
        Assert.DoesNotContain(imported.Sources, s => s.Title == other.Title);
        await packs.BindAsync(novel, 1, new(imported.Id, new(Dialogue: 0)), default);
        var filtered = await packs.ResolveAsync(novel, 1, "质问", default);
        Assert.DoesNotContain("先沉默再回答", filtered!.Guidance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => packs.DeleteAsync(novel, imported.Id, default).AsTask());
        await packs.DeleteAsync(0, imported.Id, default);
        Assert.Null(await packs.ResolveAsync(novel, 1, "质问", default));
        await service.BuildStoryProfileAsync(novel, book.AnchorId, split, null, default);
        var invalid = Assert.Single(await packs.ListAsync(novel, default));
        Assert.False(invalid.Available);
        Assert.Empty(invalid.Techniques);
        await Assert.ThrowsAsync<InvalidOperationException>(() => packs.ExportAsync(novel, pack.Id, default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => packs.ResolveAsync(novel, 2, "质问", default).AsTask());
        var rebuilt = await Packs().BuildAsync(build with { Id = pack.Id, ExpectedVersion = 3 }, null, default);
        Assert.Equal(10, client.Requests.Count);
        Assert.Equal(4, rebuilt.Version);
        Assert.True(Assert.Single(await packs.ListAsync(novel, default)).Available);
        await using (var db = await OpenConnectionAsync(options))
        {
            await using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE author_packs SET document=json_set(document,'$.techniques[0].method','不应复用')
                WHERE id=$id
                """;
            command.Parameters.AddWithValue("$id", pack.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var repaired = await Packs().BuildAsync(build with { Id = pack.Id, ExpectedVersion = 4 }, null, default);
        Assert.Equal(12, client.Requests.Count);
        Assert.DoesNotContain(repaired.Techniques, t => t.Method == "不应复用");
        var reduced = await Packs().BuildAsync(build with { Id = pack.Id, ExpectedVersion = 5,
            AnchorIds = [book.AnchorId] }, null, default);
        Assert.Equal(12, client.Requests.Count);
        Assert.All(reduced.Techniques.SelectMany(t => t.Evidence), e => Assert.Equal(book.AnchorId, e.AnchorId));
        await packs.DeleteAsync(novel, pack.Id, default);
        Assert.Empty(await packs.ListAsync(novel, default));
    }

    [Theory]
    [InlineData(2, "voice", "[1]", 1)]
    [InlineData(1, "voice", "[2]", 2)]
    [InlineData(1, "voice", "[1,1]", 2)]
    [InlineData(1, "invalid", "[1]", 1)]
    public async Task AuthorPackRejectsInvalidEvidence(int id, string dimension, string accepted, int expectedCalls)
    {
        var (service, book, split, _) = await StoryFixtureAsync(StoryClient((_, n) =>
            n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true)));
        var options = CreateOptions();
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        var client = new IndexClient((_, n) => n == 1
            ? new("build", "submit_author_techniques", $$$"""
                {"items":[{"dimension":"{{{dimension}}}","situation":"对峙","method":"言语克制","refs":[{{{id * 6}}}]}]}
                """)
            : new("review", "review_author_techniques", "{\"accepted\":" + accepted + "}"));
        var packs = new AuthorPackService(new ReferenceCorpusDatabasePathResolver(options),
            new SqliteReferenceAnchorService(options, new FileSystemNovelService(options)), service,
            new AuthorPackAnalyzer(new FileSystemAppSettingsService(options), client));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            packs.BuildAsync(new(book.NovelId, "测试", [book.AnchorId]), null, default).AsTask());
        Assert.Equal(expectedCalls, client.Requests.Count);
        Assert.Empty(await packs.ListAsync(book.NovelId, default));
    }
}
