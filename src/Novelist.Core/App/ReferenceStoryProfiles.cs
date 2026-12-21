using Novelist.Contracts.App;

namespace Novelist.Core.App;

public static class ReferenceStoryProfiles
{
    // 同署名仅用于查找可对照的作品，是否为同一作者由用户确认。
    public static bool CanCompare(ReferenceAnchorPayload book, ReferenceAnchorPayload other) =>
        book.AnchorId != other.AnchorId && !string.IsNullOrWhiteSpace(book.Author) &&
        book.Author == other.Author && !string.IsNullOrWhiteSpace(book.SourceFileHash) &&
        !string.IsNullOrWhiteSpace(other.SourceFileHash) && book.SourceFileHash != other.SourceFileHash;

    public static IEnumerable<(ReferenceAuthorPattern Pattern, ReferenceAuthorPattern? Peer)> AuthorObservations(
        this ReferenceStoryProfile book, ReferenceStoryProfile? comparison)
    {
        var other = comparison?.AuthorPatterns().ToDictionary(p => (p.Feature, p.Label));
        foreach (var pattern in book.AuthorPatterns())
        {
            var peer = other?.GetValueOrDefault((pattern.Feature, pattern.Label));
            if (other is null || peer is not null) yield return (pattern, peer);
        }
    }

    public static ReferenceStoryProfile Through(this ReferenceStoryProfile book, int chapter)
    {
        if (chapter < 1 || chapter > book.ThroughChapter) throw new ArgumentOutOfRangeException(nameof(chapter));
        return book with
        {
            ThroughChapter = chapter,
            Reviews = book.Reviews.Where(r => r.Chapter <= chapter).ToArray(),
            Usage = book.Usage.Where(u => u.Chapter <= chapter).ToArray(),
            Characters = book.Characters.Where(c => c.Chapter <= chapter).ToArray(),
            Events = book.Events.Where(e => e.Chapter <= chapter).ToArray(),
            Craft = book.Craft.Where(c => c.Chapter <= chapter).ToArray()
        };
    }

    public static IEnumerable<ReferenceStoryEvidence<ReferenceCharacterChange>> CharacterHistory(
        this ReferenceStoryProfile book, string? person)
    {
        if (string.IsNullOrWhiteSpace(person)) return book.Characters;
        return StoryCharacterIndex.From(book.Characters).History(person);
    }

    public static string DescribeChange(ReferenceCharacterChange c) =>
        string.Join(" · ", new[]
        {
            Identify(c.Person, c.PersonIdentity), c.Alias.Length > 0 ? $"别名 {c.Alias}" : "", c.Action,
            c.Goal.Length > 0 ? $"目标 {c.Goal}" : "", c.Knowledge.Length > 0 ? $"认知 {c.Knowledge}" : "",
            c.Target.Length > 0 ? $"对{Identify(c.Target, c.TargetIdentity)} {c.Relationship}" : "",
            c.Inference.Length > 0 ? $"推测 {c.Inference}" : ""
        }.Where(value => value.Length != 0));

    public static string Identify(string name, string identity) =>
        string.IsNullOrWhiteSpace(identity) ? name : $"{name}（{identity}）";

    public static string DescribeEvent(ReferenceStoryEvent e) =>
        (e.PriorEventStart >= 0 ? $"承接 @{e.PriorEventStart} · " : "") +
        string.Join(" → ", new[] { e.Cause, e.Action, e.Consequence }.Where(value => value.Length != 0));

    public static IEnumerable<ReferenceStoryEvidence<ReferenceStoryEvent>> EventChain(
        this ReferenceStoryProfile book, int offset)
    {
        var events = book.Events.ToDictionary(item => item.Start);
        while (events.TryGetValue(offset, out var item))
        {
            yield return item;
            if (item.Observation.PriorEventStart >= offset) yield break;
            offset = item.Observation.PriorEventStart;
        }
    }

    public static string DescribeChoice(ReferenceAuthorChoice choice) =>
        (string.IsNullOrWhiteSpace(choice.Situation) ? "" : $"{choice.Situation} · ") +
        $"{choice.Method} · 推测效果 {choice.Effect}";

    public static string DescribeReview(this ReferenceStoryProfile book) =>
        $"审查排除 {book.Reviews.Sum(r => r.Excluded)} 条，其中证据不足 {book.Reviews.Sum(r => r.Unsupported)} 条，" +
        $"有歧义 {book.Reviews.Sum(r => r.Uncertain)} 条，与原文矛盾 {book.Reviews.Sum(r => r.Contradicted)} 条";

    public static string DescribeUsage(this ReferenceStoryProfile book)
    {
        var requests = book.Usage.Sum(item => item.Requests);
        if (requests == 0) return "本版画像没有用量记录";
        var reported = book.Usage.Sum(item => item.ReportedRequests);
        var label = $"已保存分段共 {requests} 次请求";
        if (reported == 0) return label + " · 服务商未返回 Token 用量";
        var tokens = book.Usage.Sum(item => item.ReportedTokens);
        return label + $" · 已报告 {tokens:N0} Token" +
            (reported == requests ? "" : $"（另有 {requests - reported} 次未报告）");
    }

    public static ReferenceStoryEvidence<ReferenceAuthorChoice>? AlternativeChoice(
        this ReferenceStoryProfile book, ReferenceAuthorPattern pattern) =>
        book.Craft.FirstOrDefault(e => e.Observation.Feature == pattern.Feature && e.Observation.Label != pattern.Label);

    // 按覆盖的章节数统计，同一章内重复出现的写法只计一次。
    public static IReadOnlyList<ReferenceAuthorPattern> AuthorPatterns(this ReferenceStoryProfile book) =>
        book.Craft.GroupBy(e => (e.Observation.Feature, e.Observation.Label))
            .Select(group => new ReferenceAuthorPattern(group.Key.Feature, group.Key.Label,
                group.Select(e => e.Chapter).Distinct().Count(), group.ToArray()))
            .OrderByDescending(p => p.ChapterCount).ThenBy(p => p.Examples[0].Chapter).ToArray();

    public static string DescribeFeature(string feature) =>
        ReferenceStyleTaxonomy.GetFeature(feature).Category switch
        {
            ReferenceStyleTaxonomyCategories.Narration => "叙述与视角",
            ReferenceStyleTaxonomyCategories.ProseRhythm => "语言节奏",
            ReferenceStyleTaxonomyCategories.DialogueAndSubtext => "对白与人物",
            ReferenceStyleTaxonomyCategories.ImageryAndSensation => "意象与感官",
            ReferenceStyleTaxonomyCategories.TensionAndStructure => "冲突与结构",
            ReferenceStyleTaxonomyCategories.WebFictionMechanics => "连载与揭示",
            _ => feature
        };
}
