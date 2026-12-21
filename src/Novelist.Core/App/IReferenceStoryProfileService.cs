using Novelist.Contracts.App;

namespace Novelist.Core.App;

public interface IReferenceStoryProfileService
{
    ValueTask<ReferenceStoryProfile> BuildStoryProfileAsync(
        long novelId, long anchorId, string splitProfileId,
        Action<ReferenceStoryProgress>? report, CancellationToken cancellationToken);

    // 不指定拆章方案时，读取最近一次已有正式画像的确认方案。
    ValueTask<ReferenceStoryProfile?> GetStoryProfileAsync(
        long novelId, long anchorId, string? splitProfileId, int? throughChapter,
        CancellationToken cancellationToken);
}

public sealed record StoryAnalysisModel(string Provider, string Model, string Reasoning)
{
    public ModelVersion? Version { get; init; }
}

public interface IStoryHistory
{
    string Recall(string query, int page);
    string ReadEvidence(int offset);
}

public sealed record StoryPassage(int Chapter, string Title, string Text, string Context, IStoryHistory History,
    Func<CancellationToken, ValueTask> EnsureCurrentAsync, Action<long?>? RecordUsage = null);
public sealed record StoryVerdict(string Id, string Status);

public interface IReferenceStoryAnalyzer
{
    ValueTask<StoryAnalysisModel> SelectModelAsync(CancellationToken cancellationToken);

    ValueTask<ReferenceStoryNotes> AnalyzeAsync(StoryAnalysisModel model, StoryPassage passage,
        CancellationToken cancellationToken);

    ValueTask<StoryVerdict[]> ReviewAsync(StoryAnalysisModel model, StoryPassage passage,
        ReferenceStoryNotes candidates, CancellationToken cancellationToken);
}
