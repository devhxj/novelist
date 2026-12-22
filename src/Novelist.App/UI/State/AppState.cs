using System.Text.Json;
using AwAUI.Shadcn;
using AwAUI.UI;
using Novelist.App.Desktop;
using Novelist.App.UI.Theme;
using Novelist.Contracts.App;

namespace Novelist.App.UI.State;

public enum RootViewMode
{
    Loading,
    Init,
    Workspace,
    Error
}

public sealed record StartupErrorInfo(string Title, string Message, string? Detail);

public sealed record EditorTabState(
    string Id,
    string Kind, // "file" | "diff"
    string Path,
    string Title,
    string Content,
    bool IsDirty,
    string? SavedHash = null,
    string ViewMode = "content", // "content" | "source" | "outline" | "preview" | "edit"
    bool ReadOnly = false,
    string? OutlineContent = null,
    string? OutlineSavedHash = null,
    bool IsOutlineDirty = false,
    string? DiffOriginal = null,
    string? DiffModified = null,
    string? DiffToolId = null,
    string? DiffReason = null,
    string? ConflictIncoming = null,
    string? OutlineConflict = null,
    Guid? DiffApprovalId = null,
    string? SaveError = null,
    string? OutlineSaveError = null)
{
    internal string? OutlinePath => Path.StartsWith("chapters/", StringComparison.Ordinal) &&
        int.TryParse(System.IO.Path.GetFileNameWithoutExtension(Path), out var number) && number > 0
        ? $"outlines/{number:D3}.md" : null;
    internal string? CurrentConflict => ViewMode == "outline" ? OutlineConflict : ConflictIncoming;
    internal string? CurrentError => ViewMode == "outline" ? OutlineSaveError : SaveError;
}

public sealed record PendingSearchHighlight(string Path, int MatchPos, int MatchLen);

public sealed record EntityNavigationIntent(string Panel, long EntityId, string Query = "");

public sealed record ConfirmDialogRequest(
    string Title,
    string Message,
    Func<Task> OnConfirm,
    string ConfirmLabel = "确认删除",
    string CancelLabel = "取消",
    bool IsDestructive = true);

public sealed record DeletedChapterSnapshot(
    long NovelId,
    int ChapterNumber,
    string Title,
    string Content,
    string OutlineContent);

/// <summary>
/// 兼具 AwAUI <see cref="State{T}"/> 细粒度渲染追踪与显式事件订阅的信号单元，
/// 彻底替代依赖父组件重渲染才能触发的 <c>AdoptProps</c> 反模式。
/// </summary>
public sealed class AppSignal<T>(T initial)
{
    private readonly State<T> _cell = new(initial);

    public event Action<T>? Changed;

    public T Value
    {
        get => _cell.Value;
        set
        {
            if (EqualityComparer<T>.Default.Equals(_cell.Peek(), value))
            {
                return;
            }

            _cell.Value = value;
            Changed?.Invoke(value);
        }
    }

    public T Peek() => _cell.Peek();

    public IDisposable Subscribe(Action<T> listener, bool fireImmediately = false)
    {
        ArgumentNullException.ThrowIfNull(listener);
        Changed += listener;
        if (fireImmediately)
        {
            listener(_cell.Peek());
        }

        return new Subscription(this, listener);
    }

    private sealed class Subscription(AppSignal<T> owner, Action<T> listener) : IDisposable
    {
        private Action<T>? _listener = listener;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _listener, null);
            if (current is not null)
            {
                owner.Changed -= current;
            }
        }
    }
}

/// <summary>
/// Novelist 根应用状态（基于 AwAUI 细粒度 <see cref="AppSignal{T}"/> 响应式单元）。
/// </summary>
public sealed partial class AppState
{
    private readonly DesktopAppRuntime _runtime;
    private readonly IDisposable _corpusProgressSub;
    private Window? _window;
    private UIHost? _host;

