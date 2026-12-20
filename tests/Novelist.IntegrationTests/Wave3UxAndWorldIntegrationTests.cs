using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Novelist.App.Desktop;
using Novelist.App.UI.Components.Content;
using Novelist.App.UI.Components.Graphs;
using Novelist.App.UI.Components.Profile;
using Novelist.App.UI.Localization;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

/// <summary>
/// Wave 3 (W3-01 ~ W3-08) 端到端回归测试：
/// 覆盖全站中文枚举单一真值映射、UTF-16/Rune 精确行号定位、
/// 读者视角与偏好扩展搜索、布局宽度持久化、章节重命名与删除撤销（含细纲恢复）、
/// 角色/地点/弧线/时间线/读者/偏好全量 CRUD 与关系边、三分区外壳及深浅色图表重绘。
/// </summary>
[Collection("AwAUI desktop")]
public sealed class Wave3UxAndWorldIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novelist-wave3-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void NovelistDisplayLabelsCoversAllBackendConstantsInChinese()
    {
        static void AssertChineseLabel(string raw, string mapped)
        {
            Assert.False(string.IsNullOrWhiteSpace(mapped));
            Assert.NotEqual(raw, mapped);
            Assert.True(mapped.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF), $"Expected Chinese label for '{raw}', got '{mapped}'.");
        }

        foreach (var v in new[]
        {
            ReferenceMaterialTypes.Chapter, ReferenceMaterialTypes.Paragraph, ReferenceMaterialTypes.Sentence,
            ReferenceMaterialTypes.Passage, ReferenceMaterialTypes.Scene, ReferenceMaterialTypes.Beat,
            ReferenceMaterialTypes.DialogueExchange, ReferenceMaterialTypes.ActionAfterbeat,
            ReferenceMaterialTypes.ImageMotif, ReferenceMaterialTypes.Hook, ReferenceMaterialTypes.Payoff,
            ReferenceMaterialTypes.Transition,
            ReferenceMaterializationCandidateTypes.ActionReaction, ReferenceMaterializationCandidateTypes.Emotion,
            ReferenceMaterializationCandidateTypes.QualifiedSentence
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.MaterialType(v));
        }

        foreach (var v in new[]
        {
            ReferenceCorpusFeatureFamilies.Syntax, ReferenceCorpusFeatureFamilies.Rhythm,
            ReferenceCorpusFeatureFamilies.Sensory, ReferenceCorpusFeatureFamilies.Emotion,
            ReferenceCorpusFeatureFamilies.Rhetoric, ReferenceCorpusFeatureFamilies.Narrative,
            ReferenceCorpusFeatureFamilies.Pov, ReferenceCorpusFeatureFamilies.Action,
            ReferenceCorpusFeatureFamilies.Character, ReferenceCorpusFeatureFamilies.Commercial,
            ReferenceCorpusFeatureFamilies.Scene, ReferenceCorpusFeatureFamilies.Trope,
            ReferenceAdvancedMaterialFamilies.World, ReferenceAdvancedMaterialFamilies.Style,
            ReferenceAdvancedMaterialFamilies.Craft, ReferenceAdvancedMaterialFamilies.Technique,
            ReferenceAdvancedMaterialFamilies.Structure
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.FeatureFamily(v));
        }

        foreach (var v in new[]
        {
            ReferenceAdvancedMaterialLayers.Observation, ReferenceAdvancedMaterialLayers.Specimen,
            ReferenceAdvancedMaterialLayers.Strategy
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.AdvancedLayer(v));
        }

        foreach (var v in new[]
        {
            ReferenceAdvancedMaterialReviewStates.Unverified, ReferenceAdvancedMaterialReviewStates.Confirmed,
            ReferenceAdvancedMaterialReviewStates.Rejected,
            ReferenceMaterializationCandidateDecisions.Pending, ReferenceMaterializationCandidateDecisions.Accepted,
            ReferenceMaterializationCandidateDecisions.ReviewRequired
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.ReviewState(v));
        }

        foreach (var v in new[]
        {
            ReferenceAnchorBuildStates.Created, ReferenceAnchorBuildStates.Importing,
            ReferenceAnchorBuildStates.SourceImported, ReferenceAnchorBuildStates.Segmenting,
            ReferenceAnchorBuildStates.SegmentsBuilt, ReferenceAnchorBuildStates.ExtractingMaterials,
            ReferenceAnchorBuildStates.MaterialsExtracted, ReferenceAnchorBuildStates.DetectingSlots,
            ReferenceAnchorBuildStates.SlotsDetected, ReferenceAnchorBuildStates.Embedding,
            ReferenceAnchorBuildStates.Ready, ReferenceAnchorBuildStates.FailedImport,
            ReferenceAnchorBuildStates.FailedSegmenting, ReferenceAnchorBuildStates.FailedExtraction,
            ReferenceAnchorBuildStates.FailedSlotting, ReferenceAnchorBuildStates.FailedEmbedding,
            ReferenceAnchorBuildStates.Cancelled, ReferenceAnchorBuildStates.Stale
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.AnchorBuildState(v));
        }

        foreach (var v in new[]
        {
            ReferenceMaterializationRunStates.Queued, ReferenceMaterializationRunStates.Running,
            ReferenceMaterializationRunStates.Completed, ReferenceMaterializationRunStates.Failed,
            ReferenceMaterializationRunStates.Cancelled
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.MaterializationRunState(v));
        }

        foreach (var v in new[]
        {
            ReferenceMaterializationChapterStates.Pending, ReferenceMaterializationChapterStates.BuildingCandidates,
            ReferenceMaterializationChapterStates.LlmQualifying, ReferenceMaterializationChapterStates.Embedding,
            ReferenceMaterializationChapterStates.Indexing, ReferenceMaterializationChapterStates.Completed,
            ReferenceMaterializationChapterStates.Failed, ReferenceMaterializationChapterStates.Cancelled
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.MaterializationChapterState(v));
        }

        foreach (var v in new[]
        {
            ReferenceChapterSplitProfileStates.Draft, ReferenceChapterSplitProfileStates.Validated,
            ReferenceChapterSplitProfileStates.Confirmed, ReferenceChapterSplitProfileStates.Stale
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.SplitProfileState(v));
        }

        foreach (var v in ReferenceChapterSplitModes.All)
        {
            AssertChineseLabel(v, NovelistDisplayLabels.SplitMode(v));
        }

        foreach (var v in StoryArcTypes.All)
        {
            AssertChineseLabel(v, NovelistDisplayLabels.StoryArcType(v));
        }

        foreach (var v in ReaderPerspectiveTypes.All)
        {
            AssertChineseLabel(v, NovelistDisplayLabels.ReaderPerspectiveType(v));
        }

        foreach (var v in TimelineCategories.All)
        {
            AssertChineseLabel(v, NovelistDisplayLabels.TimelineCategory(v));
        }

        foreach (var v in new[]
        {
            NovelImportRunStates.Created, NovelImportRunStates.Parsing, NovelImportRunStates.CreatingNovel,
            NovelImportRunStates.WritingFiles, NovelImportRunStates.SavingMetadata, NovelImportRunStates.Indexing,
            NovelImportRunStates.GitCommit, NovelImportRunStates.Completed, NovelImportRunStates.CompletedWithWarning,
            NovelImportRunStates.CleanupPending, NovelImportRunStates.CleanupCompleted,
            NovelImportRunStates.CleanupBlocked, NovelImportRunStates.Failed, NovelImportRunStates.Cancelled
        })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.NovelImportState(v));
        }

        foreach (var v in new[] { "A", "M", "D", "R", "added", "modified", "deleted" })
        {
            AssertChineseLabel(v, NovelistDisplayLabels.GitChangeStatus(v));
        }

        Assert.True(NovelistDisplayLabels.IsNovelImportTerminal(NovelImportRunStates.Completed));
        Assert.True(NovelistDisplayLabels.IsNovelImportTerminal(NovelImportRunStates.Failed));
        Assert.False(NovelistDisplayLabels.IsNovelImportTerminal(NovelImportRunStates.WritingFiles));
    }

    [Fact]
    public void ComputeLineFromRuneOffsetHandlesBmpAndSurrogatePairEmojis()
    {
        // "🔥" 是 UTF-16 代理对（2 chars），但在 Rune 计数里仅占 1 个 Rune。
        // 第1行: "🔥第一行\n" -> 5 runes (0..4)
        // 第2行: "🚀第二行\n" -> 5 runes (5..9)
        // 第3行: "第三行命中"    -> 5 runes (10..14)
        const string text = "🔥第一行\n🚀第二行\n第三行命中";

        Assert.Equal(1, ContentPanel.ComputeLineFromRuneOffset(text, 0));
        Assert.Equal(1, ContentPanel.ComputeLineFromRuneOffset(text, 4));
        Assert.Equal(2, ContentPanel.ComputeLineFromRuneOffset(text, 5));
        Assert.Equal(2, ContentPanel.ComputeLineFromRuneOffset(text, 9));
        Assert.Equal(3, ContentPanel.ComputeLineFromRuneOffset(text, 10));
        Assert.Equal(3, ContentPanel.ComputeLineFromRuneOffset(text, 12));
    }

    [Fact]
    public async Task WorkspaceSearchIncludesReaderPerspectivesAndPreferencesAndEntityJumps()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("灰塔迷踪", "测试全局搜索与跳转", "悬疑"),
            CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "雨夜钟楼"),
            CancellationToken.None);
        await runtime.Chapters.SaveContentAsync(
            new SaveContentPayload(novel.Id, chapter.FilePath, "第一行\n第二行隐藏着青铜怀表的秘密。"),
            CancellationToken.None);

        var reader = await runtime.Planning.CreateReaderPerspectiveAsync(
            novel.Id,
            new CreateReaderPerspectivePayload(ReaderPerspectiveTypes.Suspense, "青铜怀表真实归属", 1),
            CancellationToken.None);
        var novelPref = await runtime.Preferences.CreatePreferenceAsync(
            novel.Id,
            new CreatePreferencePayload(false, "文风基调", "避免过度解释青铜怀表的机械原理"),
            CancellationToken.None);
        var globalPref = await runtime.Preferences.CreatePreferenceAsync(
            novel.Id,
            new CreatePreferencePayload(true, "全局叙事", "每章结尾保持克制留白"),
            CancellationToken.None);

        var searchRes = await runtime.Search.SearchAllAsync(
            novel.Id,
            "青铜怀表",
            CancellationToken.None);

        Assert.Contains(searchRes.Results, r => r.Type == "reader" && r.Id == reader.Id);
        Assert.Contains(searchRes.Results, r => r.Type == "preference" && r.Id == novelPref.Id);
        Assert.Contains(searchRes.Results, r => r.Type == "content" && r.FilePath == chapter.FilePath);

        var globalPrefRes = await runtime.Search.SearchAllAsync(
            novel.Id,
            "克制留白",
            CancellationToken.None);
        Assert.Contains(globalPrefRes.Results, r => r.Type == "preference" && r.Id == globalPref.Id);

        var state = HeadlessAppState.Create(runtime);
        state.ActiveNovelIdCell.Value = novel.Id;

        state.NavigateToEntity("reader", reader.Id);
        Assert.Equal("reader", state.ActivePanelCell.Value);
        Assert.NotNull(state.NavigationIntentCell.Value);
        Assert.Equal(reader.Id, state.NavigationIntentCell.Value!.EntityId);

        // 先切到细纲模式打开标签页，再验证正文搜索命中会强制切回 content 模式并写入高亮
        await state.OpenFileTabAsync(chapter.FilePath, "第1章 雨夜钟楼", initialViewMode: "outline");
        Assert.True(
            state.EditorTabsCell.Value.Count > 0,
            $"Tabs empty! novelId={novel.Id}, activeNovel={state.ActiveNovelIdCell.Value}, filePath='{chapter.FilePath}'");
        Assert.Equal("outline", state.EditorTabsCell.Value[0].ViewMode);

        await state.NavigateToChapterMatchAsync(chapter.FilePath, "第1章 雨夜钟楼", 5, 4);
        Assert.Equal("chapters", state.ActivePanelCell.Value);
        Assert.Equal("content", state.EditorTabsCell.Value[0].ViewMode);
        Assert.NotNull(state.PendingHighlightCell.Value);
        Assert.Equal(chapter.FilePath, state.PendingHighlightCell.Value!.Path);
        Assert.Equal(5, state.PendingHighlightCell.Value!.MatchPos);
    }

    [Fact]
    public async Task LayoutWidthsPersistAndChapterDeleteUndoRestoresContentAndOutline()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("回声书局", "测试布局与章节撤销", "都市"),
            CancellationToken.None);
        var chapter = await runtime.Chapters.CreateChapterAsync(
            new CreateChapterPayload(novel.Id, "旧名初稿"),
            CancellationToken.None);

        // 1. 布局宽度持久化（含越界钳位）
        var state = HeadlessAppState.Create(runtime);
        await state.SaveLayoutWidthsAsync(310, 460);
        Assert.Equal(310, state.SidebarWidthCell.Value);
        Assert.Equal(460, state.ChatPanelWidthCell.Value);

        var savedLayout = await runtime.Phase15Settings.GetLayoutSettingsAsync(CancellationToken.None);
        Assert.Equal(310, savedLayout.SidebarWidth);
        Assert.Equal(460, savedLayout.ChatPanelWidth);

        // 2. 章节重命名
        await runtime.Chapters.UpdateChapterTitleAsync(
            novel.Id,
            chapter.ChapterNumber,
            "新名终稿",
            CancellationToken.None);
        var renamed = Assert.Single(await runtime.Chapters.GetChaptersAsync(novel.Id, CancellationToken.None));
        Assert.Equal("新名终稿", renamed.Title);

        // 3. 写入正文与独立细纲，删除后通过 UndoDeletedChapterCell + RestoreDeletedChapterAsync 完整恢复
        const string bodyText = "# 第一章 新名终稿\n\n夜色沉入书架之间。";
        const string outlineText = "## 本章细纲\n- 节拍1：发现旧手稿";
        await runtime.Chapters.SaveContentAsync(new SaveContentPayload(novel.Id, renamed.FilePath, bodyText), CancellationToken.None);
        var outlinePath = $"outlines/{renamed.ChapterNumber:D3}.md";
        await runtime.Chapters.SaveContentAsync(new SaveContentPayload(novel.Id, outlinePath, outlineText), CancellationToken.None);

        state.ActiveNovelIdCell.Value = novel.Id;
        state.UndoDeletedChapterCell.Value = new DeletedChapterSnapshot(novel.Id, renamed.ChapterNumber, renamed.Title, bodyText, outlineText);
        await runtime.Chapters.DeleteChapterAsync(new DeleteChapterPayload(novel.Id, renamed.ChapterNumber), CancellationToken.None);
        Assert.Empty(await runtime.Chapters.GetChaptersAsync(novel.Id, CancellationToken.None));

        await state.RestoreDeletedChapterAsync();
        Assert.Null(state.UndoDeletedChapterCell.Value);

        var restoredChapters = await runtime.Chapters.GetChaptersAsync(novel.Id, CancellationToken.None);
        var restored = Assert.Single(restoredChapters);
        Assert.Equal("新名终稿", restored.Title);

        var restoredBody = await runtime.Chapters.GetContentAsync(novel.Id, restored.FilePath, CancellationToken.None);
        Assert.Equal(bodyText, restoredBody);

        var restoredOutline = await runtime.Chapters.GetContentAsync(novel.Id, $"outlines/{restored.ChapterNumber:D3}.md", CancellationToken.None);
        Assert.Equal(outlineText, restoredOutline);
    }

    [Fact]
    public async Task WorldAndPlanningFullCrudWithCharacterAndLocationRelationsWorks()
    {
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("星港编年史", "全量设定 CRUD 测试", "科幻"),
            CancellationToken.None);

        // 角色 + 性格 + 关系边 CRUD
        var c1 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("沈渊", "领航员", "沉静果断", "星图推演"), CancellationToken.None);
        var c2 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("白露", "机械师", "热忱直爽", "引擎抢修"), CancellationToken.None);
        await runtime.World.UpdateCharacterAsync(
            novel.Id, c1.Id, new UpdateCharacterPayload("沈渊", "首席领航员", "冷静克制", "深空导航"), CancellationToken.None);
        var chars = await runtime.World.GetCharactersAsync(novel.Id, CancellationToken.None);
        Assert.Equal("冷静克制", chars.Single(c => c.Id == c1.Id).Personality);

        var rel = await runtime.World.UpdateCharacterRelationshipAsync(
            novel.Id, new UpdateCharacterRelationshipPayload(0, c1.Id, c2.Id, "搭档", "共事五年", null), CancellationToken.None);
        Assert.Equal("搭档", rel.RelationDescribe);
        await runtime.World.DeleteCharacterRelationAsync(novel.Id, rel.Id, CancellationToken.None);
        Assert.Empty(await runtime.World.GetCharacterRelationsAsync(novel.Id, CancellationToken.None));

        // 地点 + 父级地点 + 空间关系边 CRUD
        var parentLoc = await runtime.World.CreateLocationAsync(
            novel.Id, new CreateLocationPayload("星港主城", "城市", "近地轨道枢纽", null, null, null), CancellationToken.None);
        var childLoc = await runtime.World.CreateLocationAsync(
            novel.Id, new CreateLocationPayload("七号船坞", "船坞", "维修区", null, parentLoc.Id, null), CancellationToken.None);
        Assert.Equal(parentLoc.Id, childLoc.ParentLocationId);

        var locRel = await runtime.World.CreateLocationRelationAsync(
            novel.Id, new CreateLocationRelationPayload(parentLoc.Id, childLoc.Id, "直通电梯", "步行五分钟"), CancellationToken.None);
        var updatedLocRel = await runtime.World.UpdateLocationRelationAsync(
            novel.Id, locRel.Id, new UpdateLocationRelationPayload("磁浮通道", "两分钟直达"), CancellationToken.None);
        Assert.Equal("磁浮通道", updatedLocRel.RelationType);
        await runtime.World.DeleteLocationRelationAsync(novel.Id, locRel.Id, CancellationToken.None);
        Assert.Empty(await runtime.World.GetLocationRelationsAsync(novel.Id, CancellationToken.None));

        // 弧线 + 节点编辑与完成切换
        var arc = await runtime.Planning.CreateStoryArcAsync(
            novel.Id, new CreateStoryArcPayload("逃离轨道环", StoryArcTypes.Main, "突破封锁", 4), CancellationToken.None);
        await runtime.Planning.UpdateStoryArcAsync(
            novel.Id, arc.Id, new UpdateStoryArcPayload("逃离轨道环", "成功突破", StoryArcTypes.Main, 5, "completed"), CancellationToken.None);
        var arcs = await runtime.Planning.GetStoryArcsAsync(novel.Id, CancellationToken.None);
        Assert.Equal("completed", arcs.Single(a => a.Id == arc.Id).Status);

        var node = await runtime.Planning.CreateArcNodeAsync(
            novel.Id, new CreateArcNodePayload(arc.Id, "启动备用引擎", "暗中接通线路", 3), CancellationToken.None);
        await runtime.Planning.UpdateArcNodeAsync(
            novel.Id, node.Id, new UpdateArcNodePayload("启动备用引擎", "已完成点火", 3, 3, "completed"), CancellationToken.None);
        var nodes = await runtime.Planning.GetArcNodesAsync(novel.Id, 0, 9999, CancellationToken.None);
        Assert.Equal("completed", nodes.Single(n => n.Id == node.Id).Status);

        // 时间线（真实分类 + 状态流转）
        var tl = await runtime.Planning.CreateTimelineEntryAsync(
            novel.Id, new CreateTimelineEntryPayload(TimelineCategories.Foreshadowing, "暗码信标", "关键线索", null, 2), CancellationToken.None);
        await runtime.Planning.UpdateTimelineEntryAsync(
            novel.Id, tl.Id, new UpdateTimelineEntryPayload("暗码信标已触发", "已回收", null, 5, null, "resolved"), CancellationToken.None);
        var tls = await runtime.Planning.GetTimelineEntriesAsync(novel.Id, 0, 9999, CancellationToken.None);
        Assert.Equal("resolved", tls.Single(t => t.Id == tl.Id).Status);

        // 读者视角编辑与揭晓
        var rp = await runtime.Planning.CreateReaderPerspectiveAsync(
            novel.Id, new CreateReaderPerspectivePayload(ReaderPerspectiveTypes.Suspense, "谁关闭了信标", 1), CancellationToken.None);
        await runtime.Planning.UpdateReaderPerspectiveAsync(
            novel.Id, rp.Id, new UpdateReaderPerspectivePayload(ReaderPerspectiveTypes.Known, "已揭晓为沈渊", 1, null, 6), CancellationToken.None);
        var rps = await runtime.Planning.GetReaderPerspectivesAsync(novel.Id, CancellationToken.None);
        Assert.Equal(6, rps.Single(r => r.Id == rp.Id).RevealedChapter);

        // 偏好编辑
        var pref = await runtime.Preferences.CreatePreferenceAsync(
            novel.Id, new CreatePreferencePayload(false, "节奏", "前快后稳"), CancellationToken.None);
        var updatedPref = await runtime.Preferences.UpdatePreferenceAsync(
            pref.Id, new UpdatePreferencePayload("节奏", "全程紧凑", false), CancellationToken.None);
        Assert.Equal("全程紧凑", updatedPref.Content);
    }

    [Fact]
    public async Task HeadlessThreeZoneWorkspaceConfirmDialogAndDarkThemeGraphRepaint()
    {
        NovelistAwApplication.EnsureLibrariesRegistered();
        var options = CreateOptions();
        await using var runtime = DesktopAppRuntime.Create(options);
        await runtime.Initialization.InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);

        var novel = await runtime.Novels.CreateNovelAsync(
            new CreateNovelPayload("雾港夜话", "Wave 3 无头渲染验收", "悬疑"),
            CancellationToken.None);
        var c1 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("林岚", "档案员", "冷静", "观察"), CancellationToken.None);
        var c2 = await runtime.World.CreateCharacterAsync(
            novel.Id, new CreateCharacterPayload("周叙", "技师", "直爽", "修理"), CancellationToken.None);
        await runtime.World.UpdateCharacterRelationshipAsync(
            novel.Id, new UpdateCharacterRelationshipPayload(0, c1.Id, c2.Id, "生死搭档", "共查迷案", null), CancellationToken.None);
        await runtime.Planning.CreateStoryArcAsync(
            novel.Id, new CreateStoryArcPayload("雾港主线", StoryArcTypes.Main, "核心调查", 5), CancellationToken.None);

        var novels = await runtime.Novels.GetNovelsAsync(CancellationToken.None);
        var state = HeadlessAppState.Create(runtime);
        state.NovelsCell.Value = novels;
        state.ActiveNovelIdCell.Value = novel.Id;
        state.ViewModeCell.Value = RootViewMode.Workspace;

        using var builder = CreateHeadlessBuilder(1366, 860);
        var root = Context.Provide(runtime, Context.Provide(state, new WorkspaceView()));
        using var host = builder.CreateHost(root);
        ArcTheme.Attach(host.Root);
        NovelistTheme.Apply(host.Root, isDark: false);

        // 1. 三分区与全工作区面板遍历（无异常 + 均非纯色空画布）
        foreach (var panel in new[]
        {
            "novels", "reference", "chapters", "characters", "locations",
            "arcs", "timeline", "reader", "preferences", "search", "git", "profile"
        })
        {
            state.ActivePanelCell.Value = panel;
            host.RunFrame();
            using var snap = host.CaptureSnapshot(1.0f);
            Assert.NotNull(snap);
            Assert.True(HasNonUniformPixels(snap), $"Panel '{panel}' rendered blank.");
        }

        // 2. ConfirmDialog 弹窗渲染变化验证
        state.ActivePanelCell.Value = "chapters";
        host.RunFrame();
        using var beforeConfirm = host.CaptureSnapshot(1.0f);
        var beforeConfirmHash = ComputeChecksum(beforeConfirm!);

        state.RequestConfirm("删除章节", "确定要删除第 1 章吗？", () => Task.CompletedTask, confirmLabel: "删除", isDestructive: true);
        host.RunFrame();
        using var duringConfirm = host.CaptureSnapshot(1.0f);
        Assert.NotEqual(beforeConfirmHash, ComputeChecksum(duringConfirm!));
        state.ConfirmRequestCell.Value = null;
        host.RunFrame();

        // 3. 角色关系图（含边标签）、弧线泳道图、热力图深浅色主题切换重绘验证
        static void AssertDarkThemeRepaints(UIHost h, AppState s, string panelName)
        {
            s.ActivePanelCell.Value = panelName;
            s.IsDarkCell.Value = false;
            NovelistTheme.Apply(h.Root, isDark: false);
            h.RunFrame();
            using var light = h.CaptureSnapshot(1.0f);
            var lightHash = ComputeChecksum(light!);

            s.IsDarkCell.Value = true;
            NovelistTheme.Apply(h.Root, isDark: true);
            h.RunFrame();
            using var dark = h.CaptureSnapshot(1.0f);
            var darkHash = ComputeChecksum(dark!);

            Assert.NotEqual(lightHash, darkHash);
        }

        AssertDarkThemeRepaints(host, state, "characters");
        AssertDarkThemeRepaints(host, state, "arcs");
        AssertDarkThemeRepaints(host, state, "profile");
    }

    private AppInitializationOptions CreateOptions()
    {
        Directory.CreateDirectory(_root);
        return new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(_root, "config"),
            DefaultDataDirectory = Path.Combine(_root, "data"),
            EnableLegacyMigration = false
        };
    }

    private static AwAppBuilder CreateHeadlessBuilder(int width, int height)
    {
        var platform = new HeadlessPlatform();
        return AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseWindowOptions(new WindowOptions
            {
                Title = "Novelist Wave 3 Headless Test",
                Size = new Size(width, height)
            });
    }

    private static bool HasNonUniformPixels(AwAUI.Graphics.Bitmap bitmap)
    {
        var pixels = bitmap.ToRgbaUnpremultiplied();
        if (pixels.Length < 16)
        {
            return false;
        }

        var r0 = pixels[0];
        var g0 = pixels[1];
        var b0 = pixels[2];
        var a0 = pixels[3];
        for (var i = 4; i + 3 < pixels.Length; i += 64)
        {
            if (pixels[i] != r0 || pixels[i + 1] != g0 || pixels[i + 2] != b0 || pixels[i + 3] != a0)
            {
                return true;
            }
        }

        return false;
    }

    private static ulong ComputeChecksum(AwAUI.Graphics.Bitmap bitmap)
    {
        var pixels = bitmap.ToRgbaUnpremultiplied();
        ulong hash = 14695981039346656037UL;
        for (var i = 0; i < pixels.Length; i += 97)
        {
            hash ^= pixels[i];
            hash *= 1099511628211UL;
        }

        return hash;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 忽略临时目录清理竞争。
        }
    }
}
