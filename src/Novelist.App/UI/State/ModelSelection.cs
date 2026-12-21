using Novelist.App.Desktop;
using Novelist.Contracts.App;

namespace Novelist.App.UI.State;

/// <summary>助手和语料共用已保存的选择。列表顺序变化时不能自动更换接收原文的服务商。</summary>
internal sealed class ModelSelection(AppState app)
{
    private readonly AppSignal<IReadOnlyList<AvailableModelPayload>> _items = new([]);
    private readonly AppSignal<AvailableModelPayload?> _selected = new(null);
    private readonly AppSignal<bool> _loading = new(true);
    private readonly AppSignal<bool> _saving = new(false);
    private int _revision;

    public AppSignal<bool> OpenCell { get; } = new(false);
    public IReadOnlyList<AvailableModelPayload> Items => _items.Value;
    public bool Busy => _loading.Value || _saving.Value;
    public AvailableModelPayload? Current => Busy ? null : _selected.Value;
    public bool CanUseTools => Current?.SupportsTools == true;
    public string Label => _loading.Value ? "读取模型中…" : _saving.Value ? "正在保存…" :
        Current?.ModelName ?? (Items.Count == 0 ? "配置模型" : "选择模型");

    public async Task ReloadAsync()
    {
        var revision = ++_revision;
        _loading.Value = true;
        try
        {
            var models = await app.Runtime.Llm.GetModelsAsync(default);
            var settings = await app.Runtime.Settings.GetSettingsAsync(default);
            app.PostUi(() =>
            {
                if (revision != _revision) return;
                _items.Value = models;
                _selected.Value = models.FirstOrDefault(m => m.Key == settings.SelectedModelKey);
                _loading.Value = false;
            });
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write($"Model list failed ({ex.GetType().Name}).");
            app.PostUi(() =>
            {
                if (revision != _revision) return;
                _items.Value = [];
                _selected.Value = null;
                _loading.Value = false;
                app.Toasts.Error("无法读取模型列表", "请检查「设置 → 文本模型」。");
            });
        }
    }

    public void Open()
    {
        if (Busy) return;
        if (Items.Count == 0) Configure();
        else OpenCell.Value = true;
    }

    public void Configure()
    {
        OpenCell.Value = false;
        app.SettingsTabCell.Value = "llm";
        app.ShowSettingsCell.Value = true;
    }

    public async Task SelectAsync(string key)
    {
        if (Busy || Items.FirstOrDefault(m => m.Key == key) is not { } model) return;
        _saving.Value = true;
        try
        {
            var settings = app.Runtime.Settings;
            var saved = await settings.GetSettingsAsync(default);
            // 不支持推理的模型在请求时省略参数，切换回来仍保留上一次的偏好。
            var effort = saved.ReasoningEffort;
            if (model.SupportsThinking && model.ReasoningLevels.Count > 0 && !model.ReasoningLevels.Contains(effort))
                effort = model.ReasoningLevels[0];
            await settings.SetSelectedModelAsync(key, effort, default);
            app.PostUi(() =>
            {
                // 只在落盘后开放拆章，避免按钮显示的模型和代理读取的模型不一致。
                _selected.Value = model;
                _saving.Value = false;
                OpenCell.Value = false;
            });
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write($"Model selection failed ({ex.GetType().Name}).");
            app.PostUi(() =>
            {
                _saving.Value = false;
                app.Toasts.Error("模型选择保存失败", "请检查模型 ID 和数据目录的写入权限。");
            });
        }
    }
}
