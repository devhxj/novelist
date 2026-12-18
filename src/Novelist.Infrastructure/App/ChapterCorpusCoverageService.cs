using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 细纲 beat 级语料覆盖度实现：批量检索通路复用 <see cref="IReferenceAnchorService.SearchMaterialsBatchAsync"/>，
/// 与聊天写作注入同源（同一检索实现、同一 Ready 过滤，轻量化聚焦方案 §3 覆盖度信号）。
/// 单次计算只做一次材料全量读取；结果按细纲内容短 TTL 缓存，材料变化由手动刷新兜底。
/// </summary>
public sealed class ChapterCorpusCoverageService : IChapterCorpusCoverageService
{
    private const string PlanScope = "next";
    private const int MaxBeats = 40;
    // W1-08：覆盖度判定阈值常量化公开，供覆盖度评估与边界测试单一真值引用。
    public const double DefaultSufficientRatio = 0.5;
    public const double DefaultMinBeatRelevanceScore = 0.0;
    private const double SufficientRatio = DefaultSufficientRatio;
    private const int BeatTextMaxLength = 200;
    private const int PreviewMaxLength = 200;
    private const int TitleMaxLength = 200;
    private const int MaxSourceBooks = 5;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(10);

    private readonly IReferenceAnchorService _referenceAnchors;
    private readonly IPlanningService _planning;
    private readonly IChapterContentService? _chapterContent;
    private readonly object _cacheLock = new();
    private CacheEntry? _cache;

    public ChapterCorpusCoverageService(
        IReferenceAnchorService referenceAnchors,
        IPlanningService planning,
        IChapterContentService? chapterContent = null)
    {
        _referenceAnchors = referenceAnchors ?? throw new ArgumentNullException(nameof(referenceAnchors));
        _planning = planning ?? throw new ArgumentNullException(nameof(planning));
        _chapterContent = chapterContent;
    }

    public async ValueTask<ChapterCorpusCoveragePayload> ComputeCoverageAsync(
        GetChapterCorpusCoveragePayload input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.NovelId <= 0)
        {
            throw new ArgumentException("Novel id must be positive.", nameof(input));
        }

        // W1-02：章节细纲唯一真值优先读取 outlines/{chapterNumber:D3}.md，缺失或为空时降级读取滚动 next 计划。
        var (planScope, planContent) = await ResolvePlanContentAsync(input.NovelId, input.ChapterNumber, cancellationToken);

        if (input.Refresh != true)
        {
            var cached = ReadCache(input.NovelId, input.ChapterNumber, planScope, planContent);
            if (cached is not null)
            {
                return cached;
            }
        }

