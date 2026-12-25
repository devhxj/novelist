using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;
using Novelist.Agent;

namespace Novelist.IntegrationTests;

public sealed partial class ReferenceBookTests
{
    [Fact]
    public async Task ResumeOnlyReviewedEvidence()
    {
        using var cancel = new CancellationTokenSource();
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true),
            (_, n) =>
            {
                if (n == 2) cancel.Cancel();
                return ReviewCall("unsupported");
            });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, cancel.Token).AsTask());
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, null, null, default));
        var next = StoryClient((request, _) =>
        {
            Assert.DoesNotContain("戒备", request.Messages.Last().Content);
            Assert.Contains(FirstQuote, request.Messages.Last().Content);
            return StoryCall(SecondQuote, true);
        });
        var options = CreateOptions();
        var resumed = new SqliteReferenceMaterializationService(options,
            storyAnalyzer: new ReferenceStoryAnalyzer(new FileSystemAppSettingsService(options), next));
        var progress = new List<ReferenceStoryProgress>();
        var result = await resumed.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, progress.Add, default);
        Assert.Equal([true, false], progress.Select(p => p.Reused));
        Assert.Equal(2, next.Requests.Count);
        Assert.Equal(2, Assert.Single(result.Characters).Chapter);
        Assert.Equal(1, result.Reviews[0].Unsupported);
    }

    [Fact]
    public async Task KeepLegacyProfileUntilPublish()
    {
        var client = StoryClient((_, n) => n == 1 ? StoryCall(FirstQuote) : StoryCall(SecondQuote, true));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = """
            INSERT INTO reference_story_profiles (generation,split_profile_id,config_hash,model,published)
            VALUES ('unreviewed',$split,'old','test',1);
            """;
        sql.Parameters.AddWithValue("$split", split);
        await sql.ExecuteNonQueryAsync();
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
        sql.CommandText = "SELECT generation FROM reference_story_profiles WHERE published=1";
        Assert.Equal("unreviewed", await sql.ExecuteScalarAsync());
        await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.NotEqual("unreviewed", await sql.ExecuteScalarAsync());
        Assert.NotNull(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
    }

    [Fact]
    public async Task LinkOnlyToReviewedEvents()
    {
        var first = Story.IndexOf(FirstQuote, StringComparison.Ordinal);
        var client = StoryClient((_, n) =>
        {
            if (n == 1) return StoryCall(FirstQuote);
            var second = StoryCall(SecondQuote, true);
            return second with { ArgumentsJson = second.ArgumentsJson.Replace(":-1", ":" + (n == 2 ? first : 5000)) };
        }, (_, _) => ReviewCall(events: "uncertain"));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default).AsTask());
            Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
        }
        Assert.Equal(4, client.Requests.Count);
    }

    [Fact]
    public async Task ExcludeUnsupportedClaims()
    {
        const string hallucination = "已确认城外有三千骑兵";
        var client = StoryClient((request, n) =>
        {
            if (n == 1)
            {
                var forged = StoryCall(FirstQuote);
                return forged with { ArgumentsJson = forged.ArgumentsJson.Replace("\"knowledge\":\"\"", $"\"knowledge\":\"{hallucination}\"") };
            }
            Assert.DoesNotContain(hallucination, request.Messages.Last().Content);
            return StoryCall(SecondQuote, true);
        }, (request, n) =>
        {
            Assert.Contains(request.Messages, m => m.Role == "system" && m.Content.Contains("独立的小说证据审查员"));
            Assert.DoesNotContain(request.Tools!, t => t.Name == "submit_story_notes");
            Assert.DoesNotContain(request.Messages, m => m.Role == "assistant");
            if (n != 1) return ReviewCall();
            Assert.Contains(FirstQuote, request.Messages.Last().Content);
            Assert.Contains(hallucination, request.Messages.Last().Content);
            Assert.Contains("c0 ", request.Messages.Last().Content);
            return ReviewCall("unsupported", "contradicted", "uncertain");
        });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        var result = await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.Equal(2, Assert.Single(result.Characters).Chapter);
        Assert.Equal(2, Assert.Single(result.Events).Chapter);
        Assert.Equal(2, Assert.Single(result.Craft).Chapter);
        Assert.Equal(new ReferenceStoryReview(1, 1, 1, 1), Assert.Single(result.Through(1).Reviews));
        var saved = await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, 1, default);
        Assert.Empty(saved!.Characters);
        Assert.Empty(saved.Events);
        Assert.Empty(saved.Craft);
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var sql = db.CreateCommand();
        sql.CommandText = "SELECT notes FROM reference_story_notes WHERE chapter_index=1";
        var json = Assert.IsType<string>(await sql.ExecuteScalarAsync());
        Assert.Empty(SqliteJson.Deserialize<ReviewedStoryNotes>(json)!.Accepted.Characters);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"id":"c0","status":"supported"},{"id":"c0","status":"supported"}]""")]
    [InlineData("""[{"id":"c0","status":"maybe"},{"id":"e0","status":"supported"},{"id":"a0","status":"supported"}]""")]
    [InlineData("""[{"id":"c0","status":"supported"},{"id":"e0","status":"supported"},{"id":"a0","status":"supported"},{"id":"a1","status":"supported"}]""")]
    public async Task RejectInvalidVerdicts(string verdicts)
    {
        var client = StoryClient((_, _) => StoryCall(FirstQuote),
            (_, _) => new("review", "submit_story_review", "{\"verdicts\":" + verdicts + "}"));
        var (service, book, split, _) = await StoryFixtureAsync(client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BuildStoryProfileAsync(
            book.NovelId, book.AnchorId, split, null, default).AsTask());
        Assert.Null(await service.GetStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default));
        await using var db = await OpenConnectionAsync(CreateOptions());
        await using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM reference_story_notes";
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task RecallOnlyEarlierEvidence()
    {
        var at = Story.IndexOf(FirstQuote, StringComparison.Ordinal);
        var client = StoryClient((request, n) =>
        {
            if (n == 1) return StoryCall(FirstQuote);
            if (n == 2) return new("recall", "recall_story", """{"query":"阿七","page":1}""");
            if (n == 3)
            {
                Assert.Contains(request.Messages, m => m.ToolCallId == "recall" && m.Content.Contains(FirstQuote));
                return new("verify", "read_story_evidence", $$"""{"offset":{{at}}}""");
            }
            var text = Assert.Single(request.Messages, m => m.ToolCallId == "verify").Content;
            Assert.Contains(FirstQuote, text);
            Assert.DoesNotContain(SecondQuote, text);
            var second = StoryCall(SecondQuote, true);
            return second with { ArgumentsJson = second.ArgumentsJson.Replace(":-1", ":" + at) };
        });
        var (service, book, split, _) = await StoryFixtureAsync(client);
        var result = await service.BuildStoryProfileAsync(book.NovelId, book.AnchorId, split, null, default);
        Assert.Equal(at, result.Events[1].Observation.PriorEventStart);
        Assert.Equal(6, result.Usage.Sum(item => item.Requests));
        Assert.Equal([2, 1], result.EventChain(result.Events[1].Start).Select(item => item.Chapter));
        Assert.Empty(result.Through(1).EventChain(result.Events[1].Start));
        Assert.Equal(6, client.Requests.Count);
    }

    [Fact]
    public void RecallDistinctCluesAlongsideRecentEvents()
    {
        string[] lines = ["铃铛藏在门后的凹槽。", "密信已经交给船夫。", "旧地图交给柜台保管。",
            "他在城门前等到天黑。", "他在城门前点了灯。", "他在城门前换了马。",
            "他在城门前遇见路人。", "他在城门前递上通牒。", "他在城门前等候消息。"];
        var builder = new StoryProfileBuilder(string.Concat(lines));
        var offset = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var turn = new ReferenceStoryEvent(i == 0 ? "赤铜暗铃失窃" : "", lines[i],
                i == 1 ? "改走北岸水道" : "", lines[i]);
            builder.Append(i + 1, offset, offset + lines[i].Length, new(new([], [turn], []), new(i + 1, 0, 0, 0)));
            offset += lines[i].Length;
        }

        var context = builder.Context("他在城门前认出赤铜暗铃，连夜赶往北岸水道。");
        Assert.InRange(context.Length, 1, 4096);
        Assert.Equal(5, context.Split('\n').Length);
        foreach (var i in new[] { 0, 1, 6, 7, 8 }) Assert.Contains(lines[i], context);
        Assert.DoesNotContain(lines[2], context);
        var unrelated = builder.Context("他在城门前反复念着铃铛，铃铛，铃铛。");
        Assert.Equal(5, unrelated.Split('\n').Length);
        foreach (var line in lines.TakeLast(5)) Assert.Contains(line, unrelated);
    }

    [Fact]
    public void PrioritizeRareEventCluesUnderContextLimit()
    {
        // 大段事件会超出摘要预算。较晚的同词事件不能把最有区分度的早期线索挤掉。
        var lines = Enumerable.Range(1, 9).Select(i => i switch
        {
            1 => "白塔下埋着断裂的铜簪。",
            2 or 3 or 4 => $"第{i}夜，他走向江边。",
            _ => $"第{i}夜，屋里灯火通明。"
        }).Select(line => line + new string('雪', 100)).ToArray();
        var builder = new StoryProfileBuilder(string.Concat(lines));
        var offset = 0;
        var longField = new string('风', 240);
        for (var i = 0; i < lines.Length; i++)
        {
            var quote = lines[i];
            var turn = new ReferenceStoryEvent(longField, longField, longField, quote);
            builder.Append(i + 1, offset, offset + quote.Length, new(new([], [turn], []), new(i + 1, 0, 0, 0)));
            offset += quote.Length;
            if (i == 5) Assert.Contains(lines[0], builder.Context("白塔和铜簪。"));
        }
        var context = builder.Context("走向江边。白塔，铜簪。");
        Assert.Contains(lines[0], context);
        Assert.Contains(lines[3], context);
        Assert.DoesNotContain(lines[1], context);
        Assert.DoesNotContain(lines[2], context);
        Assert.Contains(lines[^1], context);
        Assert.Equal(4, context.Split('\n').Length);
        Assert.InRange(context.Length, 3200, 4096);
    }

    [Fact]
    public void RecallAfterLongAbsence()
    {
        var snippets = Enumerable.Range(1, 40).Select(i => $"第{i}次出现在旧码头。").ToArray();
        var builder = new StoryProfileBuilder(string.Concat(snippets));
        var start = 0;
        for (var i = 0; i < snippets.Length; i++)
        {
            var person = i < 2 ? "阿七" : $"路人{i}";
            var change = new ReferenceCharacterChange(person, i == 1 ? "沈舟" : "", "", "现身",
                i == 0 ? "暗号为白露" : "船已靠岸", i == 0 ? "师父" : "同伴",
                i == 0 ? "戒备" : "信任", "尚未证实的动机", snippets[i]);
            var end = start + snippets[i].Length;
            builder.Append(i + 1, start, end, new(new([change], [], []), new(i + 1, 0, 0, 0)));
            start = end;
        }
        var context = builder.Context("沈舟重新出现了。");
        Assert.Contains("暗号为白露", context);
        Assert.Contains("对师父", context);
        Assert.Contains("对同伴", context);
        Assert.DoesNotContain("尚未证实的动机", context);
        Assert.Contains("暗号为白露", builder.Recall("沈舟", 1));
        Assert.DoesNotContain("尚未证实的动机", builder.Recall("沈舟", 1));
        Assert.DoesNotContain(snippets[0], builder.ReadEvidence(1));
        var identities = StoryCharacterIndex.From(builder.ToProfile(1, "profile", "model", 40).Characters);
        Assert.Equal(identities.CharacterId("沈舟"), identities.CharacterId("阿七"));
        Assert.Equal(2, identities.Knowledge("沈舟").Count());
        Assert.Equal(2, identities.Relationships("阿七").Count());
        Assert.Empty(identities.Relationships("师父"));
    }

    [Fact]
    public void RevealAliasesInReadingOrder()
    {
        var book = new ReferenceStoryProfile(1, "split", "test", 5,
            [Change(1, "阿七"), Change(2, "沈舟"), Change(3, "阿七", "沈舟"),
             Change(4, "沈舟", "青衣客"), Change(5, "青衣客")], [], []);
        foreach (var name in new[] { "沈舟", "青衣客", "阿七", "#1", "#2" })
            Assert.Equal([1, 2, 3, 4, 5], book.CharacterHistory(name).Select(e => e.Chapter));
        Assert.Empty(book.Through(1).CharacterHistory("#2"));
        Assert.Equal([2], book.Through(2).CharacterHistory("#2").Select(e => e.Chapter));
        Assert.Empty(book.Through(1).CharacterHistory("沈舟"));
        Assert.Equal([1], book.Through(2).CharacterHistory("阿七").Select(e => e.Chapter));
        Assert.Equal([2], book.Through(2).CharacterHistory("沈舟").Select(e => e.Chapter));
        Assert.Empty(book.Through(3).CharacterHistory("青衣客"));

        static ReferenceStoryEvidence<ReferenceCharacterChange> Change(int chapter, string name, string alias = "") =>
            new(chapter, chapter * 10, new(name, alias, "", "出场", "", "", "", "", "风从城楼吹过。"));
    }
}
