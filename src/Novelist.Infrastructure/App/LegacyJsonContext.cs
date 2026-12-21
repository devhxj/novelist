using System.Text.Json;
using System.Text.Json.Serialization;

namespace Novelist.Infrastructure.App;

// 仅保留迁移专用格式。其余目标文件与日常读写共用 FileSystemJsonContext。
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LegacyDataMigrationService.ChapterStoreDocument), TypeInfoPropertyName = "LegacyChapterStore")]
[JsonSerializable(typeof(LegacyDataMigrationService.MigrationManifest), TypeInfoPropertyName = "LegacyMigrationManifest")]
[JsonSerializable(typeof(LegacyDataMigrationService.LegacyLlmConfigDocument), TypeInfoPropertyName = "LegacyLlmConfig")]
internal sealed partial class LegacyJsonContext : JsonSerializerContext;
