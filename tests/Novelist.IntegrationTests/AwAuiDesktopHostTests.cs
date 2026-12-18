using System.Drawing;
using AwAUI.Platform;
using Novelist.App.Desktop;
using Novelist.Contracts.App;
using Novelist.Core.App;
using Novelist.Infrastructure.App;

namespace Novelist.IntegrationTests;

public sealed class AwAuiDesktopHostTests
{
    [Fact]
    public void LaunchSettingsUseDefaultsWhenNotInitialized()
    {
        var root = Path.Combine(Path.GetTempPath(), "novelist-desktop-default-" + Guid.NewGuid().ToString("N"));
        var options = new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(root, "config"),
            DefaultDataDirectory = Path.Combine(root, "data"),
            EnableLegacyMigration = false
        };

        try
        {
            var settings = DesktopLaunchSettings.Create([DesktopLaunchSettings.DesktopFlag], appOptions: options);

            Assert.Equal("Novelist", settings.Title);
            Assert.Null(settings.X);
            Assert.Null(settings.Y);
            Assert.Equal(1280, settings.Width);
            Assert.Equal(840, settings.Height);
            Assert.False(settings.Maximized);
            Assert.False(settings.UseSoftwareRenderer);
            Assert.False(settings.EnableDevTools);
            Assert.Same(options, settings.AppOptions);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void LaunchSettingsParseSoftwareAndDevToolsFlags()
    {
        var settings = DesktopLaunchSettings.Create(
            [DesktopLaunchSettings.DesktopFlag, DesktopLaunchSettings.SoftwareFlag, DesktopLaunchSettings.DevToolsFlag]);

        Assert.True(settings.UseSoftwareRenderer);
        Assert.True(settings.EnableDevTools);
    }

    [Fact]
    public void LaunchSettingsCarryUpdateCheckProductConfigurationFromArguments()
    {
        var settings = DesktopLaunchSettings.Create(
            [
                DesktopLaunchSettings.DesktopFlag,
                "--Novelist:UpdateCheckEndpointUrl=https://updates.example.test/novelist/releases.json",
                "--Novelist:UpdateChecksEnabledByDefault=true",
                "--Novelist:UpdateCheckTimeoutMs=2500"
            ]);

        Assert.NotNull(settings.AppOptions);
        Assert.Equal("https://updates.example.test/novelist/releases.json", settings.AppOptions.UpdateCheckEndpointUrl);
        Assert.True(settings.AppOptions.UpdateChecksEnabledByDefault);
        Assert.Equal(2500, settings.AppOptions.UpdateCheckTimeoutMs);
    }

    [Fact]
    public async Task LaunchSettingsUsePersistedWindowBoundsButNeverRestoreMaximized()
    {
        var root = Path.Combine(Path.GetTempPath(), "novelist-desktop-window-" + Guid.NewGuid().ToString("N"));
        var options = new AppInitializationOptions
        {
            ConfigDirectory = Path.Combine(root, "config"),
            DefaultDataDirectory = Path.Combine(root, "data"),
            EnableLegacyMigration = false
        };

        try
        {
            await new FileSystemAppInitializationService(options)
                .InitializeAsync(options.DefaultDataDirectory, CancellationToken.None);
            await new FileSystemAppSettingsService(options)
                .SaveWindowSettingsAsync(
                    new SaveWindowSettingsPayload(
                        X: 160,
                        Y: 120,
                        Width: 1440,
                        Height: 900,
                        Maximized: true),
                    CancellationToken.None);

            var settings = DesktopLaunchSettings.Create(
                [DesktopLaunchSettings.DesktopFlag],
                appOptions: options);

            Assert.Equal(160, settings.X);
            Assert.Equal(120, settings.Y);
            Assert.Equal(1440, settings.Width);
            Assert.Equal(900, settings.Height);
            Assert.False(settings.Maximized);
            Assert.Same(options, settings.AppOptions);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void WindowPlacementClampsOffscreenLocationToNearestWorkArea()
    {
        var location = DesktopWindowPlacement.ClampLocationToVisibleWorkArea(
            new Point(5000, -200),
            new Size(1200, 900),
            [new Rectangle(0, 0, 1920, 1040)]);

        Assert.Equal(new Point(720, 0), location);
    }

    [Fact]
    public void WindowPlacementKeepsLocationOnContainingMonitor()
    {
        var location = DesktopWindowPlacement.ClampLocationToVisibleWorkArea(
            new Point(2050, 100),
            new Size(1000, 800),
            [
                new Rectangle(0, 0, 1920, 1040),
                new Rectangle(1920, 0, 1280, 984)
            ]);

        Assert.Equal(new Point(2050, 100), location);
    }

    [Fact]
    public void WindowPlacementUsesEightyPercentOfWorkAreaForDefaultLaunchSize()
    {
        var size = DesktopWindowPlacement.ResolveDefaultLaunchSize(
            [new Rectangle(0, 0, 1920, 1040)],
            new Size(1280, 840));

        Assert.Equal(new Size(1536, 832), size);
    }

    [Fact]
    public void WindowPlacementUsesPreferredMonitorForDefaultLaunchSize()
    {
        var size = DesktopWindowPlacement.ResolveDefaultLaunchSize(
            [
                new Rectangle(0, 0, 1920, 1040),
                new Rectangle(1920, 0, 1280, 984)
            ],
            new Size(1280, 840),
            new Point(2100, 100));

        Assert.Equal(new Size(1024, 787), size);
    }

    [Fact]
    public void WindowPlacementKeepsDefaultLaunchSizeWithinSmallWorkArea()
    {
        var size = DesktopWindowPlacement.ResolveDefaultLaunchSize(
            [new Rectangle(0, 0, 760, 560)],
            new Size(1280, 840));

        Assert.Equal(new Size(760, 560), size);
    }

    [Fact]
    public void WindowPlacementCentersLaunchSizeOnPreferredMonitor()
    {
        var location = DesktopWindowPlacement.CenterInVisibleWorkArea(
            new Size(1024, 787),
            [
                new Rectangle(0, 0, 1920, 1040),
                new Rectangle(1920, 0, 1280, 984)
            ],
            new Point(2100, 100));

        Assert.Equal(new Point(2048, 98), location);
    }

    [Fact]
    public void WindowPlacementRestoresSavedBoundsWithinNearestVisibleWorkArea()
    {
        var restored = DesktopWindowPlacement.TryResolveStoredBounds(
            new Point(5000, -200),
            new Size(2500, 1600),
            [new Rectangle(0, 0, 1920, 1040)],
            out var location,
            out var size);

        Assert.True(restored);
        Assert.Equal(new Point(0, 0), location);
        Assert.Equal(new Size(1920, 1040), size);
    }

    [Fact]
    public void WindowPlacementDoesNotResolveSavedBoundsWithoutAVisibleWorkArea()
    {
        var restored = DesktopWindowPlacement.TryResolveStoredBounds(
            new Point(5000, -200),
            new Size(2500, 1600),
            [],
            out _,
            out _);

        Assert.False(restored);
    }

    [Fact]
    public void StartupFailureSummaryProvidesActionsWithoutExposingExceptionDetails()
    {
        var summary = DesktopStartupFailurePresenter.CreateSummaryText();

        Assert.Contains("Novelist", summary, StringComparison.Ordinal);
        Assert.Contains("dotnet build Novelist.slnx", summary, StringComparison.Ordinal);
        Assert.Contains("desktop.log", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("stack", summary, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(DesktopStartupFailurePresenter.CreateFailureNode());
    }

    [Fact]
    public void StartupFailureIsPresentedInsteadOfBeingRethrown()
    {
        var expected = new InvalidOperationException("startup failed");
        Exception? presented = null;

        DesktopApplicationEntryPoint.Run(
            [],
            _ => throw expected,
            exception => presented = exception,
            static (_, _) => { });

        Assert.Same(expected, presented);
    }

    [Fact]
    public async Task InProcessEventBusDispatchesChannelEventsToSubscribers()
    {
        var bus = new InProcessAppEventBus();
        string? observedChannel = null;
        object? observedPayload = null;
        using var sub = bus.Subscribe("file:changed", payload =>
        {
            observedChannel = "file:changed";
            observedPayload = payload;
        });

        await bus.EmitAsync("file:changed", new { path = "chapters/001.md" }, CancellationToken.None);

        Assert.Equal("file:changed", observedChannel);
        Assert.NotNull(observedPayload);
    }
}