    public AppState(DesktopAppRuntime runtime, string? localSettingsDirectory = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        Models = new ModelSelection(this);
        ThemePrefPath = Path.Combine(
            localSettingsDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novelist"),
            "ui-theme.json");
        LoadTheme();
        ActiveTabIdCell.Changed += id =>
        {
            FocusModeCell.Value = false;
            if (id is null) SidebarHiddenCell.Value = false;
        };
        ActivePanelCell.Changed += panel =>
        {
            FocusModeCell.Value = false;
            if (panel == "chapters" && ActiveTabIdCell.Peek() is null) SidebarHiddenCell.Value = false;
        };
        _corpusProgressSub = _runtime.Events.Subscribe("corpus:materialization_progress", HandleCorpusProgressEvent);
    }

    private void HandleCorpusProgressEvent(object? payload)
    {
        if (payload is not ReferenceMaterializationProgressEventPayload ev)
        {
            return;
        }

        PostUi(() =>
        {
            MaterializationActiveCountCell.Value = Math.Max(0, ev.ActiveJobCount);
            if (ev.Stage is "l1_promoted" or "l1_promoted_l2_queued" or "l2_feature_completed" or "l2_completed" ||
                ev.Status == ReferenceMaterializationRunStates.Completed)
            {
                BumpReferenceRefresh();
            }
        });
    }

    public DesktopAppRuntime Runtime => _runtime;
    public ToastStore Toasts { get; } = new();

    public AppSignal<RootViewMode> ViewModeCell { get; } = new(RootViewMode.Loading);
    public AppSignal<StartupErrorInfo?> StartupErrorCell { get; } = new((StartupErrorInfo?)null);
    private ThemePreference _theme = new(false);
    internal AppSignal<Palette> PaletteCell { get; } = new(NovelistTheme.Find(null, false));
    public AppSignal<bool> IsDarkCell { get; } = new(false);
    public AppSignal<bool> IsMaximizedCell { get; } = new(false);
    public AppSignal<bool> FromInitCell { get; } = new(false);
    public AppSignal<NovelImportReconciliationResultPayload?> StartupRecoveryCell { get; } = new((NovelImportReconciliationResultPayload?)null);

    public AppSignal<IReadOnlyList<NovelPayload>> NovelsCell { get; } = new(Array.Empty<NovelPayload>());
    public AppSignal<long> ActiveNovelIdCell { get; } = new(0L);
    public AppSignal<string> ActivePanelCell { get; } = new("novels");
    public AppSignal<string?> SidebarPanelCell { get; } = new((string?)null);
    public AppSignal<int> SidebarWidthCell { get; } = new(248);
    public AppSignal<int> ChatPanelWidthCell { get; } = new(380);

    public AppSignal<bool> FocusModeCell { get; } = new(false);
    public AppSignal<bool> SidebarHiddenCell { get; } = new(false);
    public AppSignal<bool> ChatHiddenCell { get; } = new(false);
    public AppSignal<int> TextSizeCell { get; } = new(20);

    public void SetTextSize(int size)
    {
        TextSizeCell.Value = Math.Clamp(size, 14, 30);
        _theme = _theme with { TextSize = TextSizeCell.Value };
        SaveTheme();
    }

    // 审批需要作者立即处理，收起面板时也要能看到请求。
    public void RevealAssistant()
    {
        FocusModeCell.Value = false;
        ChatHiddenCell.Value = false;
    }

    // 编辑器多标签与状态栏同步
    public AppSignal<IReadOnlyList<EditorTabState>> EditorTabsCell { get; } = new(Array.Empty<EditorTabState>());
    public AppSignal<string?> ActiveTabIdCell { get; } = new((string?)null);
    public AppSignal<string> ActiveContentCell { get; } = new(string.Empty);
    public AppSignal<bool> IsDirtyCell { get; } = new(false);
    public AppSignal<PendingSearchHighlight?> PendingHighlightCell { get; } = new((PendingSearchHighlight?)null);
    public AppSignal<int> ChapterListRefreshVersionCell { get; } = new(0);
    public AppSignal<int> LlmModelsVersionCell { get; } = new(0);
    internal ModelSelection Models { get; }
    public AppSignal<int> PlanVersionCell { get; } = new(0);

    public event Action<Guid, bool>? ToolApprovalResolved;

