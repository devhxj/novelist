using Novelist.Contracts.App;
using Novelist.Core.App;

namespace Novelist.App.UI.Localization;

/// <summary>
/// 全站中文枚举与状态展示单一真值（W3-07），杜绝向界面裸露后端英文枚举键。
/// </summary>
public static class NovelistDisplayLabels
{
    public static string MaterialType(string? value) => value switch
    {
        ReferenceMaterialTypes.Chapter => "章节",
        ReferenceMaterialTypes.Paragraph => "段落",
        ReferenceMaterialTypes.Sentence => "句子",
        ReferenceMaterialTypes.Passage => "选段",
        ReferenceMaterialTypes.Scene => "场景",
        ReferenceMaterialTypes.Beat => "节拍",
        ReferenceMaterialTypes.DialogueExchange => "对白交锋",
        ReferenceMaterialTypes.ActionAfterbeat => "动作余波",
        ReferenceMaterialTypes.ImageMotif => "意象母题",
        ReferenceMaterialTypes.Hook => "悬念钩子",
        ReferenceMaterialTypes.Payoff => "伏笔回收",
        ReferenceMaterialTypes.Transition => "转场衔接",
        ReferenceMaterializationCandidateTypes.ActionReaction => "动作反应",
        ReferenceMaterializationCandidateTypes.Emotion => "情绪描写",
        ReferenceMaterializationCandidateTypes.QualifiedSentence => "精选句料",
        _ => Fallback(value, "素材")
    };

    public static string FeatureFamily(string? value) => value switch
    {
        ReferenceCorpusFeatureFamilies.Syntax => "句法结构",
        ReferenceCorpusFeatureFamilies.Rhythm => "节奏韵律",
        ReferenceCorpusFeatureFamilies.Sensory => "感官描写",
        ReferenceCorpusFeatureFamilies.Emotion => "情绪张力",
        ReferenceCorpusFeatureFamilies.Rhetoric => "修辞表现",
        ReferenceCorpusFeatureFamilies.Narrative => "叙事推进",
        ReferenceCorpusFeatureFamilies.Pov => "叙事视角",
        ReferenceCorpusFeatureFamilies.Action => "动作调度",
        ReferenceCorpusFeatureFamilies.Character => "人物刻画",
        ReferenceCorpusFeatureFamilies.Commercial => "爽点商业性",
        ReferenceCorpusFeatureFamilies.Scene => "场景营造",
        ReferenceCorpusFeatureFamilies.Trope => "桥段母题",
        ReferenceAdvancedMaterialFamilies.World => "世界观",
        ReferenceAdvancedMaterialFamilies.Style => "文风",
        ReferenceAdvancedMaterialFamilies.Craft => "写作技法",
        ReferenceAdvancedMaterialFamilies.Technique => "表现手法",
        ReferenceAdvancedMaterialFamilies.Structure => "叙事结构",
        _ => Fallback(value, "综合维度")
    };

    public static string AdvancedLayer(string? value) => value switch
    {
        ReferenceAdvancedMaterialLayers.Observation => "特征观察",
        ReferenceAdvancedMaterialLayers.Specimen => "技法机理",
        ReferenceAdvancedMaterialLayers.Strategy => "写作策略",
        _ => Fallback(value, "高级素材")
    };

    public static string ReviewState(string? value) => value switch
    {
        ReferenceAdvancedMaterialReviewStates.Unverified => "待复核",
        ReferenceAdvancedMaterialReviewStates.Confirmed => "已确认",
        ReferenceAdvancedMaterialReviewStates.Rejected => "已驳回",
        ReferenceMaterializationCandidateDecisions.Pending => "待判定",
        ReferenceMaterializationCandidateDecisions.Accepted => "已入库",
        ReferenceMaterializationCandidateDecisions.ReviewRequired => "待人工复核",
        _ => Fallback(value, "待处理")
    };

