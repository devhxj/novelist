using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

// 后续分析只接收通过审查的记录。其余候选仅保留分类计数。
internal sealed record ReviewedStoryNotes(ReferenceStoryNotes Accepted, ReferenceStoryReview Review,
    string? Checksum = null, ReferenceStoryUsage? Usage = null)
{
    public static ReviewedStoryNotes Create(int chapter, ReferenceStoryNotes candidates, StoryVerdict[] verdicts)
    {
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var verdict in verdicts)
        {
            if (verdict is null || string.IsNullOrEmpty(verdict.Id) ||
                verdict.Status is not ("supported" or "unsupported" or "uncertain" or "contradicted") ||
                !statuses.TryAdd(verdict.Id, verdict.Status)) throw Invalid();
        }

        var accepted = new ReferenceStoryNotes(
            Filter(candidates.Characters, "c"), Filter(candidates.Events, "e"), Filter(candidates.Craft, "a"));
        if (statuses.Count != 0) throw Invalid();
        return new(accepted, new(chapter, Count("unsupported"), Count("uncertain"), Count("contradicted")));

        int Count(string status) => verdicts.Count(v => v.Status == status);

        T[] Filter<T>(T[] items, string prefix) => items.Where((_, index) =>
        {
            if (!statuses.Remove(prefix + index, out var status)) throw Invalid();
            return status == "supported";
        }).ToArray();

        InvalidOperationException Invalid() => new($"第 {chapter} 章的证据审查结果缺失或无效，本段未保存。");
    }
}
