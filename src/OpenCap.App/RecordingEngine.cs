using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AwA.Arc;
using AwAUI.Graphics;
using AwAUI.UI;
using OpenCap.AI;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Platform.Windows;
using OpenCap.Speech;

namespace OpenCap.App.Shell;

/// <summary>
/// OpenCap 5 recording &amp; multi-pass live ASR engine:
///   - Live screen preview (idle + recording) &amp; WASAPI level meters.
///   - 5 ASR combo modes matching the original Rust pipeline:
///       off | fast (Zipformer) | balanced (Zipformer + offline 2nd-pass review + punctuation + hotwords)
///       | sentence (Silero VAD + offline model) | offline (post-record).
///   - Real-time speaker identification using already-installed CAM++ / ERes2Net via LiveVoiceprintSpeakerTagger!
///   - Smooth 120ms coalesced caption updates consumed ONLY by LiveTranscriptPanel (zero Screen 1 rebuild jitter!).
///   - Essential Windows prefs: ExcludeAppFromCapture (WDA_EXCLUDEFROMCAPTURE), cursor, denoise, gain, encoder, separate tracks.
///   - Seamless mid-recording hot-switching via chunked FFmpeg concat.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private const int PreviewMaxBytes = 640 * 360 * 4;
    private sealed record RecordedChunk(string? VideoPath, string? SysPath, string? MicPath);

    private sealed class SpeakerFanoutObserver(IRecordedAudioObserver inner, LiveVoiceprintSpeakerTagger tagger) : IRecordedAudioObserver
    {
        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            tagger.PushStereo48k(interleaved);
            inner.OnSamples(interleaved, startSample);
        }
        public void OnGap(long startSample, int frames) => inner.OnGap(startSample, frames);
        public void OnCompleted(long endSample, Exception? error) => inner.OnCompleted(endSample, error);
    }

    private readonly AppSettings _settings;
    private readonly MeetingStore _store;
    private readonly Action _onMeetingSaved;
    private readonly Action<bool, bool, string>? _onRecordingVisualState;

    private readonly WindowsScreenRecorder _screen = new();
    private readonly WasapiSystemAudioRecorder _sysAudio = new();
    private readonly WasapiMicrophoneRecorder _micAudio = new();

    private readonly byte[] _bgraBuffer = new byte[PreviewMaxBytes];
    private readonly byte[] _rgbaBuffer = new byte[PreviewMaxBytes];
    private readonly UiTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Stopwatch _elapsed = new();
    private readonly ConcurrentDictionary<string, SimpleSegment> _liveMap = new();
    private readonly ConcurrentDictionary<string, string> _liveStateMap = new();
    private readonly List<RecordedChunk> _chunks = [];
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private IScreenPreviewSession? _previewSession;
    private IAudioLevelMonitorSession? _sysMonitor;
    private IAudioLevelMonitorSession? _micMonitor;
    private IScreenRecordingSession? _screenSession;
    private IAudioRecordingSession? _sysSession;
    private IAudioRecordingSession? _micSession;
    private ILiveTranscriptionSession? _sysAsr;
    private ILiveTranscriptionSession? _micAsr;
    private LiveVoiceprintSpeakerTagger? _sysSpeakerTagger;
    private LiveVoiceprintSpeakerTagger? _micSpeakerTagger;

    private string? _stagingDir;
    private string? _curVideoPath;
    private string? _curSysPath;
    private string? _curMicPath;
    private int _chunkIndex;
    private long _chunkStartOffsetMs;
    private DateTime _startedAt;
    private int _liveDirty;
    private bool _visible;
    private bool _switching;
    private bool _disposed;

    public State<int> Mode { get; } = new(0);
    public State<IReadOnlyList<ScreenRecordingTarget>> Targets { get; } = new([]);
    public State<ScreenRecordingTarget?> SelectedTarget { get; } = new((ScreenRecordingTarget?)null);
    public State<ImageSource?> PreviewFrame { get; } = new((ImageSource?)null);
    public State<string> PreviewError { get; } = new("");
    public State<string> Status { get; } = new("");
    public State<bool> IsRecording { get; } = new(false);
    public State<bool> IsPaused { get; } = new(false);
    public State<bool> IsBusy { get; } = new(false);
    public State<string> DurationText { get; } = new("00:00");
    public State<double> SystemLevel { get; } = new(0);
    public State<double> MicLevel { get; } = new(0);
    public State<string> SystemLevelText { get; } = new("静音");
    public State<string> MicLevelText { get; } = new("静音");
    public State<List<SimpleSegment>> LiveSegments { get; } = new([]);
    public State<Dictionary<string, string>> LiveBadges { get; } = new([]);
    public State<string> LiveSummary { get; } = new("");
    public State<string> LiveStatus { get; } = new("已就绪");
    public State<string> PipelineDetail { get; } = new("");
    public State<string> ActiveModelSummary { get; } = new("");
    public State<MeetingMeta?> LastSavedMeeting { get; } = new((MeetingMeta?)null);
    public State<int> SwitchCount { get; } = new(0);

    public string RegionX { get; set; } = "0";
    public string RegionY { get; set; } = "0";
    public string RegionWidth { get; set; } = "1280";
    public string RegionHeight { get; set; } = "720";
    public string MeetingNotes { get; set; } = "";

    public RecordingEngine(AppSettings settings, MeetingStore store, Action onMeetingSaved, Action<bool, bool, string>? onRecordingVisualState = null)
    {
        _settings = settings;
        _store = store;
        _onMeetingSaved = onMeetingSaved;
        _onRecordingVisualState = onRecordingVisualState;
        _timer.Tick += OnTick;
        ApplyHardwarePreferences();
        UpdateLiveStatusText();
    }

    public Task<IReadOnlyList<AudioDevice>> GetSystemDevicesAsync() => _sysAudio.GetDevicesAsync();
    public Task<IReadOnlyList<AudioDevice>> GetMicrophoneDevicesAsync() => _micAudio.GetDevicesAsync();

    public void OnAsrModeChanged()
    {
        UpdateLiveStatusText();
        if (IsRecording.Value)
            _ = SwitchActiveSourcesAsync("已切换识别组合（无缝衔接不丢内容）");
    }

    public void ApplyHardwarePreferences()
    {
        _screen.IncludeCursor = _settings.IncludeCursor;
        _micAudio.MicrophoneDenoiseEnabled = _settings.MicrophoneDenoise;
        _sysAudio.SystemAudioGain = Math.Clamp(_settings.SystemAudioGain, 0.1f, 3.0f);
        _sysAudio.RequestedDeviceId = NullIfEmpty(_settings.SystemAudioDeviceId);
        _micAudio.RequestedDeviceId = NullIfEmpty(_settings.MicrophoneDeviceId);
        UpdateLiveStatusText();
    }

    public void SetViewVisible(bool visible)
    {
        if (_disposed) return;
        _visible = visible;
        if (visible)
        {
            SyncPreviewNow();
            SyncAudioMonitors();
            _timer.Start();
        }
        else if (!IsRecording.Value)
        {
            _timer.Stop();
            StopIdlePreview();
            StopAudioMonitors();
        }
    }

    public void SetMode(int mode)
    {
        int clamped = Math.Clamp(mode, 0, 3);
        if (Mode.Value == clamped) return;
        Mode.Value = clamped;
        PreviewFrame.Value = null;
        PreviewError.Value = "";
        _ = RefreshTargetsAsync(hotSwitchIfRecording: true);
    }

    public void SelectTarget(ScreenRecordingTarget target)
    {
        bool changed = SelectedTarget.Value?.Id != target.Id;
        SelectedTarget.Value = target;
        PreviewError.Value = "";
        if (IsRecording.Value && changed && Mode.Value != 3)
            _ = SwitchActiveSourcesAsync($"已切换画面至「{target.Label}」");
        else
            SyncPreviewNow();
    }

    public async Task RefreshTargetsAsync(bool hotSwitchIfRecording = false)
    {
        int mode = Mode.Value;
        if (mode == 3)
        {
            Targets.Value = [];
            SelectedTarget.Value = null;
            if (IsRecording.Value && hotSwitchIfRecording)
                await SwitchActiveSourcesAsync("已切换为纯音频模式（关闭画面）");
            else
                StopIdlePreview();
            return;
        }
        try
        {
            IReadOnlyList<ScreenRecordingTarget> list = mode == 1
                ? await _screen.GetWindowsAsync()
                : await _screen.GetDisplaysAsync();
            Targets.Value = list;
            ScreenRecordingTarget? cur = SelectedTarget.Value;
            SelectedTarget.Value = cur is not null && list.Any(t => t.Id == cur.Id)
                ? list.First(t => t.Id == cur.Id)
                : list.FirstOrDefault();

            if (IsRecording.Value && hotSwitchIfRecording)
                await SwitchActiveSourcesAsync(mode == 1 ? "已切换到窗口录制" : "已切换到屏幕录制");
            else
                SyncPreviewNow();
        }
        catch (Exception ex) { PreviewError.Value = ex.Message; }
    }

    public void SyncPreviewNow()
    {
        if (_disposed) return;
        if (IsRecording.Value)
        {
            StopIdlePreview();
            if (_screenSession is IScreenFrameTelemetry tel)
                tel.PreviewEnabled = _visible && _settings.ShowPreview && Mode.Value != 3;
            return;
        }
        if (!_visible || !_settings.ShowPreview || Mode.Value == 3 || SelectedTarget.Value is not { } target)
        {
            StopIdlePreview();
            return;
        }
        StopIdlePreview();
        try
        {
            ScreenRecordingRegion? region = Mode.Value == 2 ? ParseRegion(target) : null;
            _previewSession = _screen.StartPreview(target.Id, region);
            PreviewError.Value = "";
        }
        catch (Exception ex) { PreviewError.Value = ex.Message; }
    }

    public void SyncAudioMonitors()
    {
        if (_disposed) return;
        ApplyHardwarePreferences();
        if (IsRecording.Value)
        {
            _ = SwitchActiveSourcesAsync("已实时更新音源开关");
            return;
        }
        if (!_visible)
        {
            StopAudioMonitors();
            return;
        }
        if (_settings.IncludeSystemAudio)
        {
            if (_sysMonitor is null)
            {
                try { _sysMonitor = _sysAudio.StartLevelMonitor(NullIfEmpty(_settings.SystemAudioDeviceId)); }
                catch (Exception ex) { SystemLevelText.Value = ex.Message.Length > 10 ? "无设备" : ex.Message; }
            }
        }
        else { _sysMonitor?.Dispose(); _sysMonitor = null; SystemLevel.Value = 0; SystemLevelText.Value = "已关闭"; }

        if (_settings.IncludeMicrophone)
        {
            if (_micMonitor is null)
            {
                try { _micMonitor = _micAudio.StartLevelMonitor(NullIfEmpty(_settings.MicrophoneDeviceId)); }
                catch (Exception ex) { MicLevelText.Value = ex.Message.Length > 10 ? "无设备" : ex.Message; }
            }
        }
        else { _micMonitor?.Dispose(); _micMonitor = null; MicLevel.Value = 0; MicLevelText.Value = "已关闭"; }
    }

    public async Task StartAsync()
    {
        if (IsRecording.Value || IsBusy.Value) return;
        int mode = Mode.Value;
        bool recordVideo = mode != 3;
        bool recordSys = _settings.IncludeSystemAudio;
        bool recordMic = _settings.IncludeMicrophone;

        if (!recordVideo && !recordSys && !recordMic)
        {
            Status.Value = "请至少开启画面、系统声音或麦克风中的一项。";
            return;
        }
        if (recordVideo && SelectedTarget.Value is null)
        {
            Status.Value = "请先选择录屏显示器或窗口。";
            return;
        }

        IsBusy.Value = true;
        Status.Value = "正在启动录制与本地识别引擎…";
        StopIdlePreview();
        StopAudioMonitors();
        ApplyHardwarePreferences();

        if (_settings.ExcludeAppFromCapture && recordVideo)
            DesktopTrayController.ApplyCaptureExclusion(true);

        string stage = Path.Combine(Path.GetTempPath(), "OpenCap_Rec_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(stage);
        _stagingDir = stage;
        _chunks.Clear();
        _chunkIndex = 0;
        _chunkStartOffsetMs = 0;
        _liveMap.Clear();
        _liveStateMap.Clear();
        LiveSegments.Value = [];
        LiveBadges.Value = [];
        LiveSummary.Value = "";
        MeetingNotes = "";
        SwitchCount.Value = 0;
        _startedAt = DateTime.Now;

        try
        {
            await _sessionGate.WaitAsync();
            try { await StartChunkAsync(stage, recordVideo, recordSys, recordMic); }
            finally { _sessionGate.Release(); }

            _elapsed.Restart();
            IsPaused.Value = false;
            IsRecording.Value = true;
            _onRecordingVisualState?.Invoke(true, false, "00:00");
            Status.Value = recordVideo ? "正在录制音视频（支持录中热切窗口与音源）" : "正在纯音频录音（支持录中切回视频）";
            AppHost.Toast("已开始录制", _settings.ExcludeAppFromCapture ? "已隐藏本应用防入镜 · 任务栏与托盘图标已变红。" : "任务栏与托盘图标已变红。", ToastTone.Success);
            _timer.Start();
        }
        catch (Exception ex)
        {
            DesktopTrayController.ApplyCaptureExclusion(false);
            Status.Value = "启动录制失败：" + ex.Message;
            AppHost.Toast("启动录制失败", ex.Message, ToastTone.Danger);
            await AbortSessionsAsync();
        }
        finally { IsBusy.Value = false; }
    }

    public async Task SwitchActiveSourcesAsync(string reason)
    {
        if (!IsRecording.Value || _switching || _stagingDir is not { } stage) return;
        bool recordVideo = Mode.Value != 3 && SelectedTarget.Value is not null;
        bool recordSys = _settings.IncludeSystemAudio;
        bool recordMic = _settings.IncludeMicrophone;
        if (!recordVideo && !recordSys && !recordMic)
        {
            Status.Value = "录制中至少需保留画面、系统声或麦克风之一；未切换。";
            return;
        }
        _switching = true;
        Status.Value = "正在切换录制源…";
        await _sessionGate.WaitAsync();
        try
        {
            if (!IsRecording.Value) return;
            await CloseCurrentChunkAsync();
            _chunkStartOffsetMs = (long)_elapsed.Elapsed.TotalMilliseconds;
            if (_settings.ExcludeAppFromCapture && recordVideo)
                DesktopTrayController.ApplyCaptureExclusion(true);
            else if (!recordVideo)
                DesktopTrayController.ApplyCaptureExclusion(false);
            await StartChunkAsync(stage, recordVideo, recordSys, recordMic);
            SwitchCount.Value++;
            Status.Value = $"{reason}（第 {SwitchCount.Value + 1} 段）";
        }
        catch (Exception ex) { Status.Value = "切换录制源失败：" + ex.Message; }
        finally { _sessionGate.Release(); _switching = false; }
    }

    private async Task StartChunkAsync(string stage, bool recordVideo, bool recordSys, bool recordMic)
    {
        int idx = ++_chunkIndex;
        _curVideoPath = null; _curSysPath = null; _curMicPath = null;

        int fps = _settings.QualityPreset switch { "compact" => 10, "quality" => 30, _ => Math.Clamp(_settings.Fps, 10, 30) };
        VideoEncoderPreference encPref = _settings.VideoEncoderPreference switch
        {
            "hardware" => VideoEncoderPreference.HardwareOnly,
            "software" => VideoEncoderPreference.SoftwareOnly,
            _ => VideoEncoderPreference.Automatic
        };

        if (recordVideo && SelectedTarget.Value is { } target)
        {
            _curVideoPath = Path.Combine(stage, $"v_{idx:D3}.mp4");
            ScreenRecordingRegion? region = Mode.Value == 2 ? ParseRegion(target) : null;
            _screenSession = region is not null
                ? await _screen.StartRegionAsync(target.Id, _curVideoPath, fps, region, encPref)
                : await _screen.StartAsync(target.Id, _curVideoPath, fps, encPref);
            if (_screenSession is IScreenFrameTelemetry tel)
                tel.PreviewEnabled = _visible && _settings.ShowPreview;
        }

        string asrMode = _settings.AsrMode;
        bool useLive = asrMode is "fast" or "balanced" or "sentence";
        bool useReview = asrMode == "balanced";
        InstalledPunctuationModel? punctModel = _settings.EnableLivePunctuation
            ? OfflinePunctuation.FindKnownLocations().FirstOrDefault()
            : null;
        InstalledOfflineModel? reviewModel = (useReview || asrMode == "sentence") ? ResolveOfflineModel() : null;
        InstalledSpeakerModels? speakerModel = _settings.EnableLiveSpeakerTag
            ? ResolveSpeakerModel()
            : null;

        (InstalledOnlineModel? sysOnline, InstalledOnlineModel? micOnline) = ResolveLiveModels(recordSys, recordMic);
        var activeDesc = new List<string>();
        long offsetMs = _chunkStartOffsetMs;

        if (recordSys)
        {
            _curSysPath = Path.Combine(stage, $"sys_{idx:D3}.m4a");
            if (useLive)
            {
                try
                {
                    if (speakerModel is not null)
                        _sysSpeakerTagger = new LiveVoiceprintSpeakerTagger(speakerModel, threshold: 0.56f, prefix: recordMic ? "对方·" : "说话人 ");
                    var prog = new Progress<LiveTranscriptionUpdate>(u =>
                        OnLiveUpdate($"sys{idx}", recordMic ? "对方" : "", offsetMs, u, _sysSpeakerTagger));
                    _sysAsr = await CreateLiveSessionAsync(asrMode, sysOnline, reviewModel, punctModel, useReview,
                        Path.Combine(stage, $"rev_sys_{idx:D3}"), "system", prog);
                    if (_sysAsr is not null)
                    {
                        IRecordedAudioObserver obs = _sysSpeakerTagger is not null
                            ? new SpeakerFanoutObserver(_sysAsr, _sysSpeakerTagger)
                            : _sysAsr;
                        _sysSession = await _sysAudio.StartAsync(_curSysPath, obs);
                        activeDesc.Add("系统声");
                    }
                    else _sysSession = await _sysAudio.StartAsync(_curSysPath);
                }
                catch (Exception ex)
                {
                    LiveStatus.Value = "系统声识别异常：" + ex.Message;
                    _sysAsr?.Dispose(); _sysAsr = null;
                    _sysSpeakerTagger?.Dispose(); _sysSpeakerTagger = null;
                    _sysSession = await _sysAudio.StartAsync(_curSysPath);
                }
            }
            else _sysSession = await _sysAudio.StartAsync(_curSysPath);
        }

        if (recordMic)
        {
            _curMicPath = Path.Combine(stage, $"mic_{idx:D3}.m4a");
            if (useLive)
            {
                try
                {
                    // FIXED: ALWAYS attach voiceprint tagger to microphone too (even when system audio is on!),
                    // so playing someone else's voice through a phone into the mic separates into 我/麦·2 instead of always "我"!
                    if (speakerModel is not null)
                        _micSpeakerTagger = new LiveVoiceprintSpeakerTagger(speakerModel, threshold: 0.60f, prefix: recordSys ? "麦·" : "说话人 ");
                    var prog = new Progress<LiveTranscriptionUpdate>(u =>
                        OnLiveUpdate($"mic{idx}", recordSys ? "麦·1" : "", offsetMs, u, _micSpeakerTagger));
                    // Avoid loading a second heavy review model on mic if sys already has one; mic uses crisp streaming + punct + hotwords!
                    bool micReview = useReview && !recordSys;
                    _micAsr = await CreateLiveSessionAsync(asrMode == "sentence" && recordSys ? "fast" : asrMode,
                        micOnline, micReview || (asrMode == "sentence" && !recordSys) ? reviewModel : null,
                        punctModel, micReview, Path.Combine(stage, $"rev_mic_{idx:D3}"), "microphone", prog);
                    if (_micAsr is not null)
                    {
                        IRecordedAudioObserver obs = _micSpeakerTagger is not null
                            ? new SpeakerFanoutObserver(_micAsr, _micSpeakerTagger)
                            : _micAsr;
                        _micSession = await _micAudio.StartAsync(_curMicPath, obs);
                        activeDesc.Add("麦克风");
                    }
                    else _micSession = await _micAudio.StartAsync(_curMicPath);
                }
                catch (Exception ex)
                {
                    LiveStatus.Value = "麦克风识别异常：" + ex.Message;
                    _micAsr?.Dispose(); _micAsr = null;
                    _micSpeakerTagger?.Dispose(); _micSpeakerTagger = null;
                    _micSession = await _micAudio.StartAsync(_curMicPath);
                }
            }
            else _micSession = await _micAudio.StartAsync(_curMicPath);
        }

        if (activeDesc.Count > 0)
        {
            string modeTag = asrMode switch { "balanced" => "流式+二遍精校", "sentence" => "逐句高精", _ => "极速流式" };
            string spkTag = (_sysSpeakerTagger is not null || _micSpeakerTagger is not null) ? " · 声纹分人" : "";
            LiveStatus.Value = $"● {modeTag}（{string.Join("+", activeDesc)}）{spkTag}";
        }
        else UpdateLiveStatusText();
    }

    private async Task<ILiveTranscriptionSession?> CreateLiveSessionAsync(
        string mode,
        InstalledOnlineModel? onlineModel,
        InstalledOfflineModel? offlineModel,
        InstalledPunctuationModel? punctModel,
        bool enableReview,
        string evidenceBasePath,
        string sourceName,
        IProgress<LiveTranscriptionUpdate> progress)
    {
        if (mode == "sentence" && offlineModel is not null)
        {
            return await LiveSentenceTranscriber.CreateAsync(
                new LiveSentenceOptions(offlineModel, "auto", _settings.EnableLivePunctuation, punctModel),
                progress);
        }
        if (onlineModel is null) return null;

        LiveReviewOptions? reviewOpts = null;
        if (enableReview && offlineModel is not null)
        {
            reviewOpts = new LiveReviewOptions(
                offlineModel,
                evidenceBasePath,
                Language: "auto",
                PunctuationRequested: _settings.EnableLivePunctuation,
                PunctuationModel: punctModel,
                EvidenceQuotaBytes: 512L * 1024 * 1024,
                MediaDestination: evidenceBasePath + ".media",
                SourceName: sourceName,
                RequestedRecognitionMode: "online_with_review");
        }
        var opts = new LiveTranscriptionOptions(
            Review: reviewOpts,
            PunctuationRequested: _settings.EnableLivePunctuation && punctModel is not null,
            PunctuationModel: punctModel,
            Hotwords: _settings.Hotwords ?? "");
        return await LiveAudioTranscriber.CreateConfiguredAsync(onlineModel, opts, progress);
    }

    private async Task CloseCurrentChunkAsync()
    {
        string? vPath = null, sPath = null, mPath = null;
        if (_screenSession is { } sc)
        {
            ScreenRecordingResult sr = await sc.StopAsync();
            vPath = sr.Saved ? (sr.Path ?? _curVideoPath) : null;
            _screenSession = null;
        }
        if (_sysSession is { } ss)
        {
            AudioRecordingResult ar = await ss.StopAsync();
            sPath = ar.Saved ? (ar.Path ?? _curSysPath) : null;
            _sysSession = null;
        }
        if (_micSession is { } ms)
        {
            AudioRecordingResult ar = await ms.StopAsync();
            mPath = ar.Saved ? (ar.Path ?? _curMicPath) : null;
            _micSession = null;
        }
        if (_sysAsr is not null) { try { await _sysAsr.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { } _sysAsr.Dispose(); _sysAsr = null; }
        if (_micAsr is not null) { try { await _micAsr.Completion.WaitAsync(TimeSpan.FromSeconds(5)); } catch { } _micAsr.Dispose(); _micAsr = null; }
        _sysSpeakerTagger?.Dispose(); _sysSpeakerTagger = null;
        _micSpeakerTagger?.Dispose(); _micSpeakerTagger = null;

        if (!string.IsNullOrWhiteSpace(vPath) || !string.IsNullOrWhiteSpace(sPath) || !string.IsNullOrWhiteSpace(mPath))
            _chunks.Add(new RecordedChunk(vPath, sPath, mPath));
        _curVideoPath = _curSysPath = _curMicPath = null;
    }

    public void TogglePause()
    {
        if (!IsRecording.Value) return;
        bool next = !IsPaused.Value;
        try
        {
            if (next)
            {
                if (_screenSession?.CanPause == true) _screenSession.Pause();
                if (_sysSession?.CanPause == true) _sysSession.Pause();
                if (_micSession?.CanPause == true) _micSession.Pause();
                _elapsed.Stop();
            }
            else
            {
                if (_screenSession?.CanPause == true) _screenSession.Resume();
                if (_sysSession?.CanPause == true) _sysSession.Resume();
                if (_micSession?.CanPause == true) _micSession.Resume();
                _elapsed.Start();
            }
            IsPaused.Value = next;
            _onRecordingVisualState?.Invoke(true, next, DurationText.Value);
            Status.Value = next ? "已暂停录制。" : "已恢复录制。";
        }
        catch (Exception ex) { Status.Value = "暂停/继续失败：" + ex.Message; }
    }

    public async Task<MeetingMeta?> StopAsync()
    {
        if (!IsRecording.Value || IsBusy.Value) return null;
        IsBusy.Value = true;
        Status.Value = "正在停止并封装会议文件…";
        _elapsed.Stop();

        try
        {
            await _sessionGate.WaitAsync();
            try { await CloseCurrentChunkAsync(); }
            finally { _sessionGate.Release(); }

            IsRecording.Value = false;
            IsPaused.Value = false;
            DesktopTrayController.ApplyCaptureExclusion(false);
            _onRecordingVisualState?.Invoke(false, false, "00:00");

            string stage = _stagingDir ?? Path.GetTempPath();
            var finalChunkFiles = new List<string>();
            bool anyVideo = _chunks.Any(c => !string.IsNullOrWhiteSpace(c.VideoPath) && File.Exists(c.VideoPath));

            for (int i = 0; i < _chunks.Count; i++)
            {
                RecordedChunk c = _chunks[i];
                bool hasSys = !string.IsNullOrWhiteSpace(c.SysPath) && File.Exists(c.SysPath) && new FileInfo(c.SysPath).Length > 0;
                bool hasMic = !string.IsNullOrWhiteSpace(c.MicPath) && File.Exists(c.MicPath) && new FileInfo(c.MicPath).Length > 0;
                bool hasVid = !string.IsNullOrWhiteSpace(c.VideoPath) && File.Exists(c.VideoPath) && new FileInfo(c.VideoPath).Length > 0;

                string? chunkAudio = null;
                if (hasSys && hasMic && FfmpegCli.IsAvailable)
                {
                    string mixed = Path.Combine(stage, $"mix_{i:D3}.m4a");
                    await FfmpegCli.MixAudioAsync(c.SysPath!, c.MicPath!, mixed);
                    chunkAudio = mixed;
                }
                else if (hasSys) chunkAudio = c.SysPath;
                else if (hasMic) chunkAudio = c.MicPath;

                if (hasVid && chunkAudio is not null && FfmpegCli.IsAvailable)
                {
                    string muxed = Path.Combine(stage, $"seg_{i:D3}.mp4");
                    await FfmpegCli.MuxVideoAudioAsync(c.VideoPath!, chunkAudio, muxed);
                    finalChunkFiles.Add(muxed);
                }
                else if (hasVid) finalChunkFiles.Add(c.VideoPath!);
                else if (chunkAudio is not null)
                {
                    if (anyVideo && FfmpegCli.IsAvailable)
                    {
                        string padded = Path.Combine(stage, $"seg_{i:D3}.mp4");
                        await FfmpegCli.PadAudioToVideoAsync(chunkAudio, padded);
                        finalChunkFiles.Add(padded);
                    }
                    else finalChunkFiles.Add(chunkAudio);
                }
            }

            string? finalMedia = null;
            if (finalChunkFiles.Count == 1) finalMedia = finalChunkFiles[0];
            else if (finalChunkFiles.Count > 1 && FfmpegCli.IsAvailable)
            {
                Status.Value = $"正在用 FFmpeg 拼接 {finalChunkFiles.Count} 段录制…";
                finalMedia = Path.Combine(stage, anyVideo ? "final.mp4" : "final.m4a");
                await FfmpegCli.ConcatMediaAsync(finalChunkFiles, finalMedia);
            }

            double durationSec = _elapsed.Elapsed.TotalSeconds;
            if (finalMedia is not null && FfmpegCli.IsAvailable)
            {
                try { durationSec = Math.Max(durationSec, (await FfmpegCli.ProbeAsync(finalMedia)).DurationSeconds); } catch { }
            }

            string title = $"会议 {_startedAt:MM-dd HH:mm}";
            MeetingMeta meta = _store.CreateMeeting(title, finalMedia, copyMedia: false, durationSeconds: durationSec, sourceKind: "recording");

            // Optionally preserve separate system/mic tracks inside meeting folder
            if (_settings.SaveSeparateAudio)
            {
                string? firstSys = _chunks.Select(c => c.SysPath).FirstOrDefault(p => p is not null && File.Exists(p));
                string? firstMic = _chunks.Select(c => c.MicPath).FirstOrDefault(p => p is not null && File.Exists(p));
                if (firstSys is not null) File.Copy(firstSys, Path.Combine(meta.FolderPath, "system.m4a"), overwrite: true);
                if (firstMic is not null) File.Copy(firstMic, Path.Combine(meta.FolderPath, "microphone.m4a"), overwrite: true);
            }

            List<SimpleSegment> segs = _liveMap.Values.OrderBy(s => s.StartMs).ToList();
            if (segs.Count > 0) _store.SaveTranscript(meta, segs);
            if (!string.IsNullOrWhiteSpace(MeetingNotes)) _store.SaveNotes(meta, MeetingNotes);
            if (!string.IsNullOrWhiteSpace(LiveSummary.Value)) _store.SaveSummary(meta, LiveSummary.Value);

            // Optional Rust-style full-context AI correction pass after recording stops!
            if (_settings.AutoAiCorrectionAfterStop && segs.Count > 0)
            {
                Status.Value = "正在进行录后全文上下文 AI 校对…";
                try
                {
                    await AiTranscriptCorrector.CorrectAsync(_settings, segs);
                    _store.SaveTranscript(meta, segs);
                }
                catch { /* Keep verified local transcript intact on AI error */ }
            }

            TryDeleteDir(stage);
            _stagingDir = null;
            _chunks.Clear();
            LastSavedMeeting.Value = meta;
            Status.Value = $"已保存：{meta.Title}（{meta.DurationLabel}，{segs.Count} 句字幕）";
            DurationText.Value = "00:00";
            UpdateLiveStatusText();
            _onMeetingSaved();
            return meta;
        }
        catch (Exception ex)
        {
            Status.Value = "保存录制失败：" + ex.Message;
            IsRecording.Value = false;
            IsPaused.Value = false;
            DesktopTrayController.ApplyCaptureExclusion(false);
            _onRecordingVisualState?.Invoke(false, false, "00:00");
            return null;
        }
        finally
        {
            IsBusy.Value = false;
            if (_visible) { SyncPreviewNow(); SyncAudioMonitors(); }
        }
    }

    public async Task GenerateLiveSummaryAsync()
    {
        List<SimpleSegment> segs = LiveSegments.Value;
        if (segs.Count == 0) return;
        AiProfile prof = _settings.EnsureActiveAiProfile();
        if (string.IsNullOrWhiteSpace(prof.ApiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
        {
            LiveStatus.Value = "请先在「设置与模型 → AI 服务」配置 API 地址与 Key。";
            return;
        }
        LiveStatus.Value = $"正在用 {prof.Name} ({prof.Model}) 生成纪要…";
        try
        {
            string text = string.Join("\n", segs.Select(s => $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"));
            if (text.Length > 80_000) text = text[^80_000..];
            var client = new AiStreamClient();
            AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? AiProtocol.Responses : AiProtocol.Anthropic;
            var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);
            var sb = new System.Text.StringBuilder();
            string res = await client.GenerateAsync(conn, prof.ApiKey,
                "你是实时会议助手，请基于当前转录片段整理简洁的 Markdown 阶段性纪要（议题要点 + 暂定待办）。",
                text,
                delta =>
                {
                    sb.Append(delta);
                    string snap = sb.ToString();
                    UiDispatcher.Post(() => LiveSummary.Value = snap);
                });
            LiveSummary.Value = res;
            LiveStatus.Value = "阶段性纪要已更新。";
        }
        catch (Exception ex) { LiveStatus.Value = "AI 纪要失败：" + ex.Message; }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        if (IsRecording.Value)
        {
            TimeSpan ts = _elapsed.Elapsed;
            string fmt = ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
            if (DurationText.Value != fmt)
            {
                DurationText.Value = fmt;
                _onRecordingVisualState?.Invoke(true, IsPaused.Value, fmt);
            }
        }

        // Coalesced smooth 120ms caption flush (updates ONLY LiveTranscriptPanel!)
        if (Interlocked.Exchange(ref _liveDirty, 0) != 0)
        {
            LiveSegments.Value = _liveMap.Values.OrderBy(s => s.StartMs).ToList();
            LiveBadges.Value = new Dictionary<string, string>(_liveStateMap);
        }

        if (_visible)
        {
            if (IsRecording.Value)
            {
                if (_sysSession is { } ss) ApplyMeter(ss.InputLevel, SystemLevel, SystemLevelText);
                if (_micSession is { } ms) ApplyMeter(ms.InputLevel, MicLevel, MicLevelText);
            }
            else
            {
                if (_sysMonitor is { } sm) ApplyMeter(sm.InputLevel, SystemLevel, SystemLevelText);
                if (_micMonitor is { } mm) ApplyMeter(mm.InputLevel, MicLevel, MicLevelText);
            }

            if (_settings.ShowPreview && Mode.Value != 3)
                PollPreviewFrame();
        }
    }

    private void PollPreviewFrame()
    {
        ScreenPreviewInfo info = default;
        bool hasFrame = false;
        if (IsRecording.Value)
        {
            if (_screenSession is IScreenFrameTelemetry tel && tel.TryCopyPreview(_bgraBuffer, out info)) hasFrame = true;
        }
        else if (_previewSession is { } prev)
        {
            if (prev.TryCopyPreview(_bgraBuffer, out info)) hasFrame = true;
            else if (!string.IsNullOrWhiteSpace(prev.Error) && PreviewError.Value != prev.Error) PreviewError.Value = prev.Error;
        }
        if (!hasFrame || info.Width <= 0 || info.Height <= 0 || info.Stride < info.Width * 4) return;
        int w = info.Width, h = info.Height, rowBytes = w * 4;
        if (rowBytes * h > _rgbaBuffer.Length || info.Stride * (h - 1) + rowBytes > _bgraBuffer.Length) return;
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * info.Stride, dstRow = y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4, di = dstRow + x * 4;
                _rgbaBuffer[di] = _bgraBuffer[si + 2];
                _rgbaBuffer[di + 1] = _bgraBuffer[si + 1];
                _rgbaBuffer[di + 2] = _bgraBuffer[si];
                _rgbaBuffer[di + 3] = 255;
            }
        }
        byte[] copy = new byte[rowBytes * h];
        Buffer.BlockCopy(_rgbaBuffer, 0, copy, 0, copy.Length);
        PreviewFrame.Value = ImageSource.FromBitmap(Bitmap.FromRgbaUnpremultiplied(copy, new AwAUI.PixelSize(w, h)));
        if (!string.IsNullOrEmpty(PreviewError.Value)) PreviewError.Value = "";
    }

    private void OnLiveUpdate(string track, string defaultSpeaker, long baseOffsetMs, LiveTranscriptionUpdate u, LiveVoiceprintSpeakerTagger? tagger)
    {
        string text = u.Text?.Trim() ?? "";
        long durMs = Math.Max(0, (u.EndSample - u.StartSample) * 1000 / 48_000);
        if (IsJunkHallucination(text, durMs)) return;
        string key = $"{track}:{u.Id}";
        string existingSpeaker = _liveMap.TryGetValue(key, out SimpleSegment? prev) && !string.IsNullOrEmpty(prev.Speaker)
            ? prev.Speaker : defaultSpeaker;

        var seg = new SimpleSegment
        {
            Id = key,
            StartMs = Math.Max(0, baseOffsetMs + u.StartSample * 1000 / 48_000),
            EndMs = Math.Max(0, baseOffsetMs + u.EndSample * 1000 / 48_000),
            Speaker = existingSpeaker,
            Text = text
        };
        _liveMap[key] = seg;
        _liveStateMap[key] = u.Review?.State switch
        {
            "pending" => "二遍校对中…",
            "pending_verification" or "pending_source" => "二遍精校 ✓",
            _ => u.Finalized ? "已定稿" : "识别中…"
        };
        Volatile.Write(ref _liveDirty, 1);

        // Real-time voiceprint speaker identification on finalized utterances (zero blocking!)
        if (u.Finalized && tagger is not null && u.EndSample - u.StartSample >= 48_000 * 8 / 10)
        {
            long sSample = u.StartSample, eSample = u.EndSample;
            _ = Task.Run(() =>
            {
                try
                {
                    string? spk = tagger.IdentifyUtterance(sSample, eSample);
                    if (!string.IsNullOrEmpty(spk) && _liveMap.TryGetValue(key, out SimpleSegment? cur))
                    {
                        cur.Speaker = spk;
                        Volatile.Write(ref _liveDirty, 1);
                    }
                }
                catch { }
            });
        }
    }

    private (InstalledOnlineModel? SysModel, InstalledOnlineModel? MicModel) ResolveLiveModels(bool recordSys, bool recordMic)
    {
        if (_settings.AsrMode is "off" or "offline") return (null, null);
        IReadOnlyList<InstalledOnlineModel> found = InstalledOnlineModelCatalog.FindKnownLocations();
        if (found.Count == 0) return (null, null);
        InstalledOnlineModel primary = !string.IsNullOrWhiteSpace(_settings.OnlineModelDir)
            ? (found.FirstOrDefault(m => string.Equals(m.Directory, _settings.OnlineModelDir, StringComparison.OrdinalIgnoreCase)) ?? found[0])
            // Benchmark on muffled meeting audio: Zipformer Light (1.52s) beat Standard (4.45s) on BOTH speed & recall!
            : (found.FirstOrDefault(m => m.Kind == OnlineModelKind.Light) ?? found[0]);
        InstalledOnlineModel light = found.FirstOrDefault(m => m.Kind == OnlineModelKind.Light) ?? primary;
        return (recordSys ? primary : null, recordMic ? (recordSys ? light : primary) : null);
    }

    private InstalledOfflineModel? ResolveOfflineModel()
    {
        IReadOnlyList<InstalledOfflineModel> found = InstalledOfflineModelCatalog.FindKnownLocations();
        if (found.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_settings.ReviewModelDir))
        {
            InstalledOfflineModel? pref = found.FirstOrDefault(m => string.Equals(m.Directory, _settings.ReviewModelDir, StringComparison.OrdinalIgnoreCase));
            if (pref is not null) return pref;
        }
        // Default per user & benchmark: SenseVoice INT8 (fastest 2.2s/30s, built-in native punctuation, zero silence spam with VAD!)
        return found.FirstOrDefault(m => m.DisplayName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase))
            ?? found.FirstOrDefault(m => m.DisplayName.Contains("Paraformer", StringComparison.OrdinalIgnoreCase))
            ?? found[0];
    }

    private static bool IsJunkHallucination(string text, long durMs)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        // Drop pure punctuation / dots
        bool hasWordChar = text.Any(c => char.IsLetterOrDigit(c));
        if (!hasWordChar) return true;
        string lower = text.Trim().Trim('.', '。', ',', '，', '!', '！', '?', '？', ' ').ToLowerInvariant();
        if (lower is "oah" or "oa" or "oh" or "uh" or "ah" or "um" or "hmm" or "e" or "a")
            return true;
        if (durMs < 450 && lower is "啊" or "呃" or "嗯" or "哦" or "噢")
            return true;
        return false;
    }

    private InstalledSpeakerModels? ResolveSpeakerModel()
    {
        IReadOnlyList<InstalledSpeakerModels> found = OfflineSpeakerAnalyzer.FindKnownLocations();
        if (found.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_settings.SpeakerModelDir))
        {
            InstalledSpeakerModels? pref = found.FirstOrDefault(m => string.Equals(m.Directory, _settings.SpeakerModelDir, StringComparison.OrdinalIgnoreCase));
            if (pref is not null) return pref;
        }
        return found.FirstOrDefault(m => m.Kind == SpeakerModelKind.CamPlusZh) ?? found[0];
    }

    private void UpdateLiveStatusText()
    {
        InstalledOnlineModel? onM = ResolveLiveModels(true, true).SysModel;
        InstalledOfflineModel? offM = ResolveOfflineModel();
        InstalledPunctuationModel? punctM = _settings.EnableLivePunctuation ? OfflinePunctuation.FindKnownLocations().FirstOrDefault() : null;
        InstalledSpeakerModels? spkM = _settings.EnableLiveSpeakerTag ? ResolveSpeakerModel() : null;

        string onName = onM is not null ? onM.DisplayName.Split('·')[0].Trim() : "未装";
        string offName = offM is not null ? offM.DisplayName.Split('·')[0].Trim() : "未装";
        string spkName = spkM is not null ? spkM.DisplayName.Split('(')[0].Trim() : "关";
        string punctTag = punctM is not null ? "CT标点 ✓" : "无标点";

        switch (_settings.AsrMode)
        {
            case "off":
                LiveStatus.Value = "已关闭";
                PipelineDetail.Value = "仅录制音视频，不运行本地语音识别";
                ActiveModelSummary.Value = "当前未启用语音识别（仅录制音视频）";
                return;
            case "offline":
                LiveStatus.Value = "录后精转";
                PipelineDetail.Value = $"停止后运行 {offName} · 录制期间零识别 CPU 占用";
                ActiveModelSummary.Value = $"录后模型：{offName}（录中零识别 CPU）";
                return;
            case "sentence":
                bool isSv = offName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase);
                string svPunct = isSv ? "内置标点" : punctTag;
                LiveStatus.Value = offM is not null ? "SenseVoice · VAD" : "未装模型";
                PipelineDetail.Value = $"逐句识别：{offName} + Silero VAD · 声纹：{spkName} · {svPunct}";
                ActiveModelSummary.Value = $"当前：{offName} + Silero VAD（静音零 CPU / 防 OAH 幻觉）· 声纹：{spkName}";
                return;
            case "balanced":
                LiveStatus.Value = offM is not null ? "流式+二遍精校" : "流式双路";
                PipelineDetail.Value = $"流式：{onName} → 二遍精校：{offName} · 声纹：{spkName} · {punctTag}";
                ActiveModelSummary.Value = $"流式：{onName} → 二遍精校：{offName} · 声纹：{spkName} · {punctTag}";
                return;
            default:
                LiveStatus.Value = onM is not null ? "极速流式" : "未装模型";
                PipelineDetail.Value = $"流式：{onName} · 声纹：{spkName} · {punctTag}";
                ActiveModelSummary.Value = $"流式：{onName} · 声纹：{spkName} · {punctTag}";
                return;
        }
    }

    private ScreenRecordingRegion? ParseRegion(ScreenRecordingTarget target)
    {
        if (!int.TryParse(RegionX, out int x)) x = 0;
        if (!int.TryParse(RegionY, out int y)) y = 0;
        if (!int.TryParse(RegionWidth, out int w)) w = target.Width;
        if (!int.TryParse(RegionHeight, out int h)) h = target.Height;
        x = Math.Clamp(x, 0, Math.Max(0, target.Width - 64));
        y = Math.Clamp(y, 0, Math.Max(0, target.Height - 64));
        w = Math.Clamp(w, 64, Math.Max(64, target.Width - x));
        h = Math.Clamp(h, 64, Math.Max(64, target.Height - y));
        return new ScreenRecordingRegion(x, y, w, h);
    }

    private static void ApplyMeter(AudioInputLevel level, State<double> pctState, State<string> textState)
    {
        double peak = Math.Clamp(double.IsFinite(level.Peak) ? level.Peak : 0, 0, 1);
        double pct = peak <= 0.001 ? 0 : Math.Clamp(Math.Sqrt(peak) * 100.0, 2, 100);
        string txt = peak <= 0.002 ? "静音" : $"{20 * Math.Log10(Math.Max(peak, 0.0001)):F0} dB";
        if (Math.Abs(pctState.Value - pct) >= 1.5) pctState.Value = pct;
        if (textState.Value != txt) textState.Value = txt;
    }

    private void StopIdlePreview() { _previewSession?.Dispose(); _previewSession = null; }
    private void StopAudioMonitors() { _sysMonitor?.Dispose(); _sysMonitor = null; _micMonitor?.Dispose(); _micMonitor = null; }

    private async Task AbortSessionsAsync()
    {
        try { if (_screenSession is not null) await _screenSession.StopAsync(); } catch { }
        try { if (_sysSession is not null) await _sysSession.StopAsync(); } catch { }
        try { if (_micSession is not null) await _micSession.StopAsync(); } catch { }
        _screenSession = null; _sysSession = null; _micSession = null;
        _sysAsr?.Dispose(); _sysAsr = null;
        _micAsr?.Dispose(); _micAsr = null;
        _sysSpeakerTagger?.Dispose(); _sysSpeakerTagger = null;
        _micSpeakerTagger?.Dispose(); _micSpeakerTagger = null;
        IsRecording.Value = false; IsPaused.Value = false;
        DesktopTrayController.ApplyCaptureExclusion(false);
        _onRecordingVisualState?.Invoke(false, false, "00:00");
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static void TryDeleteDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop(); _timer.Tick -= OnTick; _timer.Dispose();
        StopIdlePreview(); StopAudioMonitors();
        _sysAsr?.Dispose(); _sysAsr = null;
        _micAsr?.Dispose(); _micAsr = null;
        _sysSpeakerTagger?.Dispose(); _sysSpeakerTagger = null;
        _micSpeakerTagger?.Dispose(); _micSpeakerTagger = null;
        DesktopTrayController.ApplyCaptureExclusion(false);
        _sessionGate.Dispose();
    }
}

