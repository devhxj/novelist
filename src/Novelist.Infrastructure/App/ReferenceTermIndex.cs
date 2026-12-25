namespace Novelist.Infrastructure.App;

// 每份记录的词只计一次。只索引本次分析已经审查的事件，或本次允许使用的作者包写法。
internal sealed class ReferenceTermIndex
{
    private readonly Dictionary<string, List<int>> _postings = new(StringComparer.Ordinal);
    public int Count { get; private set; }

    public void Add(int id, string text)
    {
        foreach (var term in Terms(text))
        {
            if (!_postings.TryGetValue(term, out var ids)) _postings.Add(term, ids = []);
            ids.Add(id);
        }
        Count++;
    }

    public IEnumerable<(int Id, double Score, int Matches)> Match(string query, int maxFrequency)
    {
        var scores = new Dictionary<int, (double Score, int Matches)>();
        foreach (var term in Terms(query))
        {
            if (!_postings.TryGetValue(term, out var ids) || ids.Count > maxFrequency) continue;
            var weight = Math.Log((Count + 1d) / (ids.Count + 1d));
            foreach (var id in ids)
            {
                var previous = scores.GetValueOrDefault(id);
                scores[id] = (previous.Score + weight, previous.Matches + 1);
            }
        }
        foreach (var (id, value) in scores) yield return (id, value.Score, value.Matches);
    }

    private static IEnumerable<string> Terms(string text) =>
        ReferenceMaterializationLexicalTerms.Extract(text, text.Length).Where(term => term.Length > 1);
}