    public static string AnchorBuildState(string? value) => value switch
    {
        ReferenceAnchorBuildStates.Created => "已登记",
        ReferenceAnchorBuildStates.Importing => "导入中",
        ReferenceAnchorBuildStates.SourceImported => "已导入原文",
        ReferenceAnchorBuildStates.Segmenting => "分段中",
        ReferenceAnchorBuildStates.SegmentsBuilt => "已分段",
        ReferenceAnchorBuildStates.ExtractingMaterials => "提取素材中",
        ReferenceAnchorBuildStates.MaterialsExtracted => "已提取素材",
        ReferenceAnchorBuildStates.DetectingSlots => "识别槽位中",
        ReferenceAnchorBuildStates.SlotsDetected => "已识别槽位",
        ReferenceAnchorBuildStates.Embedding => "生成向量中",
        ReferenceAnchorBuildStates.Ready => "已就绪",
        ReferenceAnchorBuildStates.FailedImport => "导入失败",
        ReferenceAnchorBuildStates.FailedSegmenting => "分段失败",
        ReferenceAnchorBuildStates.FailedExtraction => "提取失败",
        ReferenceAnchorBuildStates.FailedSlotting => "槽位识别失败",
        ReferenceAnchorBuildStates.FailedEmbedding => "向量生成失败",
        ReferenceAnchorBuildStates.Cancelled => "已取消",
        ReferenceAnchorBuildStates.Stale => "源文件已变更",
        _ => Fallback(value, "未知状态")
    };

    public static string MaterializationRunState(string? value) => value switch
    {
        ReferenceMaterializationRunStates.Queued => "排队中",
        ReferenceMaterializationRunStates.Running => "材料化进行中",
        ReferenceMaterializationRunStates.Completed => "已完成",
        ReferenceMaterializationRunStates.Failed => "失败",
        ReferenceMaterializationRunStates.Cancelled => "已取消",
        _ => Fallback(value, "待开始")
    };

    public static string MaterializationChapterState(string? value) => value switch
    {
        ReferenceMaterializationChapterStates.Pending => "等待处理",
        ReferenceMaterializationChapterStates.BuildingCandidates => "构建候选",
        ReferenceMaterializationChapterStates.LlmQualifying => "模型甄选",
        ReferenceMaterializationChapterStates.Embedding => "向量嵌入",
        ReferenceMaterializationChapterStates.Indexing => "写入索引",
        ReferenceMaterializationChapterStates.Completed => "已完成",
        ReferenceMaterializationChapterStates.Failed => "失败",
        ReferenceMaterializationChapterStates.Cancelled => "已取消",
        _ => Fallback(value, "等待处理")
    };

    public static string SplitProfileState(string? value) => value switch
    {
        ReferenceChapterSplitProfileStates.Draft => "草稿",
        ReferenceChapterSplitProfileStates.Validated => "待确认",
        ReferenceChapterSplitProfileStates.Confirmed => "已确认",
        ReferenceChapterSplitProfileStates.Stale => "已过期",
        _ => Fallback(value, "待确认")
    };

    public static string SplitMode(string? value) => value switch
    {
        ReferenceChapterSplitModes.Auto => "自动识别",
        ReferenceChapterSplitModes.Manual => "手动模板",
        _ => Fallback(value, "自动识别")
    };

    public static string SourceKind(string? value) => value switch
    {
        ReferenceSourceKinds.Markdown => "Markdown",
        ReferenceSourceKinds.Text => "纯文本 (TXT)",
        "epub" => "EPUB 电子书",
        "docx" => "Word 文档",
        _ => Fallback(value, "文本")
    };

    public static string StoryArcType(string? value) => value switch
    {
        StoryArcTypes.Main => "主线",
        StoryArcTypes.Sub => "支线",
        StoryArcTypes.Character => "角色弧",
        StoryArcTypes.Background => "背景线",
        _ => Fallback(value, "支线")
    };

    public static string StoryArcStatus(string? value) => value switch
    {
        "planned" => "规划中",
        "active" => "推进中",
        "completed" => "已完结",
        "abandoned" => "已废弃",
        _ => Fallback(value, "推进中")
    };

    public static string ReaderPerspectiveType(string? value) => value switch
    {
        ReaderPerspectiveTypes.Known => "已知事实",
        ReaderPerspectiveTypes.Suspense => "悬念未知",
        ReaderPerspectiveTypes.Misconception => "读者误知",
        _ => Fallback(value, "已知事实")
    };