    // 实体聚焦导航（全局搜索跳转）
    public AppSignal<EntityNavigationIntent?> NavigationIntentCell { get; } = new((EntityNavigationIntent?)null);
    public AppSignal<long> CharacterFocusIdCell { get; } = new(0L);
    public AppSignal<long> LocationFocusIdCell { get; } = new(0L);
    public AppSignal<long> TimelineFocusIdCell { get; } = new(0L);
    public AppSignal<long> ArcFocusIdCell { get; } = new(0L);
    public AppSignal<long> ReaderFocusIdCell { get; } = new(0L);
    public AppSignal<long> PreferenceFocusIdCell { get; } = new(0L);

    // 语料库联动状态
    public AppSignal<IReadOnlyList<ReferenceAnchorPayload>> ReferenceAnchorsCell { get; } = new(Array.Empty<ReferenceAnchorPayload>());
    public AppSignal<long?> ActiveReferenceAnchorIdCell { get; } = new((long?)null);
    public AppSignal<int> ReferenceRefreshKeyCell { get; } = new(0);
    public AppSignal<int> MaterializationActiveCountCell { get; } = new(0);

    // 弹窗开关
    public AppSignal<bool> ShowSettingsCell { get; } = new(false);
    internal AppSignal<string> SettingsTabCell { get; } = new("general");
    public AppSignal<bool> ShowHelpCell { get; } = new(false);
    public AppSignal<bool> ShowCreateNovelCell { get; } = new(false);
    public AppSignal<NovelPayload?> EditingNovelCell { get; } = new((NovelPayload?)null);
    public AppSignal<NovelPayload?> DeletingNovelCell { get; } = new((NovelPayload?)null);
    public AppSignal<long?> ExportNovelIdCell { get; } = new((long?)null);
    public AppSignal<UpdateCheckResultPayload?> UpdateResultCell { get; } = new((UpdateCheckResultPayload?)null);
    public AppSignal<bool> ShowUpdateDialogCell { get; } = new(false);
    public AppSignal<string> UpdateDismissedVersionCell { get; } = new(string.Empty);
    public AppSignal<NovelImportRunPayload?> ActiveImportRunCell { get; } = new((NovelImportRunPayload?)null);
    public AppSignal<bool> ShowImportDialogCell { get; } = new(false);
    public AppSignal<ConfirmDialogRequest?> ConfirmRequestCell { get; } = new((ConfirmDialogRequest?)null);
    public AppSignal<DeletedChapterSnapshot?> UndoDeletedChapterCell { get; } = new((DeletedChapterSnapshot?)null);
    public AppSignal<int> BookshelfRefreshVersionCell { get; } = new(0);

    // 全局快捷键版本信号
    public AppSignal<int> SaveShortcutCounterCell { get; } = new(0);
    public AppSignal<int> TogglePreviewShortcutCounterCell { get; } = new(0);

    public bool IsDark => IsDarkCell.Value;
    public Window? MainWindow => _window;
    public UIHost? Host => _host;

    public NovelPayload? ActiveNovel => NovelsCell.Value.FirstOrDefault(n => n.Id == ActiveNovelIdCell.Value);

    public EditorTabState? ActiveTab => EditorTabsCell.Value.FirstOrDefault(t => t.Id == ActiveTabIdCell.Value);

    public int? ActiveChapterNumber
    {
        get
        {
            var tab = ActiveTab;
            if (tab is null || tab.Kind != "file" || !tab.Path.StartsWith("chapters/", StringComparison.Ordinal))
            {
                return null;
            }

            var raw = tab.Path["chapters/".Length..];
            if (raw.EndsWith(".md", StringComparison.Ordinal))
            {
                raw = raw[..^3];
            }

            return int.TryParse(raw, out var n) ? n : null;
        }
    }

    public void AttachHost(Window window, UIHost host)
    {
        _window = window;
        _host = host;
        IsMaximizedCell.Value = window.IsMaximized;
        window.StateChanged += _ => PostUi(() => IsMaximizedCell.Value = window.IsMaximized);
        NovelistTheme.Apply(host.Root, PaletteCell.Value);
    }

