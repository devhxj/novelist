using System.Text.Json;
using Novelist.Agent;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceBookTests
{
    [Fact]
    public async Task ReadV2WithoutModelCalls()
    {
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = """
            INSERT INTO reference_story_profiles (generation, split_profile_id, config_hash, model)
            SELECT 'reviewed-v2-test', split_profile_id, 'v2', model FROM reference_story_profiles WHERE published=1;
            UPDATE reference_story_notes SET generation='reviewed-v2-test',
              notes=json_remove(notes, '$.checksum', '$.usage',
                  '$.accepted.characters[0].personIdentity', '$.accepted.characters[0].targetIdentity');
            DELETE FROM reference_story_profiles WHERE published=1;
            UPDATE reference_story_profiles SET published=1 WHERE generation='reviewed-v2-test';
            """;
        await sql.ExecuteNonQueryAsync();

        var profile = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.NotNull(profile);
        Assert.Equal([1, 2], profile.CharacterHistory("沈舟").Select(c => c.Chapter));
        Assert.Equal(2, profile.Reviews.Count);
        Assert.Empty(profile.Usage);
        Assert.Contains("没有用量记录", profile.DescribeUsage());
        Assert.Equal(4, client.Requests.Count);
    }

    [Fact]
    public async Task RecheckDraftBeforePublish()
    {
        var client = StoryClient((_, n) => n % 2 == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = "SELECT generation FROM reference_story_profiles WHERE published=1";
        var previous = await sql.ExecuteScalarAsync();
        void DamageDraft(ReferenceStoryProgress progress)
        {
            if (progress.Completed != progress.Total) return;
            using var damage = db.CreateCommand();
            damage.CommandText = """
                UPDATE reference_story_notes SET notes=json_set(notes,'$.usage.requests',0)
                WHERE chapter_index=1 AND generation IN (SELECT generation FROM reference_story_profiles WHERE published=0)
                """;
            Assert.Equal(1, damage.ExecuteNonQuery());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, DamageDraft, default).AsTask());
        Assert.Equal(previous, await sql.ExecuteScalarAsync());
        var profile = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.NotNull(profile);
        Assert.Equal(4, profile.Usage.Sum(item => item.Requests));
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.NotEqual(previous, await sql.ExecuteScalarAsync());
        Assert.Equal(12, client.Requests.Count);
    }

    [Fact]
    public async Task ZeroUsageDiffersFromMissing()
    {
        var client = new IndexClient((_, n) => n switch
        {
            1 => StoryCall(FirstQuote),
            3 => StoryCall(SecondQuote, true),
            _ => ReviewCall()
        }, usageFrames: n => n <= 2 ? ["""{"total_tokens":0}"""] : []);
        var (service, book, split, _) = await StoryFixtureAsync(client);
        var profile = await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.Equal(new ReferenceStoryUsage(1, 2, 2, 0), Assert.Single(profile.Through(1).Usage));
        Assert.Contains("已报告 0 Token", profile.Through(1).DescribeUsage());
        Assert.DoesNotContain("未报告", profile.Through(1).DescribeUsage());
        Assert.Contains("2 次未报告", profile.DescribeUsage());
    }

    [Fact]
    public async Task ResumeCountsUsageOnce()
    {
        var client = new IndexClient((_, n) => n switch
        {
            1 => StoryCall(FirstQuote),
            3 => StoryCall(SecondQuote, true),
            _ => ReviewCall()
        }, usageFrames: n => n switch
        {
            1 => ["""{"total_tokens":10}""", """{"total_tokens":15}""", """{"total_tokens":15}"""],
            2 => ["""{"input_tokens":7,"output_tokens":3}"""],
            3 => ["""{"prompt_tokens":5,"completion_tokens":4}"""],
            _ => ["""{"total_tokens":-10}"""]
        });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, _ => cancel.Cancel(), cancel.Token).AsTask());
        var progress = new List<ReferenceStoryProgress>();
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, progress.Add, default);
        Assert.Equal([0, 2], progress.Select(p => p.NewRequests));
        var read = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, null, null, default);
        Assert.NotNull(read);
        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(new ReferenceStoryUsage(1, 2, 2, 25), Assert.Single(read.Through(1).Usage));
        Assert.Equal(new ReferenceStoryUsage(2, 2, 1, 9), read.Usage[1]);
        Assert.Contains("34 Token", read.DescribeUsage());
        Assert.Contains("1 次未报告", read.DescribeUsage());
    }

    [Fact]
    public void DisambiguateAliasesAndTargets()
    {
        var builder = new StoryProfileBuilder("东城药师受托送信。西城船夫受托送信。");
        ReferenceCharacterChange Change(string name, string identity, string target, string targetIdentity,
            string state, string quote) =>
            new(name, "", "", "送信", "", target, state, "", quote, identity, targetIdentity);
        const string first = "东城药师受托送信。";
        const string second = "西城船夫受托送信。";
        var names = new[]
        {
            Change("林安", "药师", "", "", "", first) with { Alias = "老林", Knowledge = "药方" },
            Change("林安", "船夫", "", "", "", second) with { Alias = "老林", Knowledge = "航路" },
            Change("委托人", "", "林安", "药师", "信任", first),
            Change("委托人", "", "老林", "船夫", "怀疑", second)
        };
        builder.Append(1, 0, first.Length + second.Length,
            new(new(names, [], []), new(1, 0, 0, 0)));
        var index = StoryCharacterIndex.From(builder.ToProfile(1, "test", "model", 1).Characters);
        Assert.Equal(2, index.Relationships("委托人").Count());
        Assert.Empty(index.History("老林"));
        Assert.Contains("同名", builder.Recall("老林", 1));
        Assert.Contains("航路", builder.Recall("#3", 1));
        Assert.DoesNotContain("药方", builder.Recall("#3", 1));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid-json")]
    [InlineData("altered")]
    [InlineData("boundary")]
    public async Task ReplayOnlyVerifiedPrefix(string damage)
    {
        var lines = new[] { FirstQuote, SecondQuote, "沈舟拿出包袱里的旧信。", "他向师父交还了令牌。" };
        var story = string.Join("\n", lines.Select((line, i) => $"第{i + 1}章\n{line}"));
        var client = StoryClient((_, n) => StoryCall(lines[n - 1]));
        var (service, book, split, _) = await StoryFixtureAsync(client, source: story, headings: [1, 3, 5, 7]);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BuildStoryProfileAsync(
            book.NovelId, book.AnchorId, split, p => { if (p.Completed == 3) cancel.Cancel(); }, cancel.Token).AsTask());
        Assert.Equal(6, client.Requests.Count);

        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = damage switch
        {
            "missing" => "DELETE FROM reference_story_notes WHERE chapter_index=2",
            "invalid-json" => "UPDATE reference_story_notes SET notes='{' WHERE chapter_index=2",
            "altered" => """
                UPDATE reference_story_notes SET notes=json_set(notes,'$.accepted.characters[0].knowledge','伪造记录')
                WHERE chapter_index=2
                """,
            _ => "UPDATE reference_story_notes SET part_end=part_end+1 WHERE chapter_index=2"
        };
        Assert.Equal(1, await sql.ExecuteNonQueryAsync());
        var replay = StoryClient((request, n) =>
        {
            Assert.Contains(lines[n], request.Messages.Last().Content);
            Assert.DoesNotContain("伪造记录", request.Messages.Last().Content);
            return StoryCall(lines[n]);
        });
        var options = CreateOptions();
        var resumed = new SqliteReferenceMaterializationService(options,
            storyAnalyzer: new ReferenceStoryAnalyzer(new FileSystemAppSettingsService(options), replay));
        var progress = new List<ReferenceStoryProgress>();
        var profile = await resumed.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, progress.Add, default);
        Assert.Equal([true, false, false, false], progress.Select(p => p.Reused));
        Assert.Equal(6, replay.Requests.Count);
        Assert.Equal(lines, profile.Characters.Select(c => c.Observation.Quote));
        Assert.Equal(4, (await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default))!.Events.Count);
    }

    [Fact]
    public async Task RejectDamagedProfileWithoutWrites()
    {
        var client = StoryClient((_, n) => StoryCall(n == 1 ? FirstQuote : SecondQuote));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE reference_story_notes SET notes='{}' WHERE chapter_index=2";
        Assert.Equal(1, await sql.ExecuteNonQueryAsync());
        Assert.NotNull(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, 1, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default).AsTask());
        sql.CommandText = "SELECT COUNT(*) FROM reference_story_notes";
        Assert.Equal(2L, await sql.ExecuteScalarAsync());
        Assert.Equal(4, client.Requests.Count);
    }

    [Fact]
    public async Task NamesakesAcross128Chapters()
    {
        const int count = 128;
        var lines = Enumerable.Range(1, count).Select(chapter => chapter switch
        {
            1 => "船夫阿七见过白帆，知道渡口有埋伏。",
            2 => "药师阿七只知道城门已经封锁。",
            127 => "船夫阿七当众承认自己就是沈舟。",
            128 => "沈舟记起那面白帆，掉头驶离渡口。",
            _ => $"赶路的客人把第{chapter}封信投入柜中。"
        }).ToArray();
        var story = string.Join("\n", lines.Select((line, i) => $"第{i + 1}章\n{line}"));
        var firstEvent = story.IndexOf(lines[0], StringComparison.Ordinal);
        var client = StoryClient((request, chapter) =>
        {
            var text = request.Messages.Last().Content;
            if (chapter < 127) Assert.DoesNotContain("沈舟", text);
            if (chapter == 127)
            {
                Assert.Contains("船夫", text);
                Assert.Contains("药师", text);
                Assert.Contains("渡口有埋伏", text);
            }
            if (chapter == 128)
            {
                Assert.Contains("渡口有埋伏", text);
                Assert.Contains("阿七 / 沈舟", text);
                Assert.Contains($"事件 第1章 @{firstEvent} ", text);
                Assert.Contains("事件 第127章 ", text);
            }
            var (name, identity, alias, knowledge) = chapter switch
            {
                1 => ("阿七", "船夫", "", "渡口有埋伏"),
                2 => ("阿七", "药师", "", "城门封锁"),
                127 => ("阿七", "船夫", "沈舟", ""),
                128 => ("沈舟", "船夫", "", ""),
                _ => ($"客人{chapter}", "", "", "")
            };
            var quote = lines[chapter - 1];
            var notes = new ReferenceStoryNotes(
                [new(name, alias, "", "出场", knowledge, "", "", "", quote, identity)],
                [new("", quote, "", quote, chapter == 128 ? firstEvent : -1)],
                [new("rhythm", "balanced", "分句推进", "控制停顿", quote, "场景过渡")]);
            return new("submit", "submit_story_notes", "{\"notes\":" + JsonSerializer.Serialize(notes, JsonSerializerOptions.Web) + "}");
        });
        var (service, book, split, _) = await StoryFixtureAsync(client, source: story,
            headings: Enumerable.Range(0, count).Select(n => 2 * n + 1).ToArray());
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        var profile = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.NotNull(profile);
        var index = StoryCharacterIndex.From(profile.Characters);
        Assert.Equal([1, 2], index.MatchingIds("阿七"));
        Assert.Null(index.CharacterId("阿七"));
        Assert.Contains("#2", index.Disambiguation("阿七"));
        Assert.Empty(profile.CharacterHistory("阿七"));
        Assert.Equal([1, 127, 128], profile.CharacterHistory("#1").Select(e => e.Chapter));
        Assert.Equal([1, 127, 128], profile.CharacterHistory("沈舟").Select(e => e.Chapter));
        Assert.Equal("城门封锁", Assert.Single(index.Knowledge("#2")).Observation.Knowledge);
        Assert.Equal("渡口有埋伏", Assert.Single(index.Knowledge("沈舟")).Observation.Knowledge);
        Assert.Equal([128, 1], profile.EventChain(profile.Events[^1].Start).Select(e => e.Chapter));
        var earlier = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, 126, default);
        Assert.NotNull(earlier);
        Assert.Empty(earlier.CharacterHistory("沈舟"));
        Assert.Single(earlier.Through(1).CharacterHistory("阿七"));
        Assert.Equal(count, Assert.Single(profile.AuthorPatterns()).ChapterCount);
        Assert.Equal(count * 2, client.Requests.Count);
        Assert.Equal(count * 2, profile.Usage.Sum(u => u.Requests));
        Assert.Contains("未返回", profile.DescribeUsage());

        var options = CreateOptions();
        var tools = new NovelistMafChatToolExecutor(new NovelistMafToolRegistry(
            new RagStoryMemorySearchService(options), null, null, null,
            referenceAnchors: new SqliteReferenceAnchorService(options, new FileSystemNovelService(options)),
            storyProfiles: service));
        async Task<string> Query(string person)
        {
            var response = await tools.ExecuteAsync(new(book.NovelId, "story", 1),
                new("lookup", "get_reference_story_profile", JsonSerializer.Serialize(new
                {
                    anchor_id = book.AnchorId, section = "knowledge", person
                })), default);
            Assert.True(response.Success, response.Error);
            return response.Data!.Value.GetString()!;
        }
        var choices = await Query("阿七");
        Assert.Contains("#1", choices);
        Assert.Contains("#2", choices);
        Assert.DoesNotContain("埋伏", choices);
        Assert.Contains("城门封锁", await Query("#2"));
        Assert.DoesNotContain("埋伏", await Query("#2"));
    }
}
