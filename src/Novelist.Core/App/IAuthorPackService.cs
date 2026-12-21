using Novelist.Contracts.App;

namespace Novelist.Core.App;

public interface IAuthorPackService
{
    ValueTask<IReadOnlyList<AuthorPack>> ListAsync(long novelId, CancellationToken token);
    ValueTask<AuthorPack> BuildAsync(BuildAuthorPack input, Action<AuthorPackProgress>? progress, CancellationToken token);
    ValueTask DeleteAsync(long novelId, string packId, CancellationToken token);
    ValueTask<AuthorPackSelection> GetSelectionAsync(long novelId, int? chapter, CancellationToken token);

    // 传 null 删除选择并恢复继承，传空 PackId 则显式停用。
    ValueTask BindAsync(long novelId, int? chapter, AuthorPackBinding? binding, CancellationToken token);
    ValueTask<AuthorWritingGuide?> ResolveAsync(long novelId, int? chapter, string scene, CancellationToken token);
    ValueTask EnsureCurrentAsync(long novelId, int? chapter, AuthorWritingGuide guide, CancellationToken token);
    ValueTask<byte[]> ExportAsync(long novelId, string packId, CancellationToken token);
    ValueTask<AuthorPack> ImportAsync(long novelId, ReadOnlyMemory<byte> data, CancellationToken token);
}

public sealed record AuthorBook(AuthorPackSource Source, ReferenceStoryProfile Profile);
public sealed record AuthorBookSummary(AuthorPackSource Source, AuthorTechnique[] Techniques);

public interface IAuthorPackAnalyzer
{
    ValueTask<StoryAnalysisModel> SelectModelAsync(CancellationToken token);
    ValueTask<AuthorTechnique[]> AnalyzeAsync(StoryAnalysisModel model, IReadOnlyList<AuthorBook> books,
        Action<AuthorPackProgress>? progress, Func<CancellationToken, ValueTask> checkAccess, CancellationToken token);
    ValueTask<AuthorTechnique[]> MergeAsync(StoryAnalysisModel model, IReadOnlyList<AuthorBookSummary> summaries,
        Action<AuthorPackProgress>? progress, Func<CancellationToken, ValueTask> checkAccess, CancellationToken token);
}
