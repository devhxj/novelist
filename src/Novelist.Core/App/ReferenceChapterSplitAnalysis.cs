using Novelist.Contracts.App;

namespace Novelist.Core.App;

// Desktop-only entry point. The bridge cannot dispatch an external process.
public interface IReferenceChapterIndexService
{
    ValueTask<ReferenceChapterSplitProfilePayload> AnalyzeBookAsync(
        ReferenceChapterIndexRequest request, CancellationToken cancellationToken);

    ValueTask<ChapterIndexResumeInfo?> GetResumeInfoAsync(
        long novelId, long anchorId, CancellationToken cancellationToken);
}

public sealed record ReferenceChapterIndexRequest(
    long NovelId, long AnchorId, Guid RequestId, string Mode, string SourceHash, bool Restart = false);

public sealed record ChapterIndexResumeInfo(int Completed, int Total, string Model);
public readonly record struct ChapterIndexWindow(int First, int Last);

public interface IChapterIndexCheckpoints
{
    ValueTask<IReadOnlyDictionary<ChapterIndexWindow, int[]>> LoadAsync(
        string version, string provider, string model, string reasoning, int total, CancellationToken cancellationToken);
    ValueTask SaveAsync(ChapterIndexWindow window, int[] lines, CancellationToken cancellationToken);
}

public interface IReferenceChapterIndexAnalyzer
{
    ValueTask<ReferenceChapterIndex> AnalyzeAsync(
        ReferenceChapterIndexRequest request,
        string normalizedSource,
        Func<ReferenceChapterSplitProgress, ValueTask> report,
        CancellationToken cancellationToken, IChapterIndexCheckpoints? checkpoints = null);
}

/// <summary>One-based line numbers in the immutable, LF-normalized source supplied by the host.</summary>
public sealed record ReferenceChapterIndex(IReadOnlyList<int> HeadingLines, string ProviderName, string ModelId);

public interface IExternalChapterAgent
{
    ValueTask<string> RunAsync(string prompt, string jsonSchema, CancellationToken cancellationToken);
}
