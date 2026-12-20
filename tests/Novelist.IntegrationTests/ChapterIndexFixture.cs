using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>Supply known heading positions for materialization fixtures through the real indexing service.</summary>
internal sealed class ChapterIndexFixture(params int[] headingLines) : IReferenceChapterIndexAnalyzer
{
    public static ValueTask<ReferenceChapterSplitProfilePayload> AnalyzeAsync(
        AppInitializationOptions options, ReferenceAnchorPayload anchor, params int[] lines)
    {
        var service = new SqliteReferenceMaterializationService(options, indexAnalyzer: new ChapterIndexFixture(lines));
        return service.AnalyzeBookAsync(Request(anchor), default);
    }

    public static ReferenceChapterIndexRequest Request(ReferenceAnchorPayload anchor) =>
        new(anchor.NovelId, anchor.AnchorId, Guid.NewGuid(), ReferenceChapterSplitModes.Agent, anchor.SourceFileHash);

    public ValueTask<ReferenceChapterIndex> AnalyzeAsync(
        ReferenceChapterIndexRequest request,
        string normalizedSource,
        Func<ReferenceChapterSplitProgress, ValueTask> report,
        CancellationToken cancellationToken,
        IChapterIndexCheckpoints? checkpoints = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ReferenceChapterIndex(headingLines, "fixture", "chapter-index"));
    }
}
