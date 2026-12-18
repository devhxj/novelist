using System.Text.Json.Serialization;

namespace Novelist.Contracts.App;

public static class ReferenceChapterSplitModes
{
    public const string Auto = "auto";
    public const string Manual = "manual";

    public static IReadOnlyList<string> All { get; } = [Auto, Manual];
}

public static class ReferenceChapterSplitProfileStates
{
    public const string Draft = "draft";
    public const string Validated = "validated";
    public const string Confirmed = "confirmed";
    public const string Stale = "stale";

    public static IReadOnlyList<string> All { get; } = [Draft, Validated, Confirmed, Stale];
}

public static class ReferenceMaterializationBatchSizes
{
    // 逐章：一次一章、失败只挂一章。保留供历史库兼容与回滚。
    public const int ChapterWise = 1;

    // 并发批：一个租约批覆盖多章，由 worker 按自适应并发度并行处理。
    // 前提是章级失败隔离（FailChapterAsync）——否则单章故障会放大成整批报废，
    // 那正是当年废除批次的理由。
    //
    // 取值 5 而非任意值：reference_materialization_runs 上有
    // CHECK (chapter_batch_size IN (1, 5, 10)) 约束，改这个常量前先确认该约束。
    // 批大小只需 >= worker 的并发上限（4），让并发窗口始终有章可做。
    public const int Concurrent = 5;

    public const int Default = Concurrent;
}

public static class ReferenceMaterializationRunStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Failed = "failed";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";

    public static IReadOnlyList<string> All { get; } = [Queued, Running, Failed, Completed, Cancelled];
}

public static class ReferenceMaterializationChapterStates
{
    public const string Pending = "pending";
    public const string BuildingCandidates = "building_candidates";
    public const string LlmQualifying = "llm_qualifying";
    public const string Embedding = "embedding";
    public const string Indexing = "indexing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static IReadOnlyList<string> All { get; } =
    [
        Pending,
        BuildingCandidates,
        LlmQualifying,
        Embedding,
        Indexing,
        Completed,
        Failed,
        Cancelled
    ];
}

public static class ReferenceMaterializationErrorCodes
{
    public const string ChapterSplitOutputInvalid = "materialization_chapter_split_output_invalid";
    public const string LlmNotConfigured = "materialization_llm_not_configured";
    public const string LlmHealthCheckFailed = "materialization_llm_health_check_failed";
    public const string LlmRequestFailed = "materialization_llm_request_failed";
    // 连接在生成完成前被切断（HttpIOException/ResponseEnded 或工具实参写到一半）。
    // 与笼统的 LlmRequestFailed 分开：它可重试，且文案要告诉作者"不是额度问题"。
    public const string LlmRequestInterrupted = "materialization_llm_request_interrupted";
    public const string LlmOutputInvalid = "materialization_llm_output_invalid";
    public const string EmbeddingNotConfigured = "materialization_embedding_not_configured";
    public const string EmbeddingHealthCheckFailed = "materialization_embedding_health_check_failed";
    public const string EmbeddingRequestFailed = "materialization_embedding_request_failed";
    public const string EmbeddingInvalid = "materialization_embedding_invalid";
    public const string VectorIndexFailed = "materialization_vector_index_failed";
    public const string LexicalIndexFailed = "materialization_lexical_index_failed";
    public const string GenerationIncomplete = "materialization_generation_incomplete";
    public const string BlueprintMaterialNotReady = "materialization_blueprint_material_not_ready";
    public const string BlueprintNoRelevantMaterial = "materialization_blueprint_no_relevant_material";
    public const string ChapterSplitProfileStale = "materialization_chapter_split_profile_stale";
    public const string CandidateWindowInvalid = "materialization_candidate_window_invalid";
    public const string RetryRequiresNewRun = "materialization_retry_requires_new_run";
    public const string CandidateReviewConflict = "materialization_candidate_review_conflict";
    public const string CandidateReviewInvalid = "materialization_candidate_review_invalid";
}