    public void PostUi(Action action)
    {
        var dispatcher = _host?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    // 明暗各记住一套配色，标题栏切换时恢复上次选择。
    public void SetDark(bool isDark) =>
        SetTheme(NovelistTheme.Find(isDark ? _theme.DarkId : _theme.LightId, isDark));

    internal void SetTheme(Palette palette)
    {
        _theme = palette.Dark
            ? _theme with { Dark = true, DarkId = palette.Id }
            : _theme with { Dark = false, LightId = palette.Id };
        IsDarkCell.Value = palette.Dark;
        PaletteCell.Value = palette;
        NovelistTheme.Apply(_host?.Root, palette);
        SaveTheme();
    }

    public void ToggleTheme() => SetDark(!IsDarkCell.Value);

    public void MinimizeWindow() => _window?.Minimize();
    public void ToggleMaximizeWindow() => _window?.ToggleMaximize();
    public void BeginDragMoveWindow() => _window?.BeginDragMove();
    public void CloseWindow() => _window?.Close();

    public async Task CopyToClipboardAsync(string text)
    {
        var clipboard = _host?.Window?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    public void OpenExternalUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                _ = _runtime.ExternalUrlOpener.OpenAsync(uri, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            Toasts.Error("无法打开链接", ex.Message);
        }
    }

    public Task CheckStartupAsync() => CheckStartupAsync(Task.Run(() => WorkspaceSnapshot.LoadAsync(_runtime)));

    internal async Task CheckStartupAsync(Task<WorkspaceSnapshot?> startup, CancellationToken cancellationToken = default)
    {
        PostUi(() =>
        {
            StartupErrorCell.Value = null;
            ViewModeCell.Value = RootViewMode.Loading;
        });

        try
        {
            var snapshot = await startup.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot is null)
            {
                PostUi(() =>
                {
                    StartupRecoveryCell.Value = null;
                    ViewModeCell.Value = RootViewMode.Init;
                });
                return;
            }

            EnterWorkspace(snapshot, fromInit: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 关闭窗口时不再刷新已卸载的视图。
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Workspace startup check failed.", ex);
            PostUi(() =>
            {
                StartupErrorCell.Value = new StartupErrorInfo(
                    "启动检查失败",
                    "Novelist 无法读取当前初始化状态。请重试，若仍失败请检查本地数据目录。",
                    ex.Message);
                ViewModeCell.Value = RootViewMode.Error;
            });
        }
    }

    public async Task EnterWorkspaceAsync(bool fromInit)
    {
        var snapshot = await WorkspaceSnapshot.LoadAsync(_runtime) ?? throw new Novelist.Core.App.AppNotInitializedException();
        EnterWorkspace(snapshot, fromInit);
    }

    private void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        StartupRecoveryCell.Value = snapshot.Recovery;
        SidebarWidthCell.Value = Math.Clamp(snapshot.Settings.SidebarWidth, 180, 460);
        ChatPanelWidthCell.Value = Math.Clamp(snapshot.Settings.ChatPanelWidth, 280, 680);
        NovelsCell.Value = snapshot.Novels;
        ActiveNovelIdCell.Value = snapshot.ActiveNovelId;
        ActivePanelCell.Value = snapshot.ActiveNovelId > 0 ? "chapters" : "novels";
    }

    private void EnterWorkspace(WorkspaceSnapshot snapshot, bool fromInit)
    {
        PostUi(() =>
        {
            ApplyWorkspace(snapshot);
            FromInitCell.Value = fromInit;
            if (fromInit)
            {
                ShowHelpCell.Value = true;
            }

            ViewModeCell.Value = RootViewMode.Workspace;
        });

        if (snapshot.Settings.UpdateCheckEnabled && !string.IsNullOrWhiteSpace(snapshot.Settings.UpdateCheckEndpointUrl))
        {
            _ = CheckAutoUpdateAsync();
        }
    }

