using Novelist.Contracts.App;
using Novelist.Contracts.Bridge;
using Novelist.Core.App;
using Novelist.Core.Bridge;

namespace Novelist.App.UI.State;

public sealed partial class AppState
{
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    internal bool HasDrafts => EditorTabsCell.Peek().Any(t => t.IsDirty || t.IsOutlineDirty);

    // 等待界面上的哈希和脏标记更新完毕，再放行下一次保存或切换作品。
    private Task OnUiAsync(Action action)
    {
        var dispatcher = _host?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    internal async Task<bool> FlushDraftsAsync()
    {
        var novelId = ActiveNovelIdCell.Peek();
        foreach (var tab in EditorTabsCell.Peek())
        {
            if (tab.IsDirty) await SaveDraftAsync(novelId, tab.Id, false);
            if (tab.IsOutlineDirty) await SaveDraftAsync(novelId, tab.Id, true);
        }

        var saved = false;
        await OnUiAsync(() =>
        {
            if (ActiveNovelIdCell.Peek() != novelId) return;
            var pending = EditorTabsCell.Peek().FirstOrDefault(t => t.IsDirty || t.IsOutlineDirty);
            if (pending is null)
            {
                saved = true;
                return;
            }

            // 冲突、写入失败或保存期间的追加输入都必须保留在原书。
            ActivePanelCell.Value = SkillPathConventions.IsSkillPath(pending.Path) ? "skills" : "chapters";
            ActiveTabIdCell.Value = pending.Id;
            FocusModeCell.Value = false;
            SidebarPanelCell.Value = null;
            UpdateTab(pending.Id, t => t with { ViewMode = !t.IsDirty ? "outline" :
                SkillPathConventions.IsSkillPath(t.Path) ? "edit" : "content" });
            Toasts.Warning($"「{pending.Title}」仍有未保存的修改，请处理后重试。");
        });
        return saved;
    }

    internal async Task SaveDraftAsync(long novelId, string tabId, bool outline)
    {
        await _saveGate.WaitAsync();
        try
        {
            // 手动保存、自动保存和退出保存共用同一份最新内容及基线。
            if (novelId <= 0 || novelId != ActiveNovelIdCell.Peek()) return;
            var tab = EditorTabsCell.Peek().FirstOrDefault(t => t.Id == tabId);
            if (tab is null || tab.ReadOnly || tab.Kind != "file" ||
                (outline ? !tab.IsOutlineDirty || tab.OutlineConflict is not null
                         : !tab.IsDirty || tab.ConflictIncoming is not null)) return;
            var path = outline ? tab.OutlinePath : tab.Path;
            var content = outline ? tab.OutlineContent : tab.Content;
            var baseline = outline ? tab.OutlineSavedHash : tab.SavedHash;
            if (content is null || path is null || baseline is null) return;

            try
            {
                try
                {
                    await _runtime.Chapters.SaveContentAsync(new(novelId, path, content, baseline), CancellationToken.None);
                }
                catch (BridgeRequestException ex) when (ex.Code == BridgeErrorCodes.ContentConflict)
                {
                    var disk = await _runtime.Chapters.GetContentAsync(novelId, path, CancellationToken.None);
                    await OnUiAsync(() =>
                    {
                        if (ActiveNovelIdCell.Peek() != novelId) return;
                        UpdateTab(tabId, t => outline
                            ? t with { OutlineConflict = disk, OutlineSaveError = null }
                            : t with { ConflictIncoming = disk, SaveError = null });
                    });
                    return;
                }

                var hash = ChapterContentBaselineHash.Compute(content);
                await OnUiAsync(() =>
                {
                    if (ActiveNovelIdCell.Peek() != novelId) return;
                    UpdateTab(tabId, t => outline
                        ? t with { IsOutlineDirty = t.OutlineContent != content, OutlineSavedHash = hash, OutlineSaveError = null }
                        : t with { IsDirty = t.Content != content, SavedHash = hash, SaveError = null });
                    if (outline) BumpPlanVersion();
                });
            }
            catch (Exception ex)
            {
                var message = ex switch
                {
                    ArgumentException { ParamName: "input" } when tab.OutlinePath is not null =>
                        "无法保存到原章节。请确认章节是否已删除，并先将修改复制到新章节。",
                    UnauthorizedAccessException => "没有写入权限，请检查作品目录的权限后重试。",
                    _ => ex.Message
                };
                await OnUiAsync(() =>
                {
                    if (ActiveNovelIdCell.Peek() != novelId) return;
                    UpdateTab(tabId, t => outline ? t with { OutlineSaveError = message } : t with { SaveError = message });
                });
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    internal async Task LoadOutlineAsync(long novelId, EditorTabState tab)
    {
        if (tab.OutlinePath is not { } path || tab.IsOutlineDirty || novelId != ActiveNovelIdCell.Peek()) return;
        try
        {
            var content = await _runtime.Chapters.GetContentAsync(novelId, path, CancellationToken.None);
            var hash = ChapterContentBaselineHash.Compute(content);
            await OnUiAsync(() =>
            {
                if (ActiveNovelIdCell.Peek() != novelId) return;
                UpdateTab(tab.Id, current => current.IsOutlineDirty || current.OutlineSavedHash != tab.OutlineSavedHash
                    ? current : current with { OutlineContent = content, OutlineSavedHash = hash });
            });
        }
        catch (Exception ex)
        {
            PostUi(() =>
            {
                if (ActiveNovelIdCell.Peek() != novelId) return;
                UpdateTab(tab.Id, t => t.ViewMode == "outline" && t.OutlineContent is null ? t with { ViewMode = "content" } : t);
                Toasts.Error("读取细纲失败", ex.Message);
            });
        }
    }

    internal void ResolveConflict(EditorTabState tab, bool keepMine)
    {
        var outline = tab.ViewMode == "outline";
        var incoming = outline ? tab.OutlineConflict : tab.ConflictIncoming;
        if (incoming is null || !ReferenceEquals(tab, ActiveTab)) return;
        var hash = ChapterContentBaselineHash.Compute(incoming);
        // 只覆盖作者刚刚确认的版本。如果磁盘再次变化，保存时会重新提示。
        UpdateTab(tab.Id, t => outline
            ? t with { OutlineContent = keepMine ? t.OutlineContent : incoming, IsOutlineDirty = keepMine,
                OutlineSavedHash = hash, OutlineConflict = null, OutlineSaveError = null }
            : t with { Content = keepMine ? t.Content : incoming, IsDirty = keepMine,
                SavedHash = hash, ConflictIncoming = null, SaveError = null });
        CloseTab("diff:conflict:" + (outline ? tab.OutlinePath : tab.Path));
        if (keepMine) _ = SaveDraftAsync(ActiveNovelIdCell.Peek(), tab.Id, outline);
    }
}
