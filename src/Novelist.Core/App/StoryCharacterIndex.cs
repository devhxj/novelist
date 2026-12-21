using Novelist.Contracts.App;
using Change = Novelist.Contracts.App.ReferenceStoryEvidence<Novelist.Contracts.App.ReferenceCharacterChange>;

namespace Novelist.Core.App;

/// <summary>按阅读顺序重建截止章内的人物索引，用身份短语区分同名人物。</summary>
public sealed class StoryCharacterIndex
{
    private readonly Dictionary<string, Dictionary<string, Entry>> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Entry> _byId = [];

    private sealed class Entry(int id, string name, string identity)
    {
        public int Id { get; } = id;
        public string Identity { get; } = identity;
        public List<string> Names { get; } = [name];
        public List<Change> Changes { get; } = [];
        public string Description => $"#{Id} {ReferenceStoryProfiles.Identify(string.Join(" / ", Names), Identity)}";
    }

    public IEnumerable<string> Names => _names.Keys;

    // 姓名同时指向多人时，要求按编号选择，避免混入其他人的经历。
    private Entry? Resolve(string query)
    {
        var name = query.Trim();
        if (name.StartsWith('#') && int.TryParse(name.AsSpan(1), out var id))
            return _byId.GetValueOrDefault(id);
        return _names.TryGetValue(name, out var entries) && entries.Count == 1 ? entries.Values.First() : null;
    }

    public IEnumerable<int> MatchingIds(string name) =>
        _names.TryGetValue(name.Trim(), out var entries) ? entries.Values.Select(e => e.Id) : [];

    public string? Disambiguation(string query)
    {
        if (!_names.TryGetValue(query.Trim(), out var entries) || entries.Count <= 1) return null;
        return "发现同名人物，请用 #编号 分别查询　" + string.Join("　", entries.Values.Select(e => e.Description));
    }

    public int? CharacterId(string query) => Resolve(query)?.Id;

    public int? CharacterId(string name, string identity) =>
        _names.GetValueOrDefault(name.Trim())?.GetValueOrDefault(identity.Trim())?.Id;

    public string Description(int id) => _byId[id].Description;
    public IReadOnlyList<Change> History(string query) => Resolve(query)?.Changes ?? [];

    public static StoryCharacterIndex From(IEnumerable<Change> changes)
    {
        var index = new StoryCharacterIndex();
        foreach (var change in changes.OrderBy(e => e.Chapter).ThenBy(e => e.Start)) index.Add(change);
        return index;
    }

    public void Add(Change evidence)
    {
        var change = evidence.Observation;
        var identity = change.PersonIdentity.Trim();
        var person = GetOrCreate(change.Person.Trim(), identity);
        if (!string.IsNullOrWhiteSpace(change.Alias))
        {
            var alias = change.Alias.Trim();
            var entries = Entries(alias);
            if (!entries.TryGetValue(identity, out var other))
            {
                entries.Add(identity, person);
                person.Names.Add(alias);
            }
            else if (other != person)
            {
                // 别名揭示后合并两段经历，保留旧编号到同一人物的映射。
                if (other.Id < person.Id) (person, other) = (other, person);
                foreach (var name in other.Names) _names[name][identity] = person;
                foreach (var number in _byId.Where(pair => pair.Value == other).Select(pair => pair.Key).ToArray())
                    _byId[number] = person;
                person.Names.AddRange(other.Names);
                person.Changes.AddRange(other.Changes);
                person.Changes.Sort((a, b) => a.Chapter == b.Chapter
                    ? a.Start.CompareTo(b.Start) : a.Chapter.CompareTo(b.Chapter));
            }
        }
        if (!string.IsNullOrWhiteSpace(change.Target)) GetOrCreate(change.Target.Trim(), change.TargetIdentity.Trim());
        person.Changes.Add(evidence);
    }

    private Dictionary<string, Entry> Entries(string name)
    {
        if (!_names.TryGetValue(name, out var entries)) _names.Add(name, entries = new(StringComparer.Ordinal));
        return entries;
    }

    private Entry GetOrCreate(string name, string identity)
    {
        var entries = Entries(name);
        if (!entries.TryGetValue(identity, out var entry))
        {
            entry = new(_byId.Count + 1, name, identity);
            entries.Add(identity, entry);
            _byId.Add(entry.Id, entry);
        }
        return entry;
    }

    private IEnumerable<Change> LatestFirst(string person)
    {
        var history = History(person);
        for (var i = history.Count - 1; i >= 0; i--) yield return history[i];
    }

    public IEnumerable<Change> Relationships(string person) => LatestFirst(person)
        .Where(e => !string.IsNullOrWhiteSpace(e.Observation.Target))
        .DistinctBy(e => CharacterId(e.Observation.Target, e.Observation.TargetIdentity));

    public IEnumerable<Change> Knowledge(string person) => LatestFirst(person)
        .Where(e => !string.IsNullOrWhiteSpace(e.Observation.Knowledge));
}