public static class ReferenceMaterializationCandidateTypes
{
    public const string Passage = "passage";
    public const string DialogueExchange = "dialogue_exchange";
    public const string ActionReaction = "action_reaction";
    public const string Emotion = "emotion";
    public const string Hook = "hook";
    public const string Payoff = "payoff";
    public const string Transition = "transition";
    public const string QualifiedSentence = "qualified_sentence";

    public static IReadOnlyList<string> All { get; } =
    [
        Passage,
        DialogueExchange,
        ActionReaction,
        Emotion,
        Hook,
        Payoff,
        Transition,
        QualifiedSentence
    ];

    // 章节直接提取（分趟计划）只产出这六种：transition/qualified_sentence 是
    // legacy 窗口管线的类型，趟计划校验与趟内类型过滤都以这份清单为准。
    public static IReadOnlyList<string> ChapterExtractionKinds { get; } =
    [
        Passage,
        DialogueExchange,
        ActionReaction,
        Emotion,
        Hook,
        Payoff
    ];
}

public static class ReferenceMaterializationCandidateDecisions
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string ReviewRequired = "review_required";

    public static IReadOnlyList<string> All { get; } = [Pending, Accepted, Rejected, ReviewRequired];
}

public static class ReferenceMaterializationCandidateReviewActions
{
    public const string Confirm = "confirm";
    public const string Reject = "reject";
    public const string AdjustBoundary = "adjust_boundary";

    public static IReadOnlyList<string> All { get; } = [Confirm, Reject, AdjustBoundary];
}

public sealed record AnalyzeReferenceChapterSplitPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId);

public sealed record PreviewReferenceChapterSplitPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("delimiter_template")] string DelimiterTemplate);

public sealed record ConfirmReferenceChapterSplitPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("split_profile_id")] string SplitProfileId);

public sealed record EnqueueReferenceMaterializationPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("split_profile_id")] string SplitProfileId);

public sealed record GetReferenceMaterializationStatusPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string? RunId = null);

// 重新分组尚未开始的章节。批大小在建 run 时冻结，旧 run（值为 1）跑不了并发；
// 重排让它在不重跑已完成章节的前提下改用新的批大小。
// chapter_batch_size 受 CHECK (chapter_batch_size IN (1, 5, 10)) 约束。
public sealed record RebatchReferenceMaterializationPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("chapter_batch_size")] int ChapterBatchSize,
    [property: JsonPropertyName("run_id")] string? RunId = null);

// applied = false 表示没有可重排的章节（都已开始或已完成），不是错误。
public sealed record ReferenceMaterializationRebatchResultPayload(
    [property: JsonPropertyName("applied")] bool Applied,
    [property: JsonPropertyName("rebatched_chapters")] int RebatchedChapters,
    [property: JsonPropertyName("added_batches")] int AddedBatches);

public sealed record RetryReferenceMaterializationPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string RunId);

public sealed record ListReferenceMaterializationChapterProgressPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("page")] int Page,
    [property: JsonPropertyName("size")] int Size);

public sealed record ListReferenceMaterializationCandidatesPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("decision")] string Decision = ReferenceMaterializationCandidateDecisions.ReviewRequired,
    [property: JsonPropertyName("page")] int Page = 1,
    [property: JsonPropertyName("size")] int Size = 20);

public sealed record ReferenceMaterializationCandidateSourceSpanPayload(
    [property: JsonPropertyName("node_id")] string NodeId,
    [property: JsonPropertyName("start")] int Start,
    [property: JsonPropertyName("end")] int End);

public sealed record ReviewReferenceMaterializationCandidatePayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("candidate_id")] string CandidateId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("expected_version")] long ExpectedVersion,
    [property: JsonPropertyName("source_spans")] IReadOnlyList<ReferenceMaterializationCandidateSourceSpanPayload>? SourceSpans = null);

public sealed record ListActiveReferenceMaterializationMaterialsPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("page")] int Page,
    [property: JsonPropertyName("size")] int Size,
    [property: JsonPropertyName("query")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Query = null);

public sealed record SearchActiveReferenceMaterializationMaterialsPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("max_results")] int MaxResults);

