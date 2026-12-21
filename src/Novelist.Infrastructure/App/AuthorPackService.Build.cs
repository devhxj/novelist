using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class AuthorPackService
{
    public async ValueTask<AuthorPack> BuildAsync(BuildAuthorPack input, Action<AuthorPackProgress>? progress,
        CancellationToken token)
    {
        var path = await PathAsync(input.NovelId, token);
        var store = new AuthorPackStore(path);
        var name = input.Name?.Trim();
        if (!Valid(name, 64) || input.AnchorIds is not { Length: > 0 and <= 16 } ||
            input.AnchorIds.Distinct().Count() != input.AnchorIds.Length)
            throw new ArgumentException("请输入 1 到 64 字的包名，选取 1 到 16 部不同作品。");
        var previous = input.Id is null ? null : (await store.ListAsync(input.NovelId, token, input.Id)).SingleOrDefault();
        if (input.Id is not null && (previous is null || previous.Imported || previous.NovelId != input.NovelId ||
            previous.Version != input.ExpectedVersion)) throw new InvalidOperationException("作者包已变化或不可编辑。");

        var (author, books) = await ReadBooksAsync(input, previous?.Author, progress, token);
        var model = await analyzer.SelectModelAsync(token);
        var pack = new AuthorPack(previous?.Id ?? Guid.NewGuid().ToString("N"), input.NovelId, name!, author,
            checked((previous?.Version ?? 0) + 1), $"{model.Provider}/{model.Model}", books.Select(b => b.Source).ToArray(), []);

        await CheckAccessAsync(token);
        await store.EnsureSummariesAsync(token);
        var summaries = new List<AuthorBookSummary>();
        var digests = new List<string>();
        var reused = 0;
        foreach (var book in books)
        {
            token.ThrowIfCancellationRequested();
            var source = book.Source;
            var key = AuthorPackStore.SummaryKey(pack, source, model);
            var summary = input.ForceRebuild ? null : await ReadCacheAsync(store, pack.NovelId, book, key, token);
            var cached = summary is not null;
            if (summary is null)
            {
                progress?.Invoke(new($"提炼《{source.Title}》", summaries.Count, books.Count));
                summary = await analyzer.AnalyzeAsync(model, [book], progress, CheckAccessAsync, token);
                Validate(summary, [source.AnchorId]);
                ValidateEvidence([book], summary);
            }

            // 单书审查通过就保存。即使跨书合并被取消，下次也能从已完成的书继续。
            var document = JsonSerializer.Serialize(summary, AuthorPackJson.Default.AuthorTechniqueArray);
            if (cached) reused++;
            else
            {
                await CheckAccessAsync(token);
                await store.SaveSummaryAsync(pack, source.Generation, key, document, token);
            }
            digests.Add(AuthorPackStore.Hash(key + document));
            summaries.Add(new(source, summary));
            var stage = cached ? $"复用《{source.Title}》" : $"已归纳《{source.Title}》";
            progress?.Invoke(new(stage, summaries.Count, books.Count, reused));
        }

        await CheckAccessAsync(token);
        var summaryHash = AuthorPackStore.Hash("author-merge-v1" + string.Concat(digests));
        var techniques = await MergeAsync();
        ValidateMerge(books, summaries, techniques);
        pack = pack with { Techniques = techniques, SummaryHash = ResultHash(summaryHash, techniques) };
        progress?.Invoke(new("核对并保存", books.Count, books.Count, reused));
        await CheckAccessAsync(token);
        await store.SaveAsync(pack, token);
        return pack;

        async ValueTask CheckAccessAsync(CancellationToken ct)
        {
            await AssertWorkspaceAsync(path, ct);
            if (!await AuthorPackStore.AvailableAsync(path, pack, ct))
                throw new InvalidOperationException("来源或画像版本已变化，请重新建立作者包。");
        }

        async ValueTask<AuthorTechnique[]> MergeAsync()
        {
            if (summaries.Count == 1) return summaries[0].Techniques;

            // 同时核对本次输入和上次结果，避免复用被改写的跨书结论。
            if (reused == books.Count && previous is not null &&
                previous.SummaryHash == ResultHash(summaryHash, previous.Techniques))
            {
                progress?.Invoke(new("复用跨书归纳", books.Count, books.Count));
                return previous.Techniques;
            }

            progress?.Invoke(new("跨书归纳", 0, books.Count));
            return await analyzer.MergeAsync(model, summaries, progress, CheckAccessAsync, token);
        }
    }

    private async ValueTask<(string Author, List<AuthorBook> Books)> ReadBooksAsync(
        BuildAuthorPack input, string? author, Action<AuthorPackProgress>? progress, CancellationToken token)
    {
        var sources = (await anchors.GetAnchorsAsync(input.NovelId, token)).ToDictionary(a => a.AnchorId);
        var books = new List<AuthorBook>();
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 固定书序号和合并顺序。仅调整勾选顺序时可以复用同一份归纳。
        foreach (var id in input.AnchorIds.Order())
        {
            if (!sources.TryGetValue(id, out var source) || !Valid(source.Author, 128) ||
                author is not null && author != source.Author || !hashes.Add(source.SourceFileHash))
                throw new InvalidOperationException("请核对来源权限、署名和版本。需要同一署名、原文不同的作品。");
            author = source.Author;
            progress?.Invoke(new("读取画像", books.Count, input.AnchorIds.Length));
            var profile = await stories.GetStoryProfileAsync(input.NovelId, id, null, null, token)
                ?? throw new InvalidOperationException($"请先为《{source.Title}》建立画像。");
            books.Add(new(new(id, source.Title, source.SourceFileHash, profile.SplitProfileId, profile.Generation), profile));
        }
        return (author!, books);
    }

    private static async ValueTask<AuthorTechnique[]?> ReadCacheAsync(
        AuthorPackStore store, long novelId, AuthorBook book, string key, CancellationToken token)
    {
        var source = book.Source;
        var summary = await store.ReadSummaryAsync(novelId, source.Generation, key, token);
        if (summary is null) return null;
        try
        {
            Validate(summary, [source.AnchorId]);
            ValidateEvidence([book], summary);
            return summary;
        }
        catch (InvalidOperationException)
        {
            // 摘要仍能反序列化，但证据已不匹配。只重算这本书。
            return null;
        }
    }

    private static void ValidateMerge(List<AuthorBook> books, List<AuthorBookSummary> summaries, AuthorTechnique[] techniques)
    {
        Validate(techniques, books.Select(b => b.Source.AnchorId).ToArray());
        var reviewed = summaries.SelectMany(b => b.Techniques).SelectMany(t => t.Evidence).ToHashSet();
        if (techniques.SelectMany(t => t.Evidence).Any(e => !reviewed.Contains(e)))
            throw new InvalidOperationException("跨书归纳引用了单书审查范围外的证据。");
        ValidateEvidence(books, techniques);
    }

    private static string ResultHash(string inputs, AuthorTechnique[] output) =>
        AuthorPackStore.Hash(inputs + JsonSerializer.Serialize(output, AuthorPackJson.Default.AuthorTechniqueArray));
}
