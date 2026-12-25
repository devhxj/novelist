using Microsoft.Data.Sqlite;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

internal sealed class AuthorPackRetrieval(IEmbeddingConfigurationService? settings, IEmbeddingClient? embeddings,
    ISqliteVecExtensionResolver? extension)
{
    // 仅缓存最近一个包的向量。包版本或向量模型配置变化时整批重算。
    private sealed record Index(string Id, int Version, string Model, string Path, string Vocab,
        int? Length, bool Normalize, int Dimensions, float[][] Vectors);
    private volatile Index? _index;

    public async ValueTask<AuthorWritingGuide> ResolveAsync(AuthorPack pack, AuthorPackBinding binding, string scene,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var candidates = pack.Techniques.Select((item, i) => (Item: item, Index: i))
            .Where(t => binding.Allows(t.Item)).ToArray();
        if (candidates.Length == 0) throw new InvalidOperationException("当前参考作品和强度下没有可用写法，请调整选择。");
        var scores = await RankAsync(pack, scene, token);
        if (scores is null && candidates.Length > 1 && !string.IsNullOrWhiteSpace(scene))
        {
            var terms = new ReferenceTermIndex();
            foreach (var (item, index) in candidates) terms.Add(index, item.Situation + " " + item.Method);
            // 全部写法共有的词无法区分场景。没有有效匹配时，继续按证据覆盖和强度选择。
            foreach (var match in terms.Match(scene, terms.Count - 1))
            {
                scores ??= new double[pack.Techniques.Length];
                scores[match.Id] = match.Score;
            }
            token.ThrowIfCancellationRequested();
        }
        // 各维度先按相关性和证据覆盖排序，再按强度轮流取一条，避免单个维度占满上下文。
        var ranked = candidates.GroupBy(t => t.Item.Dimension)
            .SelectMany(group => group.OrderByDescending(t => scores?[t.Index] ?? 0)
                .ThenByDescending(t => t.Item.Evidence.DistinctBy(e => e.AnchorId).Count())
                .Select((t, n) => (t.Item, Rank: n)))
            .OrderBy(t => t.Rank).ThenByDescending(t => binding.Strength.Weight(t.Item.Dimension)).Take(10);
        var lines = new List<string>();
        var size = 0;
        foreach (var (item, _) in ranked)
        {
            var support = item.Evidence.DistinctBy(e => e.AnchorId).Count();
            var scope = support > 1 ? $"{support} 部作品共性" : "单书观察";
            var line = $"{item.Label} {binding.Strength.Weight(item.Dimension)}/100 · {scope} · {item.Situation} → {item.Method}";
            if (size + line.Length > 3600) continue;
            size += line.Length + 1;
            lines.Add(line);
        }
        return new(pack.Id, pack.Version, pack.Name, string.Join("\n", lines), binding.Review, scores is not null);
    }

    private async ValueTask<double[]?> RankAsync(AuthorPack pack, string scene, CancellationToken token)
    {
        if (settings is null || embeddings is null || extension is null || string.IsNullOrWhiteSpace(scene) ||
            pack.Techniques.Length <= 1) return null;
        try
        {
            var options = await settings.GetActiveEmbeddingOptionsAsync(token);
            if (options is null || !SqliteVecSearchRecord.IsLocalBge(options)) return null;
            var native = extension.Resolve();
            if (!native.Available) return null;
            var index = _index;
            if (index is null || index.Id != pack.Id || index.Version != pack.Version ||
                index.Model != options.ModelId || index.Path != options.OnnxModelPath || index.Vocab != options.OnnxVocabPath ||
                index.Length != options.MaxSequenceLength || index.Normalize != options.NormalizeEmbeddings ||
                options.Dimensions is int width && index.Dimensions != width)
            {
                var inputs = pack.Techniques.Select(t => t.Situation + " " + t.Method).ToArray();
                var result = await embeddings.EmbedAsync(inputs, options with { InputKind = "document" }, token);
                if (result.Items.Count != inputs.Length || result.Dimensions <= 0) return null;
                var vectors = new float[inputs.Length][];
                foreach (var item in result.Items)
                {
                    if ((uint)item.Index >= vectors.Length || vectors[item.Index] is not null ||
                        item.Vector.Count != result.Dimensions || item.Vector.Any(v => !float.IsFinite(v))) return null;
                    vectors[item.Index] = item.Vector.ToArray();
                }
                index = new(pack.Id, pack.Version, options.ModelId, options.OnnxModelPath, options.OnnxVocabPath,
                    options.MaxSequenceLength, options.NormalizeEmbeddings, result.Dimensions, vectors);
                _index = index;
            }
            var query = await embeddings.EmbedAsync([scene], options with { InputKind = "query" }, token);
            if (query.Items.Count != 1 || query.Dimensions != index.Dimensions ||
                query.Items[0].Vector.Count != query.Dimensions || query.Items[0].Vector.Any(v => !float.IsFinite(v))) return null;
            await using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
            await db.OpenAsync(token);
            db.EnableExtensions();
            db.LoadExtension(native.ExtensionPath);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT 1 - vec_distance_cosine($query,$technique)";
            cmd.Parameters.AddWithValue("$query", SqliteJson.Serialize(query.Items.Single().Vector));
            var vector = cmd.Parameters.Add("$technique", SqliteType.Text);
            var scores = new double[pack.Techniques.Length];
            for (var i = 0; i < scores.Length; i++)
            {
                vector.Value = SqliteJson.Serialize(index.Vectors[i]);
                if (await cmd.ExecuteScalarAsync(token) is not double score || !double.IsFinite(score)) return null;
                scores[i] = score;
            }
            return scores;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            // 本地推理或 sqlite-vec 不可用时改用本地词项匹配，不向在线向量服务发送创作要求。
            return null;
        }
    }
}
