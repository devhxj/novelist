using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

/// <summary>按阅读顺序累积已审查的证据，后文揭示的身份不会改写早期记录。</summary>
internal sealed partial class StoryProfileBuilder(string source) : IStoryHistory
{
    private readonly List<ReferenceStoryEvidence<ReferenceCharacterChange>> _characters = [];
    private readonly List<ReferenceStoryEvidence<ReferenceStoryEvent>> _events = [];
    private readonly List<ReferenceStoryEvidence<ReferenceAuthorChoice>> _craft = [];
    private readonly List<ReferenceStoryReview> _reviews = [];
    private readonly List<ReferenceStoryUsage> _usage = [];
    private readonly StoryCharacterIndex _people = new();
    private readonly Dictionary<int, (int Start, int End)> _ranges = [];
    private readonly Dictionary<int, ReferenceStoryEvidence<ReferenceStoryEvent>> _priorEvents = [];

    public ReferenceStoryProfile ToProfile(long anchorId, string split, string model, int through) =>
        new(anchorId, split, model, through, _characters, _events, _craft) { Reviews = _reviews, Usage = _usage };

    public void Append(int chapter, int start, int end, ReviewedStoryNotes batch)
    {
        if (batch.Review is null || batch.Review.Chapter != chapter || batch.Accepted is null ||
            batch.Review.Unsupported is < 0 or > 24 || batch.Review.Uncertain is < 0 or > 24 ||
            batch.Review.Contradicted is < 0 or > 24)
            throw new InvalidOperationException($"第 {chapter} 章画像缺少审查记录。");
        var notes = batch.Accepted;
        Validate(chapter, start, end, notes);
        if (batch.Usage is { } usage)
        {
            if (usage.Chapter != chapter || usage.Requests is < 0 or > 6 || usage.ReportedRequests < 0 ||
                usage.ReportedRequests > usage.Requests || usage.ReportedTokens < 0 ||
                usage.ReportedTokens > 2L * int.MaxValue * usage.ReportedRequests)
                throw new InvalidOperationException($"第 {chapter} 章画像用量记录无效。");
            _usage.Add(usage);
        }
        _reviews.Add(batch.Review);
        foreach (var item in notes.Characters.Select(c =>
            new ReferenceStoryEvidence<ReferenceCharacterChange>(chapter, Offset(c.Quote), c)).OrderBy(e => e.Start))
        {
            _characters.Add(item);
            _people.Add(item);
        }
        foreach (var item in notes.Events.Select(e =>
            new ReferenceStoryEvidence<ReferenceStoryEvent>(chapter, Offset(e.Quote), e)).OrderBy(e => e.Start))
        {
            _events.Add(item);
            _priorEvents.Add(item.Start, item);
        }
        _craft.AddRange(notes.Craft.Select(c =>
            new ReferenceStoryEvidence<ReferenceAuthorChoice>(chapter, Offset(c.Quote), c)).OrderBy(e => e.Start));

        int Offset(string quote)
        {
            var offset = source.IndexOf(quote, start, end - start, StringComparison.Ordinal);
            _ranges[offset] = (start, end);
            return offset;
        }
    }

    public void Validate(int chapter, int start, int end, ReferenceStoryNotes notes)
    {
        if (notes.Characters is not { Length: <= 8 } || notes.Events is not { Length: <= 8 } ||
            notes.Craft is not { Length: <= 8 }) throw Invalid();

        foreach (var change in notes.Characters)
        {
            if (change is null || !ShortName(change.Person) || change.Alias is not { Length: <= 64 } ||
                change.PersonIdentity is not { Length: <= 48 } || change.TargetIdentity is not { Length: <= 48 } ||
                (string.IsNullOrWhiteSpace(change.Target) && !string.IsNullOrWhiteSpace(change.TargetIdentity)) ||
                change.Target is not { Length: <= 64 } || !ValidText(change.Goal, change.Action,
                    change.Knowledge, change.Relationship, change.Inference) ||
                string.IsNullOrWhiteSpace(change.Target) != string.IsNullOrWhiteSpace(change.Relationship) ||
                string.IsNullOrWhiteSpace(change.Action + change.Goal + change.Knowledge + change.Relationship + change.Alias))
                throw Invalid();
            Locate(change.Quote);
        }

        var locations = new HashSet<int>();
        foreach (var turn in notes.Events)
        {
            if (turn is null || !ValidText(turn.Cause, turn.Action, turn.Consequence) ||
                string.IsNullOrWhiteSpace(turn.Action)) throw Invalid();
            if (!locations.Add(Locate(turn.Quote)) ||
                turn.PriorEventStart != -1 && !_priorEvents.ContainsKey(turn.PriorEventStart)) throw Invalid();
        }

        foreach (var craft in notes.Craft)
        {
            if (craft is null || string.IsNullOrEmpty(craft.Feature) || string.IsNullOrEmpty(craft.Label) ||
                !ReferenceStyleTaxonomy.IsSupportedLabel(craft.Feature, craft.Label) ||
                !ValidText(craft.Situation, craft.Method, craft.Effect) || string.IsNullOrWhiteSpace(craft.Situation) ||
                string.IsNullOrWhiteSpace(craft.Method) ||
                string.IsNullOrWhiteSpace(craft.Effect)) throw Invalid();
            Locate(craft.Quote);
        }

        int Locate(string quote)
        {
            if (quote is not { Length: >= 6 and <= 120 } || string.IsNullOrWhiteSpace(quote)) throw Invalid();
            var body = source.AsSpan(start, end - start);
            var offset = body.IndexOf(quote, StringComparison.Ordinal);
            if (offset < 0 || offset != body.LastIndexOf(quote, StringComparison.Ordinal))
                throw new InvalidOperationException($"第 {chapter} 章画像证据无法唯一定位，请重试该段。");
            return start + offset;
        }

        InvalidOperationException Invalid() => new($"第 {chapter} 章画像字段无效，请重试该段。");
        static bool ValidText(params string[] fields) => fields.All(field => field is { Length: <= 240 });
        static bool ShortName(string name) => name is { Length: <= 64 } && !string.IsNullOrWhiteSpace(name);
    }
}