    public async Task ReloadAfterDataDirMigrationAsync()
    {
        var snapshot = await WorkspaceSnapshot.LoadAsync(_runtime) ?? throw new Novelist.Core.App.AppNotInitializedException();

        await OnUiAsync(() =>
        {
            ResetBook();
            ApplyWorkspace(snapshot);

            ChapterListRefreshVersionCell.Value++;
            LlmModelsVersionCell.Value++;
            ReferenceRefreshKeyCell.Value++;
            PlanVersionCell.Value++;
            BookshelfRefreshVersionCell.Value++;
        });

        await _runtime.StartAsync(CancellationToken.None);
    }

    // 标签 ID 和实体 ID 只在一本书内唯一。先清理旧书，再通知订阅者切换作品。
    private void ResetBook()
    {
        EditorTabsCell.Value = [];
        ActiveTabIdCell.Value = null;
        ActiveContentCell.Value = string.Empty;
        IsDirtyCell.Value = false;
        FocusModeCell.Value = false;
        SidebarHiddenCell.Value = false;
        SidebarPanelCell.Value = null;
        UndoDeletedChapterCell.Value = null;
        PendingHighlightCell.Value = null;
        NavigationIntentCell.Value = null;
        CharacterFocusIdCell.Value = LocationFocusIdCell.Value = TimelineFocusIdCell.Value = 0;
        ArcFocusIdCell.Value = ReaderFocusIdCell.Value = PreferenceFocusIdCell.Value = 0;
        ReferenceAnchorsCell.Value = [];
        ActiveReferenceAnchorIdCell.Value = null;
        ChatDraftCell.Value = "";
    }

    internal AppSignal<string> ChatDraftCell { get; } = new("");
    private readonly SemaphoreSlim _novelChange = new(1, 1);

    public async Task ReloadNovelsAsync()
    {
        await _novelChange.WaitAsync();
        try
        {
            var novels = await _runtime.Novels.GetNovelsAsync(CancellationToken.None);
            var currentId = ActiveNovelIdCell.Peek();
            var nextId = novels.Any(n => n.Id == currentId) ? currentId : novels.FirstOrDefault()?.Id ?? 0;
            await OnUiAsync(() =>
            {
                NovelsCell.Value = novels;
                if (nextId == currentId && nextId != 0) return;
                ResetBook();
                ActiveNovelIdCell.Value = nextId;
                ActivePanelCell.Value = nextId == 0 ? "novels" : "chapters";
            });
            if (nextId > 0 && nextId != currentId)
                await _runtime.Novels.SetActiveNovelAsync(nextId, CancellationToken.None);
        }
        finally
        {
            _novelChange.Release();
        }
    }

