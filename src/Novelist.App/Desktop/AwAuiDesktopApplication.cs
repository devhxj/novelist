using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Novelist.App.UI;
using Novelist.App.UI.State;
using Novelist.App.UI.Theme;
using Novelist.App.UI.Views;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Core.Bridge;
using StreamMark.AwAUI.Extensions;
using StreamMark.Mermaid;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSize = System.Drawing.Size;

namespace Novelist.App.Desktop;

public sealed class AwAuiDesktopApplication
{
    public void Run(string[] args, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var settings = DesktopLaunchSettings.Create(args);
        DesktopLaunchLog.Write($"Starting Novelist AwAUI desktop host (software={settings.UseSoftwareRenderer}, devtools={settings.EnableDevTools}).");

        var runtime = DesktopAppRuntime.Create(settings.AppOptions);
        var awApp = new NovelistAwApplication(settings, runtime);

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
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            DesktopLaunchLog.Write("AwAUI desktop window closed and runtime disposed.");
        }
    }
}

public sealed class NovelistAwApplication : Application
{
    private readonly DesktopWindowSettings _settings;
    private readonly DesktopAppRuntime _runtime;
    private static int _globalRegistered;

    public NovelistAwApplication(DesktopWindowSettings settings, DesktopAppRuntime runtime)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public static MarkdownServices MarkdownServices { get; private set; } = AwA.Arc.Markdown.DefaultServices;

    public static void EnsureLibrariesRegistered()
    {
        if (Interlocked.Exchange(ref _globalRegistered, 1) != 0)
        {
            return;
        }

        ShadcnTheme.Register();
        ArcControls.Register();
        ArcTheme.Register();
        ArcEditorControls.Register();
        ArcHighlighting.Enable();

        // 注册纯托管 Mermaid 图表渲染插件，供 AI 回复和大纲 Markdown 预览直接使用。
        MarkdownServices = new MarkdownServices
        {
            Plugins =
            [
                .. AwA.Arc.Markdown.DefaultServices.Plugins,
                new MermaidPlugin(new MermaidDiagramRenderer())
            ]
        };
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

        var appState = new AppState(_runtime);
        Node rootContent = Context.Provide(_runtime,
            Context.Provide(appState, new NovelistRootView()));

        window.Opened += _ =>
        {
            var host = window.Host;
            if (host is not null)
            {
                _runtime.Events.AttachDispatcher(host.Dispatcher);
                _runtime.FileDialogs.Attach(window.StorageProvider, host.Dispatcher);
                ArcTheme.Attach(host.Root);
                NovelistTheme.Apply(host.Root, appState.IsDark);
                appState.AttachHost(window, host);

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
            StartRuntimeInBackground();
        };

        window.Closing += () =>
        {
            PersistWindowBounds(window);
            return true;
        };

        window.Content = rootContent;
        desktop.MainWindow = window;
        window.Show();
    }

    private void StartRuntimeInBackground()
    {
        _ = _runtime.StartAsync();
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
