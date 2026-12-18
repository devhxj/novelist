using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.App.Desktop;

public sealed record DesktopWindowSettings(
    string Title,
    int? X,
    int? Y,
    int Width,
    int Height,
    bool Maximized = false,
    bool UseSoftwareRenderer = false,
    bool EnableDevTools = false,
    AppInitializationOptions? AppOptions = null);

public static class DesktopLaunchSettings
{
    public const string DesktopFlag = "--desktop";
    public const string SoftwareFlag = "--software";
    public const string DevToolsFlag = "--devtools";
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 840;

    public static DesktopWindowSettings Create(
        IEnumerable<string> args,
        AppInitializationOptions? appOptions = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var argList = args as IReadOnlyCollection<string> ?? args.ToArray();
        var options = appOptions ?? DesktopAppConfiguration.CreateAppInitializationOptions(argList);
        var windowSettings = TryLoadPersistedWindowSettings(options);
        var useSoftware = argList.Any(arg => string.Equals(arg, SoftwareFlag, StringComparison.OrdinalIgnoreCase));
        var enableDevTools = argList.Any(arg => string.Equals(arg, DevToolsFlag, StringComparison.OrdinalIgnoreCase));

        return new DesktopWindowSettings(
            Title: "Novelist",
            X: windowSettings.X,
            Y: windowSettings.Y,
            Width: windowSettings.Width,
            Height: windowSettings.Height,
            Maximized: false,
            UseSoftwareRenderer: useSoftware,
            EnableDevTools: enableDevTools,
            AppOptions: options);
    }

    private static RestoredWindowSettings TryLoadPersistedWindowSettings(AppInitializationOptions options)
    {
        try
        {
            var settings = new FileSystemAppSettingsService(options)
                .GetWindowSettingsAsync(CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();
            return new RestoredWindowSettings(settings.X, settings.Y, settings.Width, settings.Height);
        }
        catch (AppNotInitializedException)
        {
            return new RestoredWindowSettings(null, null, DefaultWidth, DefaultHeight);
        }
        catch (Exception exception)
        {
            DesktopLaunchLog.Write("Window settings not restored; using safe defaults.", exception);
            return new RestoredWindowSettings(null, null, DefaultWidth, DefaultHeight);
        }
    }

    private sealed record RestoredWindowSettings(int? X, int? Y, int Width, int Height);
}