    public async Task SelectNovelAsync(long novelId)
    {
        await _novelChange.WaitAsync();
        try
        {
            var switching = ActiveNovelIdCell.Peek() != novelId;
            if (switching && !await FlushDraftsAsync()) return;
            var interrupted = false;
            await _runtime.Novels.SetActiveNovelAsync(novelId, CancellationToken.None);
            await OnUiAsync(() =>
            {
                if (switching)
                {
                    if (HasDrafts)
                    {
                        interrupted = true;
                        Toasts.Warning("保存期间又有输入，请稍后重试。");
                        return;
                    }
                    ResetBook();
                    ActiveNovelIdCell.Value = novelId;
                }
                ActivePanelCell.Value = "chapters";
                SidebarPanelCell.Value = null;
            });
            if (interrupted && ActiveNovelIdCell.Peek() > 0)
                await _runtime.Novels.SetActiveNovelAsync(ActiveNovelIdCell.Peek(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            PostUi(() => Toasts.Error("打开作品失败", ex.Message));
        }
        finally
        {
            _novelChange.Release();
        }
    }

    public async Task OpenFileTabAsync(string path, string? title = null, bool? readOnly = null, string? initialViewMode = null)
    {
        var novelId = ActiveNovelIdCell.Value;
        if (novelId <= 0 || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var existing = EditorTabsCell.Value.FirstOrDefault(t => t.Kind == "file" && t.Path == path);
        if (existing is not null)
        {
            await OnUiAsync(() =>
            {
                if (ActiveNovelIdCell.Peek() != novelId ||
                    EditorTabsCell.Peek().FirstOrDefault(t => t.Id == existing.Id) is not { } current) return;
                if (!string.IsNullOrWhiteSpace(initialViewMode))
                    UpdateTab(current.Id, t => t with { ViewMode = initialViewMode });
                ActiveTabIdCell.Value = current.Id;
                ActiveContentCell.Value = current.Content;
                IsDirtyCell.Value = current.IsDirty;
                if (ActivePanelCell.Value != "skills") ActivePanelCell.Value = "chapters";
            });
            if (initialViewMode == "outline") await LoadOutlineAsync(novelId, existing);
            return;
        }

        var isReadOnly = readOnly ?? SkillPathConventions.IsReadOnly(path);
        var isSkill = SkillPathConventions.IsSkillPath(path);
        var mode = initialViewMode ?? (isReadOnly || isSkill ? "preview" : "content");
        var displayTitle = string.IsNullOrWhiteSpace(title) ? DeriveTitleFromPath(path) : title;

        string content;
        try
        {
            content = await _runtime.Chapters.GetContentAsync(novelId, path, CancellationToken.None) ?? string.Empty;
        }
        catch (Exception ex)
        {
            Novelist.Core.Diagnostics.AppLog.Warning($"OpenFileTabAsync failed for {path}: {ex}", ex);
            Toasts.Error("打开文件失败", ex.Message);
            return;
        }

        var tab = new EditorTabState(
            Id: "file:" + path,
            Kind: "file",
            Path: path,
            Title: displayTitle,
            Content: content,
            IsDirty: false,
            SavedHash: Novelist.Core.App.ChapterContentBaselineHash.Compute(content),
            ViewMode: mode,
            ReadOnly: isReadOnly);

        await OnUiAsync(() =>
        {
            if (ActiveNovelIdCell.Peek() != novelId) return;
            var next = EditorTabsCell.Value.ToList();
            var current = next.FirstOrDefault(t => t.Id == tab.Id);
            if (current is null)
            {
                next.Add(tab);
                EditorTabsCell.Value = next;
            }
            ActiveTabIdCell.Value = tab.Id;
            ActiveContentCell.Value = current?.Content ?? content;
            IsDirtyCell.Value = current?.IsDirty ?? false;
            if (ActivePanelCell.Value != "chapters" && ActivePanelCell.Value != "skills")
            {
                ActivePanelCell.Value = "chapters";
            }
        });
        if (mode == "outline") await LoadOutlineAsync(novelId, tab);
    }

    public void OpenDiffTab(string path, string title, string original, string modified, string toolId, string reason, Guid? approvalId = null)
    {
        PostUi(() =>
        {
            var id = "diff:" + (approvalId?.ToString() ?? toolId);
            var existing = EditorTabsCell.Value.FirstOrDefault(t => t.Id == id);
            if (existing is not null)
            {
                ActiveTabIdCell.Value = existing.Id;
                ActivePanelCell.Value = "chapters";
                return;
            }

            var tab = new EditorTabState(
                Id: id,
                Kind: "diff",
                Path: path,
                Title: string.IsNullOrWhiteSpace(title) ? $"{DeriveTitleFromPath(path)} · 差异审批" : title,
                Content: modified,
                IsDirty: false,
                ReadOnly: true,
                DiffOriginal: original,
                DiffModified: modified,
                DiffToolId: toolId,
                DiffApprovalId: approvalId,
                DiffReason: reason);

            var next = EditorTabsCell.Value.ToList();
            next.Add(tab);
            EditorTabsCell.Value = next;
            ActiveTabIdCell.Value = tab.Id;
            ActivePanelCell.Value = "chapters";
        });
    }

    public void UpdateTab(string tabId, Func<EditorTabState, EditorTabState> updater)
    {
        var list = EditorTabsCell.Value;
        var idx = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id == tabId)
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            return;
        }

        var updated = updater(list[idx]);
        var copy = list.ToList();
        copy[idx] = updated;
        EditorTabsCell.Value = copy;
        if (ActiveTabIdCell.Value == tabId)
        {
            ActiveContentCell.Value = updated.Content;
            IsDirtyCell.Value = updated.IsDirty;
        }
    }

    public void CloseTab(string tabId)
    {
        var list = EditorTabsCell.Value.ToList();
        var idx = list.FindIndex(t => t.Id == tabId);
        if (idx < 0)
        {
            return;
        }

        list.RemoveAt(idx);
        EditorTabsCell.Value = list;
        if (ActiveTabIdCell.Value == tabId)
        {
            var next = list.Count > 0 ? list[Math.Min(idx, list.Count - 1)] : null;
            ActiveTabIdCell.Value = next?.Id;
            ActiveContentCell.Value = next?.Content ?? string.Empty;
            IsDirtyCell.Value = next?.IsDirty ?? false;
        }
    }

    public void CloseTabsByPaths(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths, StringComparer.Ordinal);
        var toClose = EditorTabsCell.Value
            .Where(t => t.Kind == "file" && set.Contains(t.Path))
            .Select(t => t.Id)
            .ToArray();
        foreach (var id in toClose)
        {
            CloseTab(id);
        }
    }