    public static string TimelineCategory(string? value) => value switch
    {
        TimelineCategories.Foreshadowing => "伏笔",
        TimelineCategories.UserDirective => "写作指令",
        _ => Fallback(value, "伏笔")
    };

    public static string TimelineStatus(string? value) => value switch
    {
        "active" => "生效中",
        "resolved" => "已回收",
        "abandoned" => "已废弃",
        _ => Fallback(value, "生效中")
    };

    public static string SearchHitType(string? value) => value switch
    {
        "content" => "正文命中",
        "rag" => "语义召回",
        "chapter" => "章节标题",
        "outline" => "章节细纲",
        "novelist" => "故事状态",
        "character" => "角色",
        "location" => "地点",
        "story_arc" or "storyarc" or "arc" => "故事弧线",
        "timeline" => "时间线",
        "reader" or "reader_perspective" => "读者视角",
        "preference" => "创作偏好",
        "skill" => "写作技能",
        _ => Fallback(value, "内容")
    };

    public static string GitChangeStatus(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "A" or "ADDED" => "新增",
        "M" or "MODIFIED" => "修改",
        "D" or "DELETED" => "删除",
        "R" or "RENAMED" => "重命名",
        "C" or "COPIED" => "复制",
        "?" or "UNTRACKED" => "未跟踪",
        _ => Fallback(value, "变更")
    };

    public static string NovelImportState(string? value) => value switch
    {
        NovelImportRunStates.Created => "准备导入",
        NovelImportRunStates.Parsing => "解析源文件与章节",
        NovelImportRunStates.CreatingNovel => "创建作品目录",
        NovelImportRunStates.WritingFiles => "写入章节文件",
        NovelImportRunStates.SavingMetadata => "保存作品元数据",
        NovelImportRunStates.Indexing => "建立检索索引",
        NovelImportRunStates.GitCommit => "提交初始版本",
        NovelImportRunStates.Completed => "导入完成",
        NovelImportRunStates.CompletedWithWarning => "导入完成（含提示）",
        NovelImportRunStates.CleanupPending => "待清理中断残留",
        NovelImportRunStates.CleanupCompleted => "已清理中断残留",
        NovelImportRunStates.CleanupBlocked => "残留清理受阻",
        NovelImportRunStates.Failed => "导入失败",
        NovelImportRunStates.Cancelled => "已取消导入",
        _ => Fallback(value, "处理中")
    };

    public static string NovelImportStage(string? value) => value switch
    {
        "created" => "初始化任务",
        "parse_source" or "parsing" => "解析源文件与切分章节",
        "create_novel" or "creating_novel" => "创建作品目录与元数据",
        "write_chapters" or "writing_files" => "批量写入章节文件",
        "save_metadata" or "saving_metadata" => "写入作品配置",
        "index_chapters" or "indexing" => "更新本地检索索引",
        "git_commit" => "写入 Git 初始提交",
        "completed" or "completed_with_warning" => "全部步骤已完成",
        "cleanup" or "cleanup_pending" or "cleanup_completed" or "cleanup_blocked" => "清理临时文件",
        "cancelled" => "导入已取消",
        "failed" => "导入已中止",
        _ => NovelImportState(value)
    };

    public static bool IsNovelImportTerminal(string? state) => state is
        NovelImportRunStates.Completed or
        NovelImportRunStates.CompletedWithWarning or
        NovelImportRunStates.CleanupCompleted or
        NovelImportRunStates.CleanupBlocked or
        NovelImportRunStates.Failed or
        NovelImportRunStates.Cancelled;

    public static string ImportErrorCode(string? code) => code switch
    {
        "import.decode_failed" => "文件编码无法识别，请转换为 UTF-8 后重试",
        "import.empty_source" => "源文件内容为空，无法导入",
        "import.cancelled" => "用户已取消导入",
        "import.unsupported_format" => "不支持的文件格式，仅支持 .txt / .md / .epub",
        "import.file_too_large" => "源文件体积超出上限",
        "import.io_error" => "读取源文件或写入数据目录失败",
        _ => Fallback(code, "导入过程出现异常")
    };

    private static string Fallback(string? value, string defaultLabel)
        => string.IsNullOrWhiteSpace(value) ? defaultLabel : defaultLabel;
}
