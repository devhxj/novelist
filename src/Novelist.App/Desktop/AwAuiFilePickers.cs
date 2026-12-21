using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using Novelist.Core.App;

namespace Novelist.App.Desktop;

/// <summary>
/// 基于 AwAUI <see cref="StorageProvider"/> 的跨平台原生文件对话框适配器，
/// 统一替代原有的 4 个 Photino 文件选择器。
/// </summary>
public sealed class AwAuiFileDialogHost :
    INovelExportDestinationPicker,
    INovelImportFilePicker,
    IReferenceSourceFilePicker,
    IReferenceCorpusPackageFilePicker
{
    private static readonly WorkspaceFileFilter[] NovelImportFilters =
    [
        new("EPUB 文件 (*.epub)", ["*.epub"]),
        new("文本和 Markdown 文件 (*.txt;*.md;*.markdown)", ["*.txt", "*.md", "*.markdown"])
    ];

    private static readonly WorkspaceFileFilter[] ReferenceSourceFilters =
    [
        new("Markdown 文件 (*.md;*.markdown)", ["*.md", "*.markdown"]),
        new("文本文件 (*.txt)", ["*.txt"]),
        new("所有文件 (*.*)", ["*.*"])
    ];

    private static readonly WorkspaceFileFilter[] CorpusPackageOpenFilters =
    [
        new("语料包 JSONL (*.jsonl)", ["*.jsonl"])
    ];

    private static readonly WorkspaceFileFilter[] ImageFilters =
    [
        new("图片文件 (*.png;*.jpg;*.jpeg;*.webp)", ["*.png", "*.jpg", "*.jpeg", "*.webp"])
    ];

    private volatile StorageProvider? _storageProvider;
    private volatile IDispatcher? _dispatcher;

    public void Attach(StorageProvider? storageProvider, IDispatcher? dispatcher)
    {
        _storageProvider = storageProvider;
        _dispatcher = dispatcher;
    }

    public ValueTask<string?> PickSaveFileAsync(
        NovelExportDestinationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = new FilePickerOptions
        {
            Title = "导出小说",
            SuggestedFileName = request.DefaultFileName,
            DefaultExtension = Path.GetExtension(request.DefaultFileName).TrimStart('.')
        };
        foreach (var f in request.Filters)
        {
            var ft = new FilePickerFileType(f.DisplayName);
            ft.Patterns.Add(f.Pattern);
            options.FileTypes.Add(ft);
        }
        return RunSaveAsync(options, cancellationToken);
    }

    public ValueTask<string?> PickImportFileAsync(CancellationToken cancellationToken)
    {
        return RunOpenSingleAsync("选择导入小说文件", NovelImportFilters, cancellationToken);
    }

    public ValueTask<string?> PickSourceFileAsync(CancellationToken cancellationToken)
    {
        return RunOpenSingleAsync("选择参考源文件", ReferenceSourceFilters, cancellationToken);
    }

    public ValueTask<string?> PickPackageSaveFileAsync(string defaultFileName, CancellationToken cancellationToken)
    {
        var options = new FilePickerOptions
        {
            Title = "导出语料包",
            SuggestedFileName = defaultFileName,
            DefaultExtension = "jsonl"
        };
        var jsonlType = new FilePickerFileType("语料包 JSONL (*.jsonl)");
        jsonlType.Patterns.Add("*.jsonl");
        options.FileTypes.Add(jsonlType);
        return RunSaveAsync(options, cancellationToken);
    }

    public ValueTask<string?> PickPackageOpenFileAsync(CancellationToken cancellationToken)
    {
        return RunOpenSingleAsync("导入语料包", CorpusPackageOpenFilters, cancellationToken);
    }

    public ValueTask<string?> PickAuthorPackOpenFileAsync(CancellationToken cancellationToken) =>
        RunOpenSingleAsync("安装作者包", [new("作者包 (*.authorpack)", ["*.authorpack"])], cancellationToken);

    public ValueTask<string?> PickAuthorPackSaveFileAsync(CancellationToken cancellationToken)
    {
        var options = new FilePickerOptions
        {
            Title = "导出作者包", SuggestedFileName = "写作风格.authorpack", DefaultExtension = "authorpack"
        };
        var type = new FilePickerFileType("作者包 (*.authorpack)");
        type.Patterns.Add("*.authorpack");
        options.FileTypes.Add(type);
        return RunSaveAsync(options, cancellationToken);
    }

    public ValueTask<string?> PickImageFileAsync(string title, CancellationToken cancellationToken)
    {
        return RunOpenSingleAsync(title, ImageFilters, cancellationToken);
    }

    public async ValueTask<string?> PickFolderAsync(string title, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = _storageProvider;
        if (provider is null)
        {
            return null;
        }

        var options = new FilePickerOptions { Title = title };
        var folder = await RunOnUiThreadAsync(() => provider.OpenFolderAsync(options), cancellationToken);
        return string.IsNullOrWhiteSpace(folder?.Path) ? null : folder.Path;
    }

    private async ValueTask<string?> RunOpenSingleAsync(
        string title,
        IReadOnlyList<WorkspaceFileFilter> filters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = _storageProvider;
        if (provider is null)
        {
            return null;
        }

        var options = new FilePickerOptions
        {
            Title = title,
            AllowMultiple = false
        };
        foreach (var f in filters)
        {
            var ft = new FilePickerFileType(f.DisplayName);
            foreach (var p in f.Patterns)
            {
                ft.Patterns.Add(p);
            }

            options.FileTypes.Add(ft);
        }
        var file = await RunOnUiThreadAsync(() => provider.OpenFileAsync(options), cancellationToken);
        return string.IsNullOrWhiteSpace(file?.Path) ? null : file.Path;
    }

    private async ValueTask<string?> RunSaveAsync(
        FilePickerOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = _storageProvider;
        if (provider is null)
        {
            return null;
        }

        var file = await RunOnUiThreadAsync(() => provider.SaveFileAsync(options), cancellationToken);
        return string.IsNullOrWhiteSpace(file?.Path) ? null : file.Path;
    }

    private async Task<T?> RunOnUiThreadAsync<T>(Func<Task<T?>> action, CancellationToken cancellationToken)
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return await action();
        }

        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        dispatcher.Post(async () =>
        {
            try
            {
                tcs.TrySetResult(await action());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return await tcs.Task;
    }
}
