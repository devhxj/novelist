using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.Text;
using AwAUI.UI;
using Novelist.App.UI.State;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;
using StreamMark.AwAUI.Extensions;
using StreamMark.Mermaid;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;

namespace Novelist.App.Desktop;

public sealed class AwAuiDesktopApplication
{
    public void Run(string[] args, CancellationToken cancellationToken = default)
        => Run(args, null, null, cancellationToken);

    internal void Run(string[] args, AppInitializationOptions? options, Action<AppState>? onOpened, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var launchSettings = Task.Run(() => DesktopLaunchSettings.Create(args, options), cancellationToken);
        NovelistAwApplication.PrewarmResources();
        var settings = launchSettings.GetAwaiter().GetResult();
        DesktopLaunchLog.Write($"Starting Novelist AwAUI desktop host (software={settings.UseSoftwareRenderer}, devtools={settings.EnableDevTools}).");

        var runtime = DesktopAppRuntime.Create(settings.AppOptions);
        var awApp = new NovelistAwApplication(settings, runtime)
        {
            LocalSettingsDirectory = options?.ConfigDirectory,
            OnOpened = onOpened
        };

        using var builder = AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseGpuRenderer(preferGpu: !settings.UseSoftwareRenderer)
            .UseDefaultTextEngine()
            .UseTableLayout()
            .UseInlineFormatting()
            .UseAppId("devhxj.novelist")
            .UseShutdownMode(ShutdownMode.OnMainWindowClose);

        if (settings.EnableDevTools)
        {
            builder.UseDevTools(options =>
            {
                options.AppName = "Novelist";
                options.ToggleInspectKey = PhysicalKey.F12;
            });
        }

        try
        {
            builder.RunApplication(awApp, args);
        }
        finally
        {
            awApp.ShutdownAsync().GetAwaiter().GetResult();
            DesktopLaunchLog.Write("AwAUI desktop window closed and runtime disposed.");
        }
    }
}

public sealed class NovelistAwApplication : Application
{
    private readonly DesktopWindowSettings _settings;
    private readonly DesktopAppRuntime _runtime;
    private static readonly Lock RegistrationLock = new();
    private static bool _globalRegistered;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _workerStartup = Task.CompletedTask;
    private Task _workspaceStartup = Task.CompletedTask;
    internal string? LocalSettingsDirectory { get; init; }
    internal Action<AppState>? OnOpened { get; init; }

    public NovelistAwApplication(DesktopWindowSettings settings, DesktopAppRuntime runtime)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public static MarkdownServices MarkdownServices => MarkdownDefaults.Value;

    private static readonly Lazy<MarkdownServices> MarkdownDefaults = new(() => new MarkdownServices
    {
        Plugins =
        [
            .. AwA.Arc.Markdown.DefaultServices.Plugins,
            new MermaidPlugin(new MermaidDiagramRenderer())
        ]
    });

    public static void EnsureLibrariesRegistered()
    {
        lock (RegistrationLock)
        {
            if (_globalRegistered)
            {
                return;
            }

            ShadcnTheme.Register();
            ArcControls.Register();
            ArcTheme.Register();
            ArcEditorControls.Register();
            ArcHighlighting.Enable();
            _globalRegistered = true;
        }
    }

    internal static void PrewarmResources()
    {
        // 只预热 AwAUI 自身的线程安全缓存。组件注册和窗口操作保留在 UI 线程。
        _ = Task.Run(() => WarmCache("fonts", static () => _ = SystemFonts.Default.FontFiles));
        EnsureLibrariesRegistered();
        _ = Task.Run(() => WarmCache("styles", static () =>
        {
            foreach (var sheet in AppStyleSheets.Registered)
            {
                _ = sheet.StyleSheet;
            }
        }));
    }

    private static void WarmCache(string name, Action warm)
    {
        try
        {
            warm();
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write($"Unable to prewarm {name}. The renderer will retry on demand.", ex);
        }
    }

    public override void Initialize()
    {
        EnsureLibrariesRegistered();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is not DesktopApplicationLifetime desktop)
        {
            return;
        }

        var startup = Task.Run(() => WorkspaceSnapshot.LoadAsync(_runtime, _lifetime.Token));
        _workspaceStartup = startup;
        var window = new Window(new WindowOptions
        {
            Title = _settings.Title,
            Size = new Size(_settings.Width, _settings.Height),
            MinWidth = 960,
            MinHeight = 640,
            Resizable = true,
            StartupLocation = WindowStartupLocation.CenterScreen,
            Decorations = OperatingSystem.IsMacOS()
                ? WindowDecorations.System
                : WindowDecorations.ExtendClientArea
        });

        var appState = new AppState(_runtime, LocalSettingsDirectory);
        Node rootContent = Context.Provide(_runtime,
            Context.Provide(appState, new NovelistRootView()));

