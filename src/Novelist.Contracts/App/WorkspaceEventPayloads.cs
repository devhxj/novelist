using System.Text.Json.Serialization;

namespace Novelist.Contracts.App;

public sealed record ChatStartedEventPayload(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("turn_id")] int TurnId)
{
    [JsonIgnore] public Guid RequestId { get; init; }
}

public sealed record ChatTitleUpdatedEventPayload(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("title")] string Title);

public sealed record FileChangedEventPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("path")] string Path);