public sealed record ReferenceChapterSplitBoundaryPayload(
    [property: JsonPropertyName("chapter_index")] int ChapterIndex,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("heading_start")] int HeadingStart,
    [property: JsonPropertyName("content_start")] int ContentStart,
    [property: JsonPropertyName("content_end")] int ContentEnd,
    [property: JsonPropertyName("text_hash")] string TextHash);

public sealed record ReferenceChapterSplitProfilePayload(
    [property: JsonPropertyName("split_profile_id")] string SplitProfileId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("source_hash")] string SourceHash,
    [property: JsonPropertyName("split_mode")] string SplitMode,
    [property: JsonPropertyName("pattern_kind")] string PatternKind,
    [property: JsonPropertyName("delimiter_template")] string DelimiterTemplate,
    [property: JsonPropertyName("sample_char_count")] int SampleCharCount,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("chapter_count")] int ChapterCount,
    [property: JsonPropertyName("boundaries")] IReadOnlyList<ReferenceChapterSplitBoundaryPayload> Boundaries,
    [property: JsonPropertyName("model_provider")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ModelProvider = null,
    [property: JsonPropertyName("model_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ModelId = null,
    [property: JsonPropertyName("confidence")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Confidence = null);

public sealed record ReferenceMaterializationModelIdentityPayload(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("model_id")] string ModelId,
    [property: JsonPropertyName("dimensions")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Dimensions = null);

public sealed record ReferenceMaterializationChapterProgressPayload(
    [property: JsonPropertyName("chapter_index")] int ChapterIndex,
    [property: JsonPropertyName("batch_index")] int BatchIndex,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("current_stage")] string CurrentStage,
    [property: JsonPropertyName("candidate_count")] int CandidateCount,
    [property: JsonPropertyName("decided_count")] int DecidedCount,
    [property: JsonPropertyName("accepted_count")] int AcceptedCount,
    [property: JsonPropertyName("rejected_count")] int RejectedCount,
    [property: JsonPropertyName("review_count")] int ReviewCount,
    [property: JsonPropertyName("vector_count")] int VectorCount,
    [property: JsonPropertyName("model_call_count")] int ModelCallCount,
    [property: JsonPropertyName("started_at")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? StartedAt,
    [property: JsonPropertyName("completed_at")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? CompletedAt,
    [property: JsonPropertyName("last_error_code")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastErrorCode,
    [property: JsonPropertyName("last_error_message")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastErrorMessage,
    [property: JsonPropertyName("row_version")] long RowVersion,
    [property: JsonPropertyName("extraction_round_index")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ExtractionRoundIndex = null,
    [property: JsonPropertyName("extraction_round_count")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ExtractionRoundCount = null);

public sealed record ReferenceMaterializationStatusPayload(
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("split_profile_id")] string SplitProfileId,
    [property: JsonPropertyName("generation_id")] string GenerationId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("chapter_batch_size")] int ChapterBatchSize,
    [property: JsonPropertyName("total_chapters")] int TotalChapters,
    [property: JsonPropertyName("processed_chapters")] int ProcessedChapters,
    [property: JsonPropertyName("total_chapter_batches")] int TotalChapterBatches,
    [property: JsonPropertyName("completed_chapter_batches")] int CompletedChapterBatches,
    [property: JsonPropertyName("current_batch_index")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CurrentBatchIndex,
    [property: JsonPropertyName("current_batch_start_chapter")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CurrentBatchStartChapter,
    [property: JsonPropertyName("current_batch_end_chapter")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CurrentBatchEndChapter,
    [property: JsonPropertyName("candidate_count")] int CandidateCount,
    [property: JsonPropertyName("accepted_count")] int AcceptedCount,
    [property: JsonPropertyName("rejected_count")] int RejectedCount,
    [property: JsonPropertyName("review_count")] int ReviewCount,
    [property: JsonPropertyName("vector_count")] int VectorCount,
    [property: JsonPropertyName("model_call_count")] int ModelCallCount,
    [property: JsonPropertyName("llm")] ReferenceMaterializationModelIdentityPayload Llm,
    [property: JsonPropertyName("embedding")] ReferenceMaterializationModelIdentityPayload Embedding,
    [property: JsonPropertyName("last_error_code")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastErrorCode,
    [property: JsonPropertyName("last_error_message")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastErrorMessage,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("completed_at")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? CompletedAt,
    [property: JsonPropertyName("vector_index_healthy")] bool VectorIndexHealthy,
    [property: JsonPropertyName("next_action")] string NextAction);

public sealed record ReferenceMaterializationMaterialTagsPayload(
    [property: JsonPropertyName("narrative_functions")] IReadOnlyList<string> NarrativeFunctions,
    [property: JsonPropertyName("emotion_mechanics")] IReadOnlyList<string> EmotionMechanics,
    [property: JsonPropertyName("pov")] IReadOnlyList<string> Pov,
    [property: JsonPropertyName("techniques")] IReadOnlyList<string> Techniques)
{
    [JsonPropertyName("scene_beat_roles")]
    public IReadOnlyList<string> SceneBeatRoles { get; init; } = [];

    [JsonPropertyName("character_relations")]
    public IReadOnlyList<string> CharacterRelations { get; init; } = [];

    [JsonPropertyName("causal_information_roles")]
    public IReadOnlyList<string> CausalInformationRoles { get; init; } = [];
}

public sealed record ReferenceMaterializationCandidatePayload(
    [property: JsonPropertyName("candidate_id")] string CandidateId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("chapter_index")] int ChapterIndex,
    [property: JsonPropertyName("candidate_type")] string CandidateType,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("decision_origin")] string DecisionOrigin,
    [property: JsonPropertyName("quality_score")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? QualityScore,
    [property: JsonPropertyName("confidence")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Confidence,
    [property: JsonPropertyName("tags")] ReferenceMaterializationMaterialTagsPayload Tags,
    [property: JsonPropertyName("reason_codes")] IReadOnlyList<string> ReasonCodes,
    [property: JsonPropertyName("text_preview")] string TextPreview,
    [property: JsonPropertyName("source_spans")] IReadOnlyList<ReferenceMaterializationCandidateSourceSpanPayload> SourceSpans,
    [property: JsonPropertyName("source_node_count")] int SourceNodeCount,
    [property: JsonPropertyName("row_version")] long RowVersion);

public sealed record ReferenceMaterializationCandidateReviewResultPayload(
    [property: JsonPropertyName("candidate_id")] string CandidateId,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("row_version")] long RowVersion,
    [property: JsonPropertyName("requalification_queued")] bool RequalificationQueued,
    [property: JsonPropertyName("status")] ReferenceMaterializationStatusPayload Status);

public sealed record ReferenceMaterializationMaterialPayload(
    [property: JsonPropertyName("material_id")] string MaterialId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("generation_id")] string GenerationId,
    [property: JsonPropertyName("material_type")] string MaterialType,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("quality_score")] double QualityScore,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("tags")] ReferenceMaterializationMaterialTagsPayload Tags,
    [property: JsonPropertyName("reason_codes")] IReadOnlyList<string> ReasonCodes);

public sealed record ReferenceMaterializationSemanticSearchHitPayload(
    [property: JsonPropertyName("material")] ReferenceMaterializationMaterialPayload Material,
    [property: JsonPropertyName("vector_score")] double VectorScore,
    [property: JsonPropertyName("score_components")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, double>? ScoreComponents = null);

public sealed record GetLatestReferenceChapterSplitProfilePayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId);

public sealed record ReferenceMaterializationProgressEventPayload(
    [property: JsonPropertyName("novel_id")] long NovelId,
    [property: JsonPropertyName("anchor_id")] long AnchorId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("processed_chapters")] int ProcessedChapters,
    [property: JsonPropertyName("total_chapters")] int TotalChapters,
    [property: JsonPropertyName("accepted_count")] int AcceptedCount,
    [property: JsonPropertyName("review_count")] int ReviewCount,
    [property: JsonPropertyName("vector_count")] int VectorCount,
    [property: JsonPropertyName("active_job_count")] int ActiveJobCount,
    [property: JsonPropertyName("last_error_message")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LastErrorMessage = null);
