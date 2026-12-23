using AwA.Arc;
using AwAUI.UI;
using OpenCap.App.Shell.Pages;
using OpenCap.Speech;
using static OpenCap.App.Shell.ArcUi;

namespace OpenCap.App.Shell;

/// <summary>
/// Clean, purposeful OpenCap 5 studio shell:
/// 212px navigation rail (Record, Library & Edit, Transcribe, Settings & Models + live model status + theme toggle)
/// + crisp single-row top header.
/// </summary>
public sealed class StudioShell : Component
{
    public AppState State { get; set; } = null!;

    protected override void OnMount() { }

    protected override void OnUnmount() { }

    protected override Node Build()
    {
        StudioPage page = State.ActivePage.Value;
        bool isDark = State.IsDark.Value;
        bool isRec = State.Recorder.IsRecording.Value;
        bool isPaused = State.Recorder.IsPaused.Value;
        string timer = State.Recorder.DurationText.Value;
        _ = State.MeetingsRev.Value;

        int offCount = InstalledOfflineModelCatalog.FindKnownLocations().Count;
        int onCount = InstalledOnlineModelCatalog.FindKnownLocations().Count;
        int spkCount = OfflineSpeakerAnalyzer.FindKnownLocations().Count;

        (string title, string sub) = page switch
        {
            StudioPage.Library => ("会议与剪辑", "搜索、文字快剪、多段拼接、AI 纪要与说话人"),
            StudioPage.Transcribe => ("文件转写", "导入长音频/视频，本地离线识别并自动归档至会议库"),
            StudioPage.Settings => ("设置与模型", "统一管理全部本地识别/声纹模型、存储目录、FFmpeg 与 AI 服务"),
            _ => ("录制工作台", "第一屏：实时预览与设置 · 向下滚动第二屏：实时转录与纪要")
        };

        Node body = page switch
        {
            StudioPage.Library => new LibraryPage { State = State },
            StudioPage.Transcribe => new TranscribePage { State = State },
            StudioPage.Settings => new SettingsPage { State = State },
            _ => new RecordPage { State = State }
        };

        ImageSource? icon = isRec ? AppIconHelper.RecordingImageSource : AppIconHelper.IdleImageSource;

        return Div(@class: "oc-root", children:
        [
            // Sleek left navigation rail
            Div(@class: "oc-sidebar", children:
            [
                Div(@class: "oc-brand", children:
                [
                    icon is not null ? Image(src: icon, @class: "oc-brand-icon") : ArcUi.Icon(ArcIcons.Mic, 26),
                    Div(@class: "oc-col", style: "gap:1px;", children:
                    [
                        ArcUi.Text("OpenCap 5", "oc-brand-title"),
                        ArcUi.Text("本地离线会议工作台", "oc-brand-sub")
                    ])
                ]),

                Div(@class: "oc-nav", children:
                [
                    NavBtn("录制工作台", ArcIcons.Monitor, page == StudioPage.Record, () => State.ActivePage.Value = StudioPage.Record),
                    NavBtn("会议与剪辑", ArcIcons.Folder, page == StudioPage.Library, () => State.ActivePage.Value = StudioPage.Library),
                    NavBtn("文件转写", ArcIcons.FilePlay, page == StudioPage.Transcribe, () => State.ActivePage.Value = StudioPage.Transcribe),
                    NavBtn("设置与模型", ArcIcons.Settings, page == StudioPage.Settings, () => State.ActivePage.Value = StudioPage.Settings)
                ]),

                // Compact live model status summary
                Div(@class: "oc-side-card", onClick: _ => State.ActivePage.Value = StudioPage.Settings, children:
                [
                    ArcUi.Row(
                        Div(@class: (offCount > 0 || onCount > 0) ? "oc-dot oc-dot-ok" : "oc-dot"),
                        ArcUi.Text("本地模型状态", "oc-h2", "font-size:11.5px;")),
                    ArcUi.Text($"离线 {offCount} · 实时 {onCount} · 声纹 {spkCount}", "oc-caption")
                ]),

                Div(@class: "oc-nav-sep"),
                NavBtn(isDark ? "切换浅色模式" : "切换深色模式", isDark ? ArcIcons.Sun : ArcIcons.Moon, false, AppThemeController.ToggleCurrent)
            ]),

            // Main column
            Div(@class: "oc-main", children:
            [
                Div(@class: "oc-topbar", children:
                [
                    Div(@class: "oc-row", style: "gap:12px;", children:
                    [
                        ArcUi.Text(title, "oc-topbar-title"),
                        ArcUi.Text(sub, "oc-topbar-sub")
                    ]),
                    Div(@class: isRec ? "oc-pill oc-pill-rec" : "oc-pill", children:
                    [
                        Div(@class: isRec ? "oc-dot oc-dot-rec" : "oc-dot"),
                        ArcUi.Text(isRec ? (isPaused ? $"已暂停 · {timer}" : $"正在录制 · {timer}") : "待机就绪"),
                        isRec && page != StudioPage.Record
                            ? ArcUi.Btn("停止", () => _ = State.Recorder.StopAsync(), ButtonVariant.Danger)
                            : Div()
                    ])
                ]),
                body
            ]),

            new ToastStack { Store = AppHost.Toasts, Position = ToastPosition.BottomRight }
        ]);
    }

    private static Node NavBtn(string label, AwAUI.Svg.SvgDocument icon, bool active, Action onClick)
        => Div(@class: active ? "oc-nav-btn oc-nav-btn-active" : "oc-nav-btn",
            onClick: _ => onClick(),
            children: [ArcUi.Icon(icon, 16), ArcUi.Text(label)]);
}