        var computed = await ComputeCoreAsync(input, planScope, planContent, cancellationToken);
        WriteCache(input.NovelId, input.ChapterNumber, planScope, planContent, computed);
        return computed;
    }

    private async ValueTask<(string Scope, string Content)> ResolvePlanContentAsync(
        long novelId,
        int? chapterNumber,
        CancellationToken cancellationToken)
    {
        if (chapterNumber is > 0 && _chapterContent is not null)
        {
            var outlinePath = $"outlines/{chapterNumber.Value:D3}.md";
            try
            {
                var outline = await _chapterContent.GetContentAsync(novelId, outlinePath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(outline))
                {
                    return (outlinePath, outline);
                }
            }
            catch (InvalidContentPathException)
            {
                // 降级到 next 滚动计划。
            }
            catch (FileNotFoundException)
            {
                // 降级到 next 滚动计划。
            }
        }

        var plans = await _planning.GetChapterPlansAsync(novelId, cancellationToken);
        var plan = plans.FirstOrDefault(candidate => string.Equals(candidate.Scope, PlanScope, StringComparison.Ordinal));
        return (PlanScope, plan?.Content ?? string.Empty);
    }

    private async ValueTask<ChapterCorpusCoveragePayload> ComputeCoreAsync(
        GetChapterCorpusCoveragePayload input,
        string planScope,
        string planContent,
        CancellationToken cancellationToken)
    {
        var allBeats = SplitBeats(planContent);
        var truncated = allBeats.Count > MaxBeats;
        var beats = allBeats.Take(MaxBeats).ToArray();
        if (beats.Length == 0)
        {
            return new ChapterCorpusCoveragePayload(
                input.NovelId,
                input.ChapterNumber,
                planScope,
                [],
                CoveredCount: 0,
                TotalCount: 0,
                CoverageRatio: 0,
                Sufficient: false);
        }

        // 与注入同口径：ReadyOnly 让"已覆盖"只统计会被实际注入的语料。
        // 空 query 的 beat 与原实现一致：直接判未覆盖，不进入检索。
        var needs = beats.Select(CorpusNeedBuilder.FromBeat).ToArray();
        var batchInputs = new List<SearchReferenceMaterialsPayload>(beats.Length);
        var batchBeatIndexes = new List<int>(beats.Length);
        for (var index = 0; index < beats.Length; index++)
        {
            if (needs[index].Query.Length == 0)
            {
                continue;
            }

            batchInputs.Add(new SearchReferenceMaterialsPayload(
                input.NovelId,
                AnchorIds: [],
                Query: needs[index].Query,
                MaterialTypes: [],
                EmotionTags: [],
                FunctionTags: [],
                PovTags: [],
                TechniqueTags: [],
                Page: 1,
                Size: 1,
                NarrativeDuties: needs[index].NarrativeDuties.Count == 0 ? null : needs[index].NarrativeDuties,
                ProseDuties: needs[index].ProseDuties.Count == 0 ? null : needs[index].ProseDuties,
                ReadyOnly: true));
            batchBeatIndexes.Add(index);
        }

        var pages = batchInputs.Count == 0
            ? []
            : await _referenceAnchors.SearchMaterialsBatchAsync(batchInputs, cancellationToken);
        var hits = new ReferenceMaterialPayload?[beats.Length];
        for (var batchIndex = 0; batchIndex < batchBeatIndexes.Count; batchIndex++)
        {
            hits[batchBeatIndexes[batchIndex]] = pages[batchIndex].Items.FirstOrDefault();
        }

        var anchorTitles = await BuildReadyAnchorTitlesAsync(input.NovelId, cancellationToken);
        var sourceBooks = anchorTitles.Values
            .OrderBy(title => title, StringComparer.Ordinal)
            .Take(MaxSourceBooks)
            .ToArray();

        var coveredCount = 0;
        var beatResults = new List<ChapterCorpusBeatCoveragePayload>(beats.Length);
        for (var index = 0; index < beats.Length; index++)
        {
            var hit = hits[index];
            var covered = hit is not null;
            if (covered)
            {
                coveredCount++;
            }

            beatResults.Add(new ChapterCorpusBeatCoveragePayload(
                Bound(beats[index], BeatTextMaxLength),
                covered,
                hit is not null && anchorTitles.TryGetValue(hit.AnchorId, out var title) ? Bound(title, TitleMaxLength) : null,
                hit is null ? null : Bound(hit.Text, PreviewMaxLength),
                hit is null ? null : MaterialHitScore(hit)));
        }

        var ratio = beats.Length == 0 ? 0 : (double)coveredCount / beats.Length;
        return new ChapterCorpusCoveragePayload(
            input.NovelId,
            input.ChapterNumber,
            planScope,
            beatResults,
            coveredCount,
            beats.Length,
            Math.Round(ratio, 4),
            ratio >= SufficientRatio,
            truncated,
            sourceBooks);
    }

    private async ValueTask<IReadOnlyDictionary<long, string>> BuildReadyAnchorTitlesAsync(
        long novelId,
        CancellationToken cancellationToken)
    {
        var anchors = await _referenceAnchors.GetAnchorsAsync(novelId, cancellationToken);
        return anchors
            .Where(anchor => string.Equals(anchor.Status, ReferenceAnchorBuildStates.Ready, StringComparison.Ordinal))
            .ToDictionary(anchor => anchor.AnchorId, anchor => anchor.Title);
    }

    internal static string Bound(string? value, int maxLength)
    {
        var text = value ?? string.Empty;
        return text.Length > maxLength ? text[..maxLength] : text;
    }

    // v1 观测字段：命中综合分（ScoreComponents 各分量之和），供后续相关度阈值校准（开放问题 3）。
    private static double? MaterialHitScore(ReferenceMaterialPayload hit)
    {
        var components = hit.ScoreComponents;
        return components is null || components.Count == 0 ? null : components.Values.Sum();
    }

    internal static IReadOnlyList<string> SplitBeats(string? planContent)
    {
        if (string.IsNullOrWhiteSpace(planContent))
        {
            return [];
        }

        return planContent
            .Split('\n')
            .Select(line => line.Trim().TrimStart('-', '*', '+', ' ', '·').Trim())
            .Where(line => line.Length > 0)
            .ToArray();
    }

    private ChapterCorpusCoveragePayload? ReadCache(long novelId, int? chapterNumber, string planScope, string planContent)
    {
        lock (_cacheLock)
        {
            var cache = _cache;
            if (cache is null ||
                cache.NovelId != novelId ||
                cache.ChapterNumber != chapterNumber ||
                !string.Equals(cache.PlanScope, planScope, StringComparison.Ordinal) ||
                !string.Equals(cache.PlanContent, planContent, StringComparison.Ordinal))
            {
                return null;
            }

            return UtcNow() - cache.CreatedAt <= CacheLifetime ? cache.Payload : null;
        }
    }

    private void WriteCache(long novelId, int? chapterNumber, string planScope, string planContent, ChapterCorpusCoveragePayload payload)
    {
        lock (_cacheLock)
        {
            _cache = new CacheEntry(novelId, chapterNumber, planScope, planContent, payload, UtcNow());
        }
    }

    private static DateTimeOffset UtcNow() => DateTimeOffset.UtcNow;

    private sealed record CacheEntry(
        long NovelId,
        int? ChapterNumber,
        string PlanScope,
        string PlanContent,
        ChapterCorpusCoveragePayload Payload,
        DateTimeOffset CreatedAt);
}
