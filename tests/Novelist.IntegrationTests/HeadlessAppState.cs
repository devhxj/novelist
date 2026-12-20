using AwAUI.UI;
using Novelist.App.Desktop;
using Novelist.App.UI.State;

namespace Novelist.IntegrationTests;

internal static class HeadlessAppState
{
    public static AppState Create(DesktopAppRuntime runtime)
    {
        // Headless hosts install a dispatcher on the current thread. Pooled test threads can
        // still point at a disposed host before the next test has mounted its own UI.
        Reactive.CurrentThreadDispatcher = null;
        Reactive.DefaultDispatcher = null;
        return new AppState(runtime, runtime.Options.ConfigDirectory);
    }
}
