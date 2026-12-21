using System.Text.Json;
using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

public sealed partial class AuthorPackService(
    IReferenceCorpusDatabasePathResolver paths, IReferenceAnchorService anchors, IReferenceStoryProfileService stories,
    IAuthorPackAnalyzer analyzer, IEmbeddingConfigurationService? settings = null, IEmbeddingClient? embeddings = null,
    ISqliteVecExtensionResolver? extension = null) : IAuthorPackService
{
    private readonly AuthorPackRetrieval _retrieval = new(settings, embeddings, extension);

    private async ValueTask<string> PathAsync(long novel, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(novel);
        return await paths.ResolveAsync(token);
    }

    private async ValueTask AssertWorkspaceAsync(string expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (await paths.ResolveAsync(token) != expected) throw new InvalidOperationException("工作区已切换，请刷新后重试。");
    }

    public async ValueTask<IReadOnlyList<AuthorPack>> ListAsync(long novelId, CancellationToken token)
    {
        var path = await PathAsync(novelId, token);
        var packs = await new AuthorPackStore(path).ListAsync(novelId, token);
        for (var i = 0; i < packs.Length; i++)
        {
            var pack = packs[i];
            if (!await AuthorPackStore.AvailableAsync(path, pack, token))
            {
                // 来源失效后只保留重新勾选所需的 ID，不再展示书名和写法。
                packs[i] = pack with
                {
                    Available = false,
                    Techniques = [],
                    Sources = pack.Sources.Select(s => new AuthorPackSource(s.AnchorId, "", "", "", "")).ToArray()
                };
            }
        }
        await AssertWorkspaceAsync(path, token);
        return packs;
    }

    private static void ValidateEvidence(IEnumerable<AuthorBook> books, AuthorTechnique[] techniques)
    {
        HashSet<AuthorPackEvidence> known = [];
        foreach (var book in books)
        {
            var profile = book.Profile;
            foreach (var e in profile.Characters) Add(e.Chapter, e.Start, e.Observation.Quote);
            foreach (var e in profile.Events) Add(e.Chapter, e.Start, e.Observation.Quote);
            foreach (var e in profile.Craft) Add(e.Chapter, e.Start, e.Observation.Quote);
            void Add(int chapter, int start, string quote)
            {
                known.Add(new(book.Source.AnchorId, chapter, start));
                if (techniques.Any(t => t.Situation.Contains(quote, StringComparison.Ordinal) ||
                    t.Method.Contains(quote, StringComparison.Ordinal)))
                    throw new InvalidOperationException("提炼结果包含参考书原句，未保存。");
            }
        }
        if (techniques.SelectMany(t => t.Evidence).Any(e => !known.Contains(e)))
            throw new InvalidOperationException("作者包包含无法验证的证据位置。");
    }

    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        !value.Any(char.IsControl) && ReferencePayloadSanitizer.RedactSensitiveText(value) == value;

    private static void Validate(AuthorTechnique[] items, long[] ids)
    {
        if (items is not { Length: > 0 and <= 128 } || items.Any(t => t is null || !AuthorTechnique.IsDimension(t.Dimension) ||
            !Valid(t.Situation, 160) || !Valid(t.Method, 320) || t.Evidence is not { Length: > 0 and <= 16 } ||
            t.Evidence.Any(e => e is null || e.Chapter < 1 || e.Offset < 0 || !ids.Contains(e.AnchorId)) ||
            t.Evidence.Distinct().Count() != t.Evidence.Length) ||
            !items.SelectMany(t => t.Evidence).Select(e => e.AnchorId).ToHashSet().SetEquals(ids))
            throw new InvalidOperationException("写法或证据无效，或部分作品没有通过审查的写法。");
    }

    private async ValueTask<AuthorPack> RequireAsync(string path, long novelId, string id, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var pack = (await new AuthorPackStore(path).ListAsync(novelId, token, id)).SingleOrDefault();
        if (pack is null || !await AuthorPackStore.AvailableAsync(path, pack, token))
            throw new InvalidOperationException("作者包或来源不可用，请更新作者包或重新选择。");
        return pack;
    }

    public async ValueTask DeleteAsync(long novelId, string packId, CancellationToken token) =>
        await new AuthorPackStore(await PathAsync(novelId, token)).DeleteAsync(novelId, packId, token);

    private static void CheckSelection(long novelId, int? chapter)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(novelId);
        if (chapter is <= 0) throw new ArgumentOutOfRangeException(nameof(chapter));
    }

    public async ValueTask<AuthorPackSelection> GetSelectionAsync(long novelId, int? chapter, CancellationToken token)
    {
        CheckSelection(novelId, chapter);
        return await new AuthorPackStore(await PathAsync(novelId, token)).SelectionAsync(novelId, chapter, token);
    }

    public async ValueTask BindAsync(long novelId, int? chapter, AuthorPackBinding? binding, CancellationToken token)
    {
        CheckSelection(novelId, chapter);
        var path = await PathAsync(novelId, token);
        var version = 0;
        if (binding is not null && binding.PackId != "")
        {
            var pack = await RequireAsync(path, novelId, binding.PackId, token);
            ValidateBinding(binding, pack);
            version = pack.Version;
        }
        await AssertWorkspaceAsync(path, token);
        await new AuthorPackStore(path).BindAsync(novelId, chapter, binding, version, token);
    }

    private static void ValidateBinding(AuthorPackBinding binding, AuthorPack pack)
    {
        var strength = binding.Strength;
        if (strength is null ||
            !InRange(strength.Voice) || !InRange(strength.Character) || !InRange(strength.Plot) ||
            !InRange(strength.Dialogue) || !InRange(strength.Rhythm) ||
            binding.SourceId is long source && !pack.Sources.Any(b => b.AnchorId == source))
            throw new InvalidOperationException("作者包参考作品已变化或强度超出范围，请重新选择。");
        if (!pack.Techniques.Any(binding.Allows))
            throw new InvalidOperationException("选中的作品没有启用的写法，请调整强度或停用作者包。");

        static bool InRange(int value) => value is >= 0 and <= 100;
    }

    public async ValueTask<AuthorWritingGuide?> ResolveAsync(long novelId, int? chapter, string scene, CancellationToken token)
    {
        CheckSelection(novelId, chapter);
        var path = await PathAsync(novelId, token);
        var store = new AuthorPackStore(path);
        var binding = (await store.SelectionAsync(novelId, chapter, token)).Effective;
        if (binding is null || binding.PackId == "") return null;
        var pack = await RequireAsync(path, novelId, binding.PackId, token);
        ValidateBinding(binding, pack);
        var result = await _retrieval.ResolveAsync(pack, binding, scene, token);
        await AssertWorkspaceAsync(path, token);
        if ((await store.SelectionAsync(novelId, chapter, token)).Effective != binding ||
            (await RequireAsync(path, novelId, binding.PackId, token)).Version != pack.Version)
            throw new InvalidOperationException("作者包选择已变化，请重新发起创作。");
        return result with { Binding = binding };
    }

    public async ValueTask EnsureCurrentAsync(long novelId, int? chapter, AuthorWritingGuide guide, CancellationToken token)
    {
        CheckSelection(novelId, chapter);
        var path = await PathAsync(novelId, token);
        var store = new AuthorPackStore(path);
        if (guide.Binding is null || (await store.SelectionAsync(novelId, chapter, token)).Effective != guide.Binding ||
            (await RequireAsync(path, novelId, guide.PackId, token)).Version != guide.Version)
            throw new InvalidOperationException("作者包或选择已发生变化，请重新发起创作。");
        await AssertWorkspaceAsync(path, token);
    }

    public async ValueTask<byte[]> ExportAsync(long novelId, string packId, CancellationToken token)
    {
        var path = await PathAsync(novelId, token);
        var pack = await RequireAsync(path, novelId, packId, token);
        // 导出只保留包内书序号和证据位置，避免携带本地路径、原文和数据库标识。
        var indices = pack.Sources.Select((s, i) => (s.AnchorId, Number: i + 1L)).ToDictionary(v => v.AnchorId, v => v.Number);
        var items = pack.Techniques.Select(t => t with
        {
            Evidence = t.Evidence.Select(e => e with { AnchorId = indices[e.AnchorId] }).ToArray()
        }).ToArray();
        await AssertWorkspaceAsync(path, token);
        return JsonSerializer.SerializeToUtf8Bytes(new PortableAuthorPack(1, pack.Name, pack.Author, indices.Count, items),
            AuthorPackJson.Default.PortableAuthorPack);
    }

    public async ValueTask<AuthorPack> ImportAsync(long novelId, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var path = await PathAsync(novelId, token);
        if (data.Length is 0 or > 1_048_576) throw new InvalidOperationException("作者包大小无效，上限 1 MiB。");
        PortableAuthorPack? input;
        try { input = JsonSerializer.Deserialize(data.Span, AuthorPackJson.Default.PortableAuthorPack); }
        catch (JsonException) { throw new InvalidOperationException("作者包格式无效。"); }
        if (input is not { Format: 1, Books: >= 1 and <= 16 } || !Valid(input.Name, 64) || !Valid(input.Author, 128))
            throw new InvalidOperationException("作者包版本或属性无效。");
        var sources = Enumerable.Range(1, input.Books).Select(i => new AuthorPackSource(i, $"来源 {i}", "", "", "")).ToArray();
        Validate(input.Techniques, sources.Select(s => s.AnchorId).ToArray());
        var pack = new AuthorPack(Guid.NewGuid().ToString("N"), novelId, input.Name, input.Author,
            1, "导入", sources, input.Techniques, true);
        await AssertWorkspaceAsync(path, token);
        await new AuthorPackStore(path).SaveAsync(pack, token);
        return pack;
    }
}