    public void NavigateToEntity(string panelId, long entityId)
    {
        PostUi(() =>
        {
            SidebarPanelCell.Value = null;
            NavigationIntentCell.Value = new EntityNavigationIntent(panelId, entityId);
            CharacterFocusIdCell.Value = panelId == "characters" ? entityId : 0;
            LocationFocusIdCell.Value = panelId == "locations" ? entityId : 0;
            TimelineFocusIdCell.Value = panelId == "timeline" ? entityId : 0;
            ArcFocusIdCell.Value = panelId == "storyarcs" ? entityId : 0;
            ReaderFocusIdCell.Value = panelId == "reader" ? entityId : 0;
            PreferenceFocusIdCell.Value = panelId == "preferences" ? entityId : 0;
            ActivePanelCell.Value = panelId;
        });
    }

    public async Task NavigateToChapterMatchAsync(string filePath, string title, int matchPos, int matchLen)
    {
        var novelId = ActiveNovelIdCell.Peek();
        PostUi(() =>
        {
            SidebarPanelCell.Value = null;
            ActivePanelCell.Value = "chapters";
        });
        await OpenFileTabAsync(filePath, title, initialViewMode: "content");
        PostUi(() =>
        {
            if (ActiveNovelIdCell.Peek() != novelId || ActiveTab?.Path != filePath) return;
            PendingHighlightCell.Value = matchPos >= 0 && matchLen > 0
                ? new PendingSearchHighlight(filePath, matchPos, matchLen)
                : null;
        });
    }

    public void BumpReferenceRefresh() => PostUi(() => ReferenceRefreshKeyCell.Value++);
    public void BumpChapterListRefresh() => PostUi(() => ChapterListRefreshVersionCell.Value++);
    public void NotifyLlmModelsChanged() => PostUi(() => LlmModelsVersionCell.Value++);
    public void BumpPlanVersion() => PostUi(() => PlanVersionCell.Value++);
    public void NotifyToolApprovalResolved(Guid approvalId, bool approved) => PostUi(() => ToolApprovalResolved?.Invoke(approvalId, approved));

