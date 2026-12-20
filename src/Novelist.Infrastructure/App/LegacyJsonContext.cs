using System.Text.Json;
using System.Text.Json.Serialization;

namespace Novelist.Infrastructure.App;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(LegacyDataMigrationService.NovelStoreDocument), TypeInfoPropertyName = "LegacyNovelStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.ChapterStoreDocument), TypeInfoPropertyName = "LegacyChapterStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.PreferenceStoreDocument), TypeInfoPropertyName = "LegacyPreferenceStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.WorldEntityStoreDocument), TypeInfoPropertyName = "LegacyWorldEntityStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.PlanningStoreDocument), TypeInfoPropertyName = "LegacyPlanningStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.ChatSessionStoreDocument), TypeInfoPropertyName = "LegacyChatSessionStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.WritingLogDocument), TypeInfoPropertyName = "LegacyWritingLog")]
[JsonSerializable(typeof(LegacyDataMigrationService.MigrationManifest), TypeInfoPropertyName = "LegacyMigrationManifest")]
[JsonSerializable(typeof(LegacyDataMigrationService.LegacyLlmConfigDocument), TypeInfoPropertyName = "LegacyLlmConfig")]
[JsonSerializable(typeof(LegacyDataMigrationService.UserLlmConfigDocument), TypeInfoPropertyName = "LegacyUserLlmConfig")]
internal partial class LegacyJsonContext : JsonSerializerContext
{
}