        window.Opened += openedWindow =>
        {
            var host = openedWindow.Host;
            if (host is not null)
            {
                _runtime.Events.AttachDispatcher(host.Dispatcher);
                _runtime.FileDialogs.Attach(window.StorageProvider, host.Dispatcher);
                appState.AttachHost(window, host);
                host.FrameCompleted += AfterFirstFrame;

                if (_settings.EnableDevTools)
                {
                    window.Content = DevToolsDockHost.Attach(
                        host,
                        rootContent,
                        new DevToolsDockOptions
                        {
                            Position = DockPosition.Right,
                            InitialSize = 360,
                            OpenInitially = false
                        });
                }
            }

            RestorePlacement(window);
            _workspaceStartup = appState.CheckStartupAsync(startup, _lifetime.Token);
            OnOpened?.Invoke(appState);
        };

        void AfterFirstFrame(UIHost host)
        {
            host.FrameCompleted -= AfterFirstFrame;
            _workerStartup = Task.Run(StartWorkersAsync);
        }

        var closing = false;
        window.Closing += () =>
        {
            if (appState.HasDrafts)
            {
                if (!closing) _ = SaveAndCloseAsync();
                return false;
            }
            PersistWindowBounds(window);
            return true;
        };

        async Task SaveAndCloseAsync()
        {
            closing = true;
            var saved = await appState.FlushDraftsAsync();
            // 先取消本次关闭，等保存完成后在下一轮消息中重新检查是否又有输入。
            appState.Host!.Dispatcher!.Post(() =>
            {
                closing = false;
                if (saved) window.Close();
            });
        }

        window.Content = rootContent;
        desktop.MainWindow = window;
        window.Show();
    }

    private async Task StartWorkersAsync()
    {
        try
        {
            await _runtime.StartAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // The window closed during startup.
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Failed to start corpus workers.", ex);
        }
    }

    internal async Task ShutdownAsync()
    {
        _lifetime.Cancel();
        try
        {
            await Task.WhenAll(_workspaceStartup, _workerStartup).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // A pending workspace read was cancelled before the window opened.
        }
        finally
        {
            _lifetime.Dispose();
            await _runtime.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RestorePlacement(Window window)
    {
        try
        {
            var screens = window.Screens?.All;
            if (screens is null || screens.Count == 0)
            {
                return;
            }

            var workAreas = screens
                .Select(s => new DrawingRectangle(
                    (int)Math.Round(s.WorkingArea.X),
                    (int)Math.Round(s.WorkingArea.Y),
                    (int)Math.Round(s.WorkingArea.Width),
                    (int)Math.Round(s.WorkingArea.Height)))
                .Where(r => r.Width > 0 && r.Height > 0)
                .ToArray();

            if (workAreas.Length == 0)
            {
                return;
            }

            if (!_settings.Maximized &&
                _settings.X is { } x &&
                _settings.Y is { } y &&
                DesktopWindowPlacement.TryResolveStoredBounds(
                    new DrawingPoint(x, y),
                    new DrawingSize(_settings.Width, _settings.Height),
                    workAreas,
                    out var storedLocation,
                    out var storedSize))
            {
                window.Resize(new Size(storedSize.Width, storedSize.Height));
                window.Position = new Point(storedLocation.X, storedLocation.Y);
                return;
            }

            var preferredLocation = _settings.X is { } px && _settings.Y is { } py
                ? new DrawingPoint(px, py)
                : (DrawingPoint?)null;
            var launchSize = DesktopWindowPlacement.ResolveDefaultLaunchSize(
                workAreas,
                new DrawingSize(_settings.Width, _settings.Height),
                preferredLocation);
            var centered = DesktopWindowPlacement.CenterInVisibleWorkArea(
                launchSize,
                workAreas,
                preferredLocation);

            window.Resize(new Size(launchSize.Width, launchSize.Height));
            if (centered is { } loc)
            {
                window.Position = new Point(loc.X, loc.Y);
            }
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Unable to restore window placement; keeping default bounds.", ex);
        }
    }

    private void PersistWindowBounds(Window window)
    {
        try
        {
            var pos = window.Position;
            var size = window.ClientSize;
            if (size.Width < 400 || size.Height < 300)
            {
                return;
            }

            _runtime.Phase15Settings.SaveWindowSettingsAsync(
                    new SaveWindowSettingsPayload(
                        X: (int)Math.Round(pos.X),
                        Y: (int)Math.Round(pos.Y),
                        Width: (int)Math.Round(size.Width),
                        Height: (int)Math.Round(size.Height),
                        Maximized: window.IsMaximized),
                    CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();
        }
        catch (AppNotInitializedException)
        {
            // 未初始化时静默忽略窗口位置保存。
        }
        catch (Exception ex)
        {
            DesktopLaunchLog.Write("Unable to persist window bounds on close.", ex);
        }
    }
}