    private async Task CheckAutoUpdateAsync()
    {
        try
        {
            var result = await _runtime.UpdateCheck.CheckForUpdatesAsync(
                new CheckForUpdatesPayload("update-auto-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), false),
                CancellationToken.None);
            if (string.Equals(result.Status, "update_available", StringComparison.OrdinalIgnoreCase))
            {
                PostUi(() =>
                {
                    UpdateResultCell.Value = result;
                    ShowUpdateDialogCell.Value = true;
                });
            }
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Automatic update check failed.", ex);
        }
    }

    public void RequestConfirm(
        string title,
        string message,
        Func<Task> onConfirm,
        string confirmLabel = "确认删除",
        string cancelLabel = "取消",
        bool isDestructive = true)
    {
        PostUi(() => ConfirmRequestCell.Value = new ConfirmDialogRequest(title, message, onConfirm, confirmLabel, cancelLabel, isDestructive));
    }

    public void BumpBookshelfRefresh() => PostUi(() => BookshelfRefreshVersionCell.Value++);

    public async Task SaveLayoutWidthsAsync(int sidebarWidth, int chatPanelWidth)
    {
        var clampedSidebar = Math.Clamp(sidebarWidth, 180, 460);
        var clampedChat = Math.Clamp(chatPanelWidth, 280, 680);
        PostUi(() =>
        {
            SidebarWidthCell.Value = clampedSidebar;
            ChatPanelWidthCell.Value = clampedChat;
        });

        try
        {
            var current = await _runtime.Phase15Settings.GetLayoutSettingsAsync(CancellationToken.None);
            await _runtime.Phase15Settings.SaveLayoutSettingsAsync(
                new SaveLayoutSettingsPayload(clampedSidebar, clampedChat, current.MetadataPanelWidth),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Novelist.Core.Diagnostics.AppLog.Warning($"Failed to persist layout widths: {ex.Message}", ex);
        }
    }

    public async Task RestoreDeletedChapterAsync()
    {
        var snapshot = UndoDeletedChapterCell.Value;
        if (snapshot is null || snapshot.NovelId != ActiveNovelIdCell.Peek()) return;

        UndoDeletedChapterCell.Value = null;
        try
        {
            var recreated = await _runtime.Chapters.CreateChapterAsync(
                new CreateChapterPayload(snapshot.NovelId, snapshot.Title),
                CancellationToken.None);
            if (!string.IsNullOrEmpty(snapshot.Content))
            {
                await _runtime.Chapters.SaveContentAsync(
                    new SaveContentPayload(snapshot.NovelId, recreated.FilePath, snapshot.Content),
                    CancellationToken.None);
            }

            var outlinePath = $"outlines/{recreated.ChapterNumber:D3}.md";
            if (!string.IsNullOrEmpty(snapshot.OutlineContent))
            {
                await _runtime.Chapters.SaveContentAsync(
                    new SaveContentPayload(snapshot.NovelId, outlinePath, snapshot.OutlineContent),
                    CancellationToken.None);
            }

            PostUi(() =>
            {
                if (ActiveNovelIdCell.Peek() != snapshot.NovelId) return;
                ChapterListRefreshVersionCell.Value++;
                Toasts.Success($"已撤销删除，恢复章节「{recreated.Title}」");
            });
            if (ActiveNovelIdCell.Peek() == snapshot.NovelId)
                await OpenFileTabAsync(recreated.FilePath, recreated.Title);
        }
        catch (Exception ex)
        {
            Novelist.Core.Diagnostics.AppLog.Warning($"RestoreDeletedChapterAsync failed: {ex}", ex);
            PostUi(() => Toasts.Error("撤销删除失败", ex.Message));
        }
    }

    private static string DeriveTitleFromPath(string path)
    {
        if (path.StartsWith("chapters/", StringComparison.Ordinal))
        {
            var numText = path["chapters/".Length..].Replace(".md", string.Empty, StringComparison.Ordinal);
            return int.TryParse(numText, out var n) ? $"第{n}章" : path;
        }

        if (path == "novelist.md")
        {
            return "故事状态";
        }

        if (path.Contains("skills/", StringComparison.Ordinal))
        {
            return "技能: " + Path.GetFileNameWithoutExtension(path);
        }

        return path;
    }

    private string ThemePrefPath { get; }

    private void LoadTheme()
    {
        try
        {
            if (File.Exists(ThemePrefPath))
            {
                var saved = JsonSerializer.Deserialize(File.ReadAllText(ThemePrefPath), DesktopJsonContext.Default.ThemePreference);
                if (saved is null) return;
                _theme = saved;
                TextSizeCell.Value = saved.TextSize is >= 14 and <= 30 ? saved.TextSize : 20;
                IsDarkCell.Value = saved.Dark;
                PaletteCell.Value = NovelistTheme.Find(saved.Dark ? saved.DarkId : saved.LightId, saved.Dark);
            }
        }
        catch
        {
            // 使用默认浅色主题。
        }
    }

    private void SaveTheme()
    {
        try
        {
            var dir = Path.GetDirectoryName(ThemePrefPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(ThemePrefPath, JsonSerializer.Serialize(_theme, DesktopJsonContext.Default.ThemePreference));
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Failed to persist the theme preference.", ex);
        }
    }
}
