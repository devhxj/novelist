using Novelist.App.Desktop;
using Novelist.Contracts.App;

namespace Novelist.App.UI.State;

/// <summary>一次性读取工作区所需的数据。启动、重试和迁移各自读取新快照。</summary>
internal sealed record WorkspaceSnapshot(
    NovelImportReconciliationResultPayload? Recovery,
    AppSettingsPayload Settings,
    IReadOnlyList<NovelPayload> Novels,
    long ActiveNovelId)
{
    public static async Task<WorkspaceSnapshot?> LoadAsync(DesktopAppRuntime runtime, CancellationToken cancellationToken = default)
    {
        // GetAppConfigAsync 已负责启动恢复，必须先完成恢复才能读取作品列表。
        var config = await runtime.Initialization.GetAppConfigAsync(cancellationToken);
        if (!config.Initialized)
        {
            return null;
        }

        var settings = await runtime.Settings.GetSettingsAsync(cancellationToken);
        var novels = await runtime.Novels.GetNovelsAsync(cancellationToken);
        var activeId = novels.Count == 0 ? 0 : settings.LastNovelId;
        if (novels.Count > 0 && novels.All(n => n.Id != activeId))
        {
            activeId = novels[0].Id;
            await runtime.Novels.SetActiveNovelAsync(activeId, cancellationToken);
        }

        return new WorkspaceSnapshot(config.ImportRecovery, settings, novels, activeId);
    }
}
