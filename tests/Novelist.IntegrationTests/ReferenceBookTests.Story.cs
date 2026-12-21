using Novelist.Agent;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceBookTests
{
    private const string FirstQuote = "阿七收起信，没回答。";
    private const string SecondQuote = "阿七亮出令牌，承认自己是沈舟。";
    private const string Story = "第一章 雨\n" + FirstQuote + "\n第二章 晴\n" + SecondQuote;

    private static ChatToolCall StoryCall(string quote, bool reveal = false) =>
        new("story", "submit_story_notes", $$$"""
            {"notes":{"characters":[{"person":"阿七","alias":"{{{(reveal ? "沈舟" : "")}}}","goal":"守信",
            "action":"{{{(reveal ? "表明身份" : "沉默")}}}","knowledge":"{{{(reveal ? "身份已公开" : "")}}}","target":"师父","relationship":"戒备",
            "personIdentity":"","targetIdentity":"","inference":"可能在试探","quote":"{{{quote}}}"}],
            "events":[{"cause":"","action":"行动","consequence":"","quote":"{{{quote}}}","priorEventStart":-1}],
            "craft":[{"feature":"subtext","label":"withheld_answer","method":"用动作代替回答",
            "effect":"留下疑问","situation":"被追问时","quote":"{{{quote}}}"}]}}
            """);

    private static ChatToolCall ReviewCall(string character = "supported", string events = "supported",
        string craft = "supported") => new("review", "submit_story_review", $$$"""
        {"verdicts":[{"id":"c0","status":"{{{character}}}"},{"id":"e0","status":"{{{events}}}"},
         {"id":"a0","status":"{{{craft}}}"}]}
        """);

    private static IndexClient StoryClient(Func<ChatCompletionRequest, int, ChatToolCall> analyze,
        Func<ChatCompletionRequest, int, ChatToolCall>? review = null)
    {
        var reads = 0;
        var reviews = 0;
        return new IndexClient((request, _) =>
            request.Tools!.Any(t => t.Name == "submit_story_review")
                ? review?.Invoke(request, ++reviews) ?? ReviewCall()
                : analyze(request, ++reads));
    }

    private async Task<(SqliteReferenceMaterializationService Service, ReferenceAnchorPayload Book, string Split, string Path)>
        StoryFixtureAsync(IChatCompletionClient client, bool confirmed = true, string source = Story,
            bool workspace = false, int[]? headings = null)
    {
        var options = CreateOptions();
        await InitializeAsync(options);
        var settings = new FileSystemAppSettingsService(options);
        await settings.SetSelectedModelAsync("provider/model", "", default);
        var novels = new FileSystemNovelService(options, settings);
        var novel = await novels.CreateNovelAsync(new CreateNovelPayload("画像", "", ""), default);
        var file = CreateSourceFileWithBom("story.md", source.Replace("\n", "\r\n"));
        var book = await new SqliteReferenceAnchorService(options, novels).RegisterMaterializationSourceAsync(
            new(workspace ? 0 : novel.Id, "曲折", "甲", file, "text", "user_provided",
                Visibility: workspace ? ReferenceCorpusVisibilities.Workspace : ReferenceCorpusVisibilities.Private), default);
        var service = new SqliteReferenceMaterializationService(options, indexAnalyzer: new ChapterIndexFixture(headings ?? [1, 3]),
            storyAnalyzer: new ReferenceStoryAnalyzer(settings, client));
        var split = await service.AnalyzeBookAsync(ChapterIndexFixture.Request(book), default);
        if (confirmed) await service.ConfirmChapterSplitAsync(new(book.NovelId, book.AnchorId, split.SplitProfileId), default);
        return (service, book, split.SplitProfileId, file);
    }

    [Fact]
    public async Task ChatRespectsProfileCutoff()
    {
        var client = StoryClient((request, n) =>
        {
            Assert.Equal(["recall_story", "read_story_evidence", "submit_story_notes"], request.Tools!.Select(t => t.Name));
            if (n == 1) Assert.DoesNotContain("沈舟", request.Messages.Last().Content);
            return n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true);
        });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        var result = await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(2, result.CharacterHistory("沈舟").Count());
        Assert.Equal(Story.IndexOf(SecondQuote, StringComparison.Ordinal), result.Characters[1].Start);
        Assert.Equal(2, Assert.Single(result.AuthorPatterns()).ChapterCount);
        Assert.Equal(2, result.Events.Count);
        var earlier = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, null, 1, default);
        Assert.NotNull(earlier);
        Assert.Empty(earlier.CharacterHistory("沈舟"));
        Assert.Single(earlier.Events);
        Assert.Equal(1, Assert.Single(earlier.AuthorPatterns()).ChapterCount);
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId + 1, book.AnchorId, null, null, default));

        var options = CreateOptions();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new RagStoryMemorySearchService(options), null, null, null,
            referenceAnchors: new SqliteReferenceAnchorService(options, new FileSystemNovelService(options)),
            storyProfiles: service));
        foreach (var section in new[] { "author", "character", "events" })
        {
            var call = new ChatToolCall("read", "get_reference_story_profile",
                $$$"""{"anchor_id":{{{book.AnchorId}}},"section":"{{{section}}}","through_chapter":1}""");
            var response = await tools.ExecuteAsync(new(book.NovelId, "session", 1), call, default);
            Assert.True(response.Success, response.Error);
            var answer = response.Data!.Value.GetString();
            Assert.Contains("第1章", answer);
            Assert.DoesNotContain("沈舟", answer);
            Assert.DoesNotContain(FirstQuote, answer);
        }
        Assert.Equal(4, client.Requests.Count);
        foreach (var section in new[] { "relations", "knowledge" })
        {
            var call = new ChatToolCall("state", "get_reference_story_profile",
                $$$"""{"anchor_id":{{{book.AnchorId}}},"section":"{{{section}}}","person":"沈舟","through_chapter":2}""");
            var response = await tools.ExecuteAsync(new(book.NovelId, "session", 1), call, default);
            Assert.True(response.Success, response.Error);
            Assert.Contains(section == "relations" ? "师父" : "身份已公开", response.Data!.Value.GetString());
        }
    }

    [Fact]
    public async Task CompareDistinctBooksByFeatureAndLabel()
    {
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        var other = book with { AnchorId = book.AnchorId + 1, SourceFileHash = "other" };
        Assert.True(ReferenceStoryProfiles.CanCompare(book, other));
        Assert.False(ReferenceStoryProfiles.CanCompare(book, other with { SourceFileHash = book.SourceFileHash }));
        Assert.False(ReferenceStoryProfiles.CanCompare(book, other with { Author = "乙" }));
        Assert.False(ReferenceStoryProfiles.CanCompare(book with { Author = "" }, other with { Author = "" }));
        var profile = await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        var peer = profile.Through(1) with { AnchorId = other.AnchorId };
        var common = Assert.Single(profile.AuthorObservations(peer));
        Assert.Equal(2, common.Pattern.ChapterCount);
        Assert.Equal(1, common.Peer!.ChapterCount);
        var evidence = peer.Craft[0];
        var different = evidence with { Observation = evidence.Observation with { Label = "displaced_topic" } };
        Assert.Empty(profile.AuthorObservations(peer with { Craft = [different] }));
    }

    [Fact]
    public async Task EmptyDraftKeepsPublishedProfile()
    {
        var client = StoryClient((_, n) => n is 3 or 4
            ? new("empty", "submit_story_notes", """{"notes":{"characters":[],"events":[],"craft":[]}}""")
            : n % 2 == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        Task<ReferenceStoryProfile> Build() => service.BuildStoryProfileAsync(
            book.NovelId, book.AnchorId, split, null, default).AsTask();
        await Build();
        await Assert.ThrowsAsync<InvalidOperationException>(Build);
        var previous = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.Equal(2, previous!.Craft.Count);
        Assert.Equal(2, (await Build()).Craft.Count);
        Assert.Equal(10, client.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedBooksHideProfiles(bool workspace)
    {
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client, workspace: workspace);
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        var options = CreateOptions();
        var anchors = new SqliteReferenceAnchorService(options, new FileSystemNovelService(options));
        await anchors.DeleteAnchorAsync(book.NovelId, book.AnchorId, default);
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
        Assert.Null(await service.GetStoryProfileAsync(1, book.AnchorId, null, null, default));
        if (!workspace)
        {
            await using var db = await OpenConnectionAsync(options);
            await using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM reference_story_notes";
            Assert.Equal(0L, await count.ExecuteScalarAsync());
        }
    }

    [Fact]
    public async Task ModelChangeResetsDraft()
    {
        var client = StoryClient((_, n) => n <= 2 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, path) = await StoryFixtureAsync(client);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BuildStoryProfileAsync(
            book.NovelId, book.AnchorId, split, _ => cancel.Cancel(), cancel.Token).AsTask());
        await new FileSystemAppSettingsService(CreateOptions()).SetSelectedModelAsync("provider/different", "", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BuildStoryProfileAsync(
            book.NovelId, book.AnchorId, split, progress =>
            {
                Assert.False(progress.Reused);
                if (progress.Completed == progress.Total) File.AppendAllText(path, "新增文字");
            }, default).AsTask());
        Assert.Equal(6, client.Requests.Count);
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
    }

    [Theory]
    [InlineData("重复出现的证据。", "重复出现的证据。重复出现的证据。")]
    [InlineData("虚构的原文证据。", "没有这条证据。")]
    public async Task EvidenceMustBeUnique(string quote, string content)
    {
        var client = new IndexClient((_, _) => StoryCall(quote));
        var (service, book, split, _) = await StoryFixtureAsync(client, source: Story.Replace(FirstQuote, content));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default).AsTask());
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
    }

    [Fact]
    public async Task ResumePreservesPublishedProfile()
    {
        var client = StoryClient((_, n) => n switch
        {
            1 or 3 => StoryCall(FirstQuote),
            2 => StoryCall(SecondQuote, true),
            _ => StoryCall("书里从来没有写过这句话。")
        });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default).AsTask());
        Assert.Equal(2, (await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default))!.Events.Count);
        var next = StoryClient((_, _) => StoryCall(SecondQuote, true));
        var options = CreateOptions();
        var resumed = new SqliteReferenceMaterializationService(options,
            storyAnalyzer: new ReferenceStoryAnalyzer(new FileSystemAppSettingsService(options), next));
        var progress = new List<ReferenceStoryProgress>();
        await resumed.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, progress.Add, default);
        Assert.Equal(2, next.Requests.Count);
        Assert.Equal([true, false], progress.Select(p => p.Reused));
    }

    [Fact]
    public async Task RequireConfirmedUnchangedSource()
    {
        var client = new IndexClient((_, _) => StoryCall(FirstQuote));
        var (service, book, split, file) = await StoryFixtureAsync(client, confirmed: false);
        Task Build() => service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default).AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(Build);
        await service.ConfirmChapterSplitAsync(new(book.NovelId, book.AnchorId, split), default);
        await File.AppendAllTextAsync(file, "变化");
        await Assert.ThrowsAsync<InvalidOperationException>(Build);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task CancelLongChapterKeepsDraft()
    {
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) :
            n == 2 ? StoryCall("转过身他走了。") : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client,
            source: Story.Replace(FirstQuote, FirstQuote + new string('风', 12000) + "转过身他走了。"), workspace: true);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BuildStoryProfileAsync(
            0, book.AnchorId, split, _ => cancellation.Cancel(), cancellation.Token).AsTask());
        Assert.Null(await service.GetStoryProfileAsync(0, book.AnchorId, split, null, default));
        var result = await service.BuildStoryProfileAsync(0, book.AnchorId, split, null, default);
        Assert.Equal(6, client.Requests.Count);
        var pattern = Assert.Single(result.AuthorPatterns());
        Assert.Equal(2, pattern.ChapterCount);
        Assert.Equal(3, pattern.Examples.Count);
        Assert.NotNull(await service.GetStoryProfileAsync(1, book.AnchorId, null, 2, default));
    }
}
