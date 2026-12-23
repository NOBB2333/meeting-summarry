using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Speech;
using static OpenCap.App.Shell.ArcUi;

namespace OpenCap.App.Shell.Pages;

/// <summary>Simple local batch transcription page: pick media -> pick installed model -> transcribe -> auto-save to library.</summary>
public sealed class TranscribePage : Component
{
    public AppState State { get; set; } = null!;

    private readonly State<string> _mediaPath = new("");
    private readonly State<string> _selectedModelDir = new("");
    private readonly State<bool> _isBusy = new(false);
    private readonly State<bool> _useAnlmdn = new(true);
    private readonly State<double> _progress = new(0);
    private readonly State<string> _status = new("选择音视频文件与已安装的本地识别模型，识别完成后自动归档至「会议与剪辑」。");
    private readonly State<List<SimpleSegment>> _preview = new([]);
    private CancellationTokenSource? _cts;

    protected override void OnMount()
    {
        _useAnlmdn.Value = State.Settings.EnableAnlmdnDenoise;
        if (!string.IsNullOrWhiteSpace(State.PendingTranscribePath))
        {
            _mediaPath.Value = State.PendingTranscribePath;
            State.PendingTranscribePath = "";
        }
        List<InstalledOfflineModel> models = InstalledOfflineModelCatalog.FindKnownLocations().ToList();
        if (models.Count > 0 && string.IsNullOrWhiteSpace(_selectedModelDir.Value))
        {
            // Default to Paraformer INT8 (fastest & cleanest in real muffled-meeting benchmark!) or SenseVoice
            InstalledOfflineModel best = models.FirstOrDefault(m => m.DisplayName.Contains("Paraformer", StringComparison.OrdinalIgnoreCase))
                ?? models.FirstOrDefault(m => m.DisplayName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase))
                ?? models[0];
            _selectedModelDir.Value = !string.IsNullOrWhiteSpace(State.Settings.OfflineModelDir)
                ? State.Settings.OfflineModelDir
                : best.Directory;
        }
    }

    protected override void OnUnmount() => _cts?.Cancel();

    protected override Node Build()
    {
        List<InstalledOfflineModel> models = InstalledOfflineModelCatalog.FindKnownLocations().ToList();
        InstalledOfflineModel? selected = models.FirstOrDefault(m => m.Directory == _selectedModelDir.Value) ?? models.FirstOrDefault();
        bool busy = _isBusy.Value;
        List<SimpleSegment> segs = _preview.Value;

        return Div(@class: "oc-page", style: "padding:18px 22px;gap:14px;", children:
        [
            Div(@class: "oc-card", style: "gap:12px;", children:
            [
                ArcUi.Row(
                    ArcUi.Text("导入音视频并本地转写", "oc-h1 oc-grow"),
                    new Badge { Variant = BadgeVariant.Default, Children = [ArcUi.Text("纯本地 CPU · 支持 3–4h 长会议")] }),
                ArcUi.Row(
                    Div(@class: "oc-grow", children:
                    [
                        ArcUi.InputField(_mediaPath.Value, v => _mediaPath.Value = v, "选择 MP4 / M4A / WAV / MP3 / MKV 文件…", disabled: busy)
                    ]),
                    ArcUi.Btn("选择文件", () => _ = PickFileAsync(), ButtonVariant.Secondary, disabled: busy, icon: ArcIcons.FolderOpen)),
                ArcUi.Row(
                    Div(@class: "oc-grow", children:
                    [
                        models.Count > 0
                            ? ArcUi.SelectOf(models, selected, m => m.DisplayName, m => _selectedModelDir.Value = m.Directory, "选择离线模型", busy)
                            : ArcUi.Text("尚未安装离线模型，请前往左侧「设置与模型」一键下载。", "oc-caption")
                    ]),
                    ArcUi.Btn("管理模型", () => State.ActivePage.Value = StudioPage.Settings, ButtonVariant.Ghost, icon: ArcIcons.Download)),
                ArcUi.Row(
                    ArcUi.SwitchField("FFmpeg anlmdn 离线降噪（实测最优 · 不改原文件）", _useAnlmdn.Value, v => _useAnlmdn.Value = v, busy),
                    ArcUi.Btn("开始转写并保存为会议", () => _ = RunAsync(selected), ButtonVariant.Primary, ControlSize.Medium,
                        disabled: busy || selected is null || string.IsNullOrWhiteSpace(_mediaPath.Value), icon: ArcIcons.Play, isLoading: busy),
                    busy ? ArcUi.Btn("取消", () => _cts?.Cancel(), ButtonVariant.Danger, icon: ArcIcons.X) : Div(),
                    ArcUi.Text(_status.Value, "oc-caption oc-grow")),
                busy ? new Progress { Value = _progress.Value, Max = 100 } : Div()
            ]),

            Div(@class: "oc-card-flush oc-grow", style: "min-height:0;", children:
            [
                Div(@class: "oc-card-head", children: [ArcUi.Text($"识别结果预览（{segs.Count} 句）", "oc-h2")]),
                Div(@class: "oc-scroll oc-col", style: "padding:12px 14px;gap:6px;", children:
                    segs.Count == 0
                        ? [ArcUi.Empty(ArcIcons.FilePlay, "等待导入文件", "支持 SenseVoice、Paraformer、FireRedASR2、FunASR-Nano 等全部本地离线模型。")]
                        : segs.Select(s => Div(@class: "oc-seg", children:
                        [
                            ArcUi.Text(s.TimeLabel, "oc-seg-time"),
                            ArcUi.Text(s.Text, cls: "oc-grow", style: "font-size:13px;line-height:1.5;")
                        ])).ToArray())
            ])
        ]);
    }

    private async Task PickFileAsync()
    {
        string? p = await AppHost.PickOpenFileAsync("选择音视频文件");
        if (!string.IsNullOrWhiteSpace(p)) _mediaPath.Value = p;
    }

    private async Task RunAsync(InstalledOfflineModel? model)
    {
        if (model is null || string.IsNullOrWhiteSpace(_mediaPath.Value) || _isBusy.Value) return;
        string path = _mediaPath.Value;
        if (!File.Exists(path)) { _status.Value = "文件不存在：" + path; return; }

        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _isBusy.Value = true;
        _progress.Value = 5;
        _preview.Value = [];
        _status.Value = "正在读取媒体信息与加载模型…";

        string? tempDenoised = null;
        try
        {
            double durationSec = 0;
            try { durationSec = (await FfmpegCli.ProbeAsync(path, cts.Token)).DurationSeconds; } catch { }

            string inputForAsr = path;
            if (_useAnlmdn.Value && FfmpegCli.FindFfmpeg() is { } ff)
            {
                _status.Value = "正在用 FFmpeg anlmdn 无损降噪预处理…";
                tempDenoised = Path.Combine(Path.GetTempPath(), $"opencap_denoise_{Guid.NewGuid():N}.wav");
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ff,
                    ArgumentList = { "-y", "-v", "error", "-i", path, "-vn", "-af", "anlmdn", "-ar", "16000", "-ac", "1", "-acodec", "pcm_s16le", tempDenoised },
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                await proc.WaitForExitAsync(cts.Token);
                if (proc.ExitCode == 0 && File.Exists(tempDenoised))
                    inputForAsr = tempDenoised;
            }

            var svc = new FileTranscriptionPreviewService();
            var collected = new List<SimpleSegment>();
            var segProgress = new Progress<FileSpeechSegment>(seg =>
            {
                collected.Add(new SimpleSegment
                {
                    StartMs = Math.Max(0, seg.StartSample * 1000 / 16_000),
                    EndMs = Math.Max(0, seg.EndSample * 1000 / 16_000),
                    Text = seg.Text
                });
                double pct = durationSec > 0
                    ? Math.Clamp(seg.EndSample / (durationSec * 16_000.0) * 100.0, 5, 98)
                    : 40;
                List<SimpleSegment> snap = collected.ToList();
                UiDispatcher.Post(() =>
                {
                    _preview.Value = snap;
                    _progress.Value = pct;
                    _status.Value = $"已识别 {snap.Count} 句…";
                });
            });
            var workProgress = new Progress<FileTranscriptionProgress>(p =>
            {
                string msg = p.Stage switch
                {
                    FileTranscriptionStage.VerifyBefore => "正在校验媒体文件…",
                    FileTranscriptionStage.LoadModel => "正在加载本地离线识别模型…",
                    FileTranscriptionStage.Transcribing => p.Total is > 0
                        ? $"正在识别（{p.Current * 100 / p.Total.Value}%）…"
                        : "正在识别…",
                    _ => "正在收尾校验…"
                };
                UiDispatcher.Post(() => _status.Value = msg);
            });

            FileTranscriptionPreview result = await svc.TranscribeWithProgressAsync(inputForAsr, model.Directory, null, segProgress, workProgress, cts.Token);

            List<SimpleSegment> finalSegs = (result.Segments ?? []).Select(s => new SimpleSegment
            {
                StartMs = Math.Max(0, s.StartSample * 1000 / 16_000),
                EndMs = Math.Max(0, s.EndSample * 1000 / 16_000),
                Text = s.Text
            }).ToList();

            string title = Path.GetFileNameWithoutExtension(path);
            MeetingMeta meta = State.Store.CreateMeeting(title, path, copyMedia: true, durationSeconds: durationSec, sourceKind: "imported");
            State.Store.SaveTranscript(meta, finalSegs);
            State.RefreshLibrary();

            _preview.Value = finalSegs;
            _progress.Value = 100;
            _status.Value = $"转写完成！共 {finalSegs.Count} 句，已保存至会议「{meta.Title}」。";
            AppHost.Toast("转写完成", $"{meta.Title}（{finalSegs.Count} 句）", ToastTone.Success);
            State.OpenMeeting(meta);
        }
        catch (OperationCanceledException) { _status.Value = "已取消转写。"; }
        catch (Exception ex) { _status.Value = "转写失败：" + ex.Message; }
        finally
        {
            if (tempDenoised is not null) { try { File.Delete(tempDenoised); } catch { } }
            _isBusy.Value = false;
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
        }
    }
}
