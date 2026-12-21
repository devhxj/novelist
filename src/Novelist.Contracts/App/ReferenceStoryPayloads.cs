namespace Novelist.Contracts.App;

// 原文事实与推测分开保存。身份短语只在当前参考书中用于区分同名人物。
public sealed record ReferenceCharacterChange(
    string Person, string Alias, string Goal, string Action, string Knowledge,
    string Target, string Relationship, string Inference, string Quote,
    string PersonIdentity = "", string TargetIdentity = "");

public sealed record ReferenceStoryEvent(
    string Cause, string Action, string Consequence, string Quote, int PriorEventStart = -1);

public sealed record ReferenceAuthorChoice(
    string Feature, string Label, string Method, string Effect, string Quote, string Situation = "");

public sealed record ReferenceStoryNotes(
    ReferenceCharacterChange[] Characters, ReferenceStoryEvent[] Events, ReferenceAuthorChoice[] Craft);

public sealed record ReferenceStoryProgress(int Completed, int Total, int ChapterIndex, bool Reused,
    int NewRequests = 0);

public sealed record ReferenceStoryUsage(int Chapter, int Requests, int ReportedRequests, long ReportedTokens);

public sealed record ReferenceStoryReview(int Chapter, int Unsupported, int Uncertain, int Contradicted)
{
    public int Excluded => Unsupported + Uncertain + Contradicted;
}

public sealed record ReferenceStoryEvidence<T>(int Chapter, int Start, T Observation);

public sealed record ReferenceAuthorPattern(
    string Feature, string Label, int ChapterCount, IReadOnlyList<ReferenceStoryEvidence<ReferenceAuthorChoice>> Examples);

public sealed record ReferenceStoryProfile(
    long AnchorId, string SplitProfileId, string Model, int ThroughChapter,
    IReadOnlyList<ReferenceStoryEvidence<ReferenceCharacterChange>> Characters,
    IReadOnlyList<ReferenceStoryEvidence<ReferenceStoryEvent>> Events,
    IReadOnlyList<ReferenceStoryEvidence<ReferenceAuthorChoice>> Craft)
{
    public IReadOnlyList<ReferenceStoryReview> Reviews { get; init; } = [];
    public IReadOnlyList<ReferenceStoryUsage> Usage { get; init; } = [];
    public string Generation { get; init; } = "";
}
