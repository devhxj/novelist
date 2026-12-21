using System.Text.Json;
using System.Text.Json.Serialization;
using Novelist.Contracts.App;

namespace Novelist.Infrastructure.App;

/// <summary>
/// 文件存储与本地配置使用的源生成 JSON 元数据。
/// NativeAOT 发布时不再依赖运行时代码生成，同时保持 Web 命名策略与缩进写入。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AppSettingsPayload), TypeInfoPropertyName = "AppSettings")]
[JsonSerializable(typeof(EmbeddingConfigPayload), TypeInfoPropertyName = "EmbeddingConfig")]
[JsonSerializable(typeof(ModelInfoPayload), TypeInfoPropertyName = "ModelInfo")]
[JsonSerializable(typeof(StyleSampleStatsPayload), TypeInfoPropertyName = "StyleSampleStats")]
[JsonSerializable(typeof(FileSystemChapterContentService.ChapterStoreDocument), TypeInfoPropertyName = "ChapterStore")]
[JsonSerializable(typeof(FileSystemNovelService.NovelStoreDocument), TypeInfoPropertyName = "NovelStore")]
[JsonSerializable(typeof(FileSystemPreferenceService.PreferenceStoreDocument), TypeInfoPropertyName = "PreferenceStore")]
[JsonSerializable(typeof(FileSystemPlanningService.PlanningStoreDocument), TypeInfoPropertyName = "PlanningStore")]
[JsonSerializable(typeof(FileSystemWorldEntityService.WorldEntityStoreDocument), TypeInfoPropertyName = "WorldEntityStore")]
[JsonSerializable(typeof(FileSystemStyleSampleService.StyleSampleStoreDocument), TypeInfoPropertyName = "StyleSampleStore")]
[JsonSerializable(typeof(FileSystemWritingStatisticsService.WritingLogDocument), TypeInfoPropertyName = "WritingLog")]
[JsonSerializable(typeof(FileSystemWritingStatisticsService.ChapterStoreDocument), TypeInfoPropertyName = "WritingStatisticsChapterStore")]
[JsonSerializable(typeof(FileSystemNovelImportRunService.NovelImportRunStoreDocument), TypeInfoPropertyName = "NovelImportRunStore")]
[JsonSerializable(typeof(FileSystemNovelImportRecoveryService.NovelImportRecoveryStoreDocument), TypeInfoPropertyName = "NovelImportRecoveryStore")]
[JsonSerializable(typeof(FileSystemStyleSkillExtractionService.StyleSkillExtractionStoreDocument), TypeInfoPropertyName = "StyleSkillExtractionStore")]
[JsonSerializable(typeof(FileSystemChatSessionService.ChatSessionStoreDocument), TypeInfoPropertyName = "ChatSessionStore")]
[JsonSerializable(typeof(FileSystemAppInitializationService.AppPointerConfig), TypeInfoPropertyName = "AppPointerConfig")]
[JsonSerializable(typeof(AppDataDirectoryResolver.AppPointerConfig), TypeInfoPropertyName = "ResolverAppPointerConfig")]
[JsonSerializable(typeof(DataDirectoryRelocationService.RelocationManifest), TypeInfoPropertyName = "RelocationManifest")]
[JsonSerializable(typeof(FileSystemLlmConfigurationService.UserLlmConfigDocument), TypeInfoPropertyName = "UserLlmConfig")]
[JsonSerializable(typeof(FileSystemLlmConfigurationService.DiscoverModelsResponse), TypeInfoPropertyName = "DiscoverModelsResponse")]
[JsonSerializable(typeof(FileSystemSkillCatalogService.ChatCompletionResponse), TypeInfoPropertyName = "SkillCatalogChatCompletionResponse")]
internal sealed partial class FileSystemJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(StandardChatCompletionClient.ModelProfile))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject), TypeInfoPropertyName = "JsonObject")]
internal sealed partial class FileSystemCompactJsonContext : JsonSerializerContext;
