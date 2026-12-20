using Novelist.App.Desktop;
using Novelist.Core.Diagnostics;

public partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 先接日志 sink：后续所有 AppLog 输出在 Release 构建里也要落地。
        AppLog.Use(new DesktopAppLogSink());

        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            DesktopLaunchLog.Write(
                "Unhandled exception",
                eventArgs.ExceptionObject as Exception);
        };

        if (args.Contains("--smoke-test", StringComparer.Ordinal))
        {
            Environment.ExitCode = DesktopSmokeTest.Run(args);
            return;
        }

        DesktopApplicationEntryPoint.Run(
            args,
            static applicationArgs => new AwAuiDesktopApplication().Run(applicationArgs),
            DesktopStartupFailurePresenter.Show);
    }
}
