using AwA.Arc;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCap.App.Shell;
using OpenCap.Core.Simple;

namespace OpenCap.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppSettings settings = AppSettings.Load();
        return AwAppBuilder.Create()
            .UseGpuRenderer()
            .UseAppId("org.opencap.studio")
            .UseArcTheme(t => AppThemeController.ConfigureStartup(t, settings.Theme))
            .ConfigureHost((host, _) =>
            {
                UiDispatcher.Attach(host.Dispatcher);
                AppHost.Attach(host);
            })
            .Run<OpenCapApp>(args);
    }
}

public sealed class OpenCapApp : Application
{
    private AppState? _state;

    public override void Initialize()
    {
        ArcControls.Register();
        ArcTheme.Register();
        StudioStyles.Register(this);
        _state = new AppState();
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "OpenCap · 本地会议录制与纪要工作台";
        options.Size = new AwAUI.Size(1340, 860);
        options.MinWidth = 760;
        options.MinHeight = 560;
        options.Icon = AppIconHelper.IdleBitmap;
        options.AppId = "org.opencap.studio";
    }

    protected override Node CreateMainView()
    {
        AppThemeController.Apply(_state!.Settings.Theme);
        return new StudioShell { State = _state! };
    }

    public override void OnExit(int exitCode)
    {
        _state?.Dispose();
        _state = null;
        base.OnExit(exitCode);
    }
}
