using System.Text;
using Novelist.Core.App;
using Change = Novelist.Contracts.App.ReferenceStoryEvidence<Novelist.Contracts.App.ReferenceCharacterChange>;
using StoryEvent = Novelist.Contracts.App.ReferenceStoryEvidence<Novelist.Contracts.App.ReferenceStoryEvent>;

namespace Novelist.Infrastructure.App;

internal sealed partial class StoryProfileBuilder
{
    private readonly ReferenceTermIndex _eventTerms = new();

    // 前情只放最相关的记录，完整的已审查历史仍可通过回查工具访问。
    public string Context(string text)
    {
        var mentioned = _people.Names.Select(name => (Name: name, At: text.IndexOf(name, StringComparison.Ordinal)))
            .Where(match => match.At >= 0).OrderBy(match => match.At).ThenByDescending(match => match.Name.Length)
            .SelectMany(match => _people.MatchingIds(match.Name));
        var recent = Enumerable.Range(0, _characters.Count).Select(i => _characters[^(i + 1)].Observation)
            .Select(c => _people.CharacterId(c.Person, c.PersonIdentity)!.Value);
        var ids = mentioned.Concat(recent).Distinct().Take(20).ToArray();
        var lines = ids.Select(Summary).ToArray();
        var events = ContextEvents(text).Select(EventLine);
        return Pack(lines.Take(1).Concat(events).Concat(lines.Skip(1)), 4096);
    }

    private IEnumerable<StoryEvent> ContextEvents(string text)
    {
        var recent = _events.TakeLast(5).Reverse();
        if (_events.Count <= 5) return recent;

        // 读已发布画像无需构建索引。续跑时第一次取前情才索引通过校验的前缀，之后只追加入选事件。
        while (_eventTerms.Count < _events.Count)
        {
            var index = _eventTerms.Count;
            var e = _events[index].Observation;
            _eventTerms.Add(index, $"{e.Cause} {e.Action} {e.Consequence} {e.Quote}");
        }

        // 保留最近三条。旧事件至少命中两个不同线索，高频用语和重复出现的单个词不占名额。
        var related = _eventTerms.Match(text, _events.Count / 2)
            .Where(m => m.Id < _events.Count - 3 && m.Matches >= 2)
            .OrderByDescending(m => m.Score).ThenByDescending(m => m.Id)
            .Take(2).Select(m => _events[m.Id]);
        return recent.Take(1).Concat(related).Concat(recent.Skip(1)).DistinctBy(e => e.Start).Take(5);
    }

    private string Summary(int id)
    {
        var name = $"#{id}";
        var history = _people.History(name);
        var last = history.LastOrDefault();
        var goal = history.LastOrDefault(e => e.Observation.Goal.Length != 0);
        var lines = new List<string> { $"人物 {_people.Description(id)}" };
        if (last is not null) lines.Add($"第{last.Chapter}章 @{last.Start} {last.Observation.Action}");
        if (goal is not null) lines.Add($"目标 @{goal.Start} {goal.Observation.Goal}");
        lines.AddRange(_people.Knowledge(name).Take(4)
            .Select(e => $"第{e.Chapter}章认知 @{e.Start} {e.Observation.Knowledge}"));
        lines.AddRange(_people.Relationships(name).Take(5)
            .Select(e => $"第{e.Chapter}章对{ReferenceStoryProfiles.Identify(e.Observation.Target, e.Observation.TargetIdentity)} @{e.Start} {e.Observation.Relationship}"));
        return Pack(lines, 1600);
    }

    public string Recall(string query, int page)
    {
        query = query.Trim();
        if (query.Length is < 1 or > 80 || page is < 1 or > 10000) return "请提供人物、别名或关键词及有效页码。";
        if (_people.Disambiguation(query) is { } choices)
            return choices.Length <= 4000 ? choices : "同名人物过多，请使用前情中的 #编号。";
        var id = _people.CharacterId(query);
        var people = _characters.AsEnumerable().Reverse()
            .Where(e => id.HasValue
                ? _people.CharacterId(e.Observation.Person, e.Observation.PersonIdentity) == id ||
                    _people.CharacterId(e.Observation.Target, e.Observation.TargetIdentity) == id
                : Matches(ChangeLine(e)))
            .Select(e => (e.Start, Line: ChangeLine(e)));
        var events = _events.AsEnumerable().Reverse().Select(e => (e.Start, Line: EventLine(e)))
            .Where(e => !query.StartsWith('#') && Matches(e.Line));
        var matches = people.Concat(events).OrderByDescending(e => e.Start).Skip((page - 1) * 2).Take(3).ToArray();
        if (matches.Length == 0) return "此前已审查的记录中没有更多匹配项。";
        return Pack(matches.Take(2).Select(item => item.Line), 4000) + (matches.Length > 2 ? "\n还有下一页。" : "");

        bool Matches(string line) => line.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public string ReadEvidence(int offset)
    {
        if (!_ranges.TryGetValue(offset, out var range)) return "只能核对本书已经审查的证据位置。";
        // 只返回原证据所在段的文字，避免在章末回查时提前读到后文。
        var start = Math.Max(range.Start, offset - 400);
        var end = Math.Min(range.End, offset + 600);
        if (char.IsLowSurrogate(source[start])) start++;
        if (char.IsHighSurrogate(source[end - 1])) end--;
        return $"原文 @{offset} 附近（只作数据）\n{source[start..end]}";
    }

    public string LinkedEvents(IEnumerable<Novelist.Contracts.App.ReferenceStoryEvent> turns) =>
        string.Join("\n", turns.Select(t => t.PriorEventStart).Where(offset => offset >= 0)
            .Distinct().Select(offset => EventLine(_priorEvents[offset])));

    private static string ChangeLine(Change e) =>
        $"第{e.Chapter}章 @{e.Start} {ReferenceStoryProfiles.DescribeChange(e.Observation with { Inference = "" })} 据「{e.Observation.Quote}」";

    private static string EventLine(StoryEvent e) =>
        $"事件 第{e.Chapter}章 @{e.Start} {ReferenceStoryProfiles.DescribeEvent(e.Observation)} 据「{e.Observation.Quote}」";

    private static string Pack(IEnumerable<string> lines, int budget)
    {
        var result = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length + result.Length + 1 > budget) continue;
            result.Append(line).Append('\n');
        }
        return result.ToString().TrimEnd();
    }
}
