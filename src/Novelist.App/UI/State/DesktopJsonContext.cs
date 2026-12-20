using System.Text.Json.Serialization;
using Novelist.Contracts.App;

namespace Novelist.App.UI.State;

internal sealed record ThemePreference([property: JsonPropertyName("dark")] bool Dark);
internal sealed record PersonalitySummary([property: JsonPropertyName("summary")] string Summary);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ThemePreference))]
[JsonSerializable(typeof(PersonalitySummary))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(NovelImportReconciliationResultPayload))]
internal partial class DesktopJsonContext : JsonSerializerContext
{
    internal static readonly DesktopJsonContext Indented = new(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}