/// <summary>
/// Full-context AI transcript corrector ported directly from the original Rust correction.rs prompt.
/// Preserves every segment id, numbers, negations, and English terms; fixes homophones &amp; mis-segmentation using full meeting context.
/// </summary>
public static class AiTranscriptCorrector
{
    private const string SystemPrompt =
        "你是录音转写校对员。任务是校正完整转写，不是摘要、翻译或会议纪要。阅读整场上下文，识别语义明显不通、同音错字、错断词和专业词误识别；依据语义及用户术语提示纠正，保留每段所有信息、口语与顺序。英文术语保持英文；不得新增发言、删去整句、改变数字、否定或决策。只返回 JSON 数组 [{\"id\":\"原段号\",\"text\":\"完整校正文本\"}]，禁止代码围栏或解释。";

    public static async Task<int> CorrectAsync(AppSettings settings, IList<SimpleSegment> segments, CancellationToken ct = default)
    {
        AiProfile prof = settings.EnsureActiveAiProfile();
        if (string.IsNullOrWhiteSpace(prof.ApiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
            throw new InvalidOperationException("请先在「设置与模型 → AI 服务」配置 API 地址与 Key。");

        var targets = segments.Where(s => !s.Deleted && !string.IsNullOrWhiteSpace(s.Text)).ToList();
        if (targets.Count == 0) return 0;

        var client = new AiStreamClient();
        AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? AiProtocol.Responses : AiProtocol.Anthropic;
        var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);

        string context = string.Join("\n", targets.Select(s => $"{s.Id}: {s.Text}"));
        if (context.Length > 60_000) context = context[..60_000];
        int changed = 0;

        // Process in batches of 40 segments with full context header so long meetings stay accurate & bounded.
        for (int offset = 0; offset < targets.Count; offset += 40)
        {
            ct.ThrowIfCancellationRequested();
            List<SimpleSegment> batch = targets.Skip(offset).Take(40).ToList();
            string batchJson = string.Join("\n", batch.Select(s => $"{{\"id\":\"{s.Id}\",\"text\":{JsonSerializer.Serialize(s.Text)}}}"));
            string prompt = $"热词与术语提示：{settings.Hotwords}\n\n整场上下文参考：\n{context}\n\n请只校正以下目标段并返回 JSON 数组：\n[{batchJson.Replace("\n", ",\n")}]";

            string reply = await client.GenerateAsync(conn, prof.ApiKey, SystemPrompt, prompt, cancellationToken: ct);
            string trimmed = reply.Trim();
            int start = trimmed.IndexOf('['), end = trimmed.LastIndexOf(']');
            if (start < 0 || end <= start) continue;
            using JsonDocument doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
            var map = batch.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out JsonElement idEl) || !el.TryGetProperty("text", out JsonElement txEl)) continue;
                string? id = idEl.GetString(), txt = txEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(txt) && map.TryGetValue(id, out SimpleSegment? seg) && seg.Text != txt)
                {
                    seg.Text = txt;
                    changed++;
                }
            }
        }
        return changed;
    }
}
