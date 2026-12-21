using System.Text.Json.Serialization;

namespace Novelist.Contracts.App;

public sealed record AuthorPackSource(long AnchorId, string Title, string SourceHash, string SplitProfileId, string Generation);

// 本地证据使用参考书 ID，导出时改为包内从 1 起算的书序号。偏移始终以规范化原文为准。
public sealed record AuthorPackEvidence(long AnchorId, int Chapter, int Offset);

public sealed record AuthorTechnique(string Dimension, string Situation, string Method, AuthorPackEvidence[] Evidence)
{
    public static bool IsDimension(string value) => value is "voice" or "character" or "plot" or "dialogue" or "rhythm";

    [JsonIgnore]
    public string Label => Dimension switch
    {
        "voice" => "语言笔触", "character" => "人物塑造", "plot" => "剧情结构",
        "dialogue" => "对白风格", "rhythm" => "叙事节奏", _ => throw new InvalidOperationException("作者包维度无效。")
    };
}

public sealed record AuthorPack(string Id, long NovelId, string Name, string Author, int Version, string Model,
    AuthorPackSource[] Sources, AuthorTechnique[] Techniques, bool Imported = false)
{
    public bool Available { get; init; } = true;
    public string? SummaryHash { get; init; }
}

public sealed record BuildAuthorPack(long NovelId, string Name, long[] AnchorIds, string? Id = null,
    int? ExpectedVersion = null, bool ForceRebuild = false);
public sealed record AuthorPackProgress(string Stage, int Completed, int Total, int ReusedBooks = 0);

public sealed record AuthorPackStrength(int Voice = 80, int Character = 60, int Plot = 40, int Dialogue = 70, int Rhythm = 60)
{
    public int Weight(string key) => key switch
    {
        "voice" => Voice, "character" => Character, "plot" => Plot,
        "dialogue" => Dialogue, "rhythm" => Rhythm, _ => 0
    };
}

public sealed record AuthorPackBinding(string PackId, AuthorPackStrength Strength, long? SourceId = null, bool Review = true)
{
    // 单书模式也能用跨书共性，前提是所选作品提供了证据。
    public bool Allows(AuthorTechnique technique) =>
        Strength.Weight(technique.Dimension) > 0 &&
        (SourceId is null || technique.Evidence.Any(e => e.AnchorId == SourceId));
}

public sealed record AuthorPackSelection(AuthorPackBinding? Default, AuthorPackBinding? Chapter)
{
    // 未设置本章选择时才继承。空 PackId 表示明确停用。
    public AuthorPackBinding? Effective => Chapter ?? Default;
}

public sealed record AuthorWritingGuide(string PackId, int Version, string Name, string Guidance, bool Review,
    bool RankedByScene = false)
{
    public AuthorPackBinding? Binding { get; init; }
}
