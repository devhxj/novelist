using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;

namespace Novelist.App.Desktop;

internal static class DesktopStartupFailurePresenter
{
    public static void Show(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        try
        {
            using var builder = AwAppBuilder.Create()
                .UsePlatformDetect()
                .UseSoftwareRenderer()
                .UseDefaultTextEngine()
                .UseWindowOptions(new WindowOptions
                {
                    Title = "Novelist 无法启动",
                    Size = new Size(560, 360),
                    Resizable = false,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                    Decorations = WindowDecorations.System
                });

            builder.Run(CreateFailureNode());
        }
        catch (Exception presentationException)
        {
            DesktopLaunchLog.Write("Unable to show startup failure window.", presentationException);
        }
    }

    internal static string CreateSummaryText() =>
        """
        Novelist 未能启动
        应用没有成功打开。请重新启动；若问题仍然存在，请按下面的提示处理：
        1. 开发环境请确认已安装 .NET 11 SDK，并运行 dotnet build Novelist.slnx。
        2. 从安装包启动时，请重新运行安装程序以修复应用文件。
        诊断日志：%LOCALAPPDATA%\Novelist\logs\desktop.log
        """;

    internal static Node CreateFailureNode() => new StartupFailureView();

    private sealed class StartupFailureView : Component
    {
        protected override Node Build()
        {
            return new Div
            {
                Style = "display: flex; flex-direction: column; justify-content: center; gap: 14px; padding: 32px 38px; width: 100%; height: 100%; background: #f5efd7; color: #2e2920; font-family: 'Microsoft YaHei', 'PingFang SC', sans-serif;",
                Children =
                {
                    new Div
                    {
                        Style = "width: 40px; height: 40px; border-radius: 999px; background: #fee2e2; color: #b42318; display: flex; align-items: center; justify-content: center; font-size: 20px; font-weight: 700;",
                        Children = { new Text("!") }
                    },
                    new Text("Novelist 未能启动") { Style = "font-size: 22px; font-weight: 600;" },
                    new Text("应用没有成功打开。请重新启动；若问题仍然存在，请按下面的提示处理。")
                    {
                        Style = "font-size: 14px; color: #5c5346;"
                    },
                    new Text("1. 开发环境请确认已安装 .NET 11 SDK 并重新构建 Novelist.slnx。")
                    {
                        Style = "font-size: 13px; color: #5c5346;"
                    },
                    new Text("2. 从安装包启动时，请重新运行安装程序以修复应用文件。")
                    {
                        Style = "font-size: 13px; color: #5c5346;"
                    },
                    new Text(@"诊断日志：%LOCALAPPDATA%\Novelist\logs\desktop.log")
                    {
                        Style = "font-size: 12px; color: #5f7138; padding-top: 8px; border-top: 1px solid #d4c69a;"
                    },
                    new Button("关闭")
                    {
                        Style = "align-self: flex-start; margin-top: 6px; padding: 8px 20px; border-radius: 6px; background: #5f7138; color: #ffffff; font-size: 13px;",
                        OnClick = _ => HostWindow?.Close()
                    }
                }
            };
        }
    }
}
