using System.Diagnostics;
using AwA.Arc;
using AwAUI.UI;
using OpenCap.AI;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Speech;
using static OpenCap.App.Shell.ArcUi;

namespace OpenCap.App.Shell.Pages;

/// <summary>
/// Unified Settings &amp; Model Center:
///   models: ALL local ASR / Punctuation / Speaker models with INLINE progress bar, MB/total, speed, and Cancel button.
///   general: Library dir, Model dir, Theme, FFmpeg CLI status.
///   ai: Multi-profile AI provider/model manager + remote /models fetch dropdown!
/// </summary>
public sealed class SettingsPage : Component
{
    public AppState State { get; set; } = null!;

    private readonly State<string> _tab = new("models");
    private readonly State<int> _rev = new(0);
    private readonly State<bool> _installing = new(false);
    private readonly State<string> _activeKey = new("");
    private readonly State<string> _activeLabel = new("");
    private readonly State<string> _installStatus = new("");
    private readonly State<double> _downloadPct = new(0);
    private readonly State<string> _downloadDetail = new("");
    private readonly State<string> _aiStatus = new("");
    private readonly State<bool> _fetchingModels = new(false);
    private List<OpenCap.Core.Recording.AudioDevice> _sysDevices = [];
    private List<OpenCap.Core.Recording.AudioDevice> _micDevices = [];
    private CancellationTokenSource? _cts;

    protected override void OnMount()
    {
        _ = LoadAudioDevicesAsync();
    }

    protected override void OnUnmount() => _cts?.Cancel();

    private async Task LoadAudioDevicesAsync()
    {
        try { _sysDevices = (await State.Recorder.GetSystemDevicesAsync()).ToList(); } catch { }
        try { _micDevices = (await State.Recorder.GetMicrophoneDevicesAsync()).ToList(); } catch { }
        UiDispatcher.Post(() => _rev.Value++);
    }

    protected override Node Build()
    {
        _ = _rev.Value;
        string tab = _tab.Value;
        AppSettings cfg = State.Settings;

        return Div(@class: "oc-page", style: "padding:18px 22px;gap:14px;", children:
        [
            ArcUi.Row(
                ArcUi.Text("设置与模型中心", "oc-h1 oc-grow"),
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Value = tab,
                    ValueChanged = v => _tab.Value = v,
                    Options =
                    [
                        new SegmentedOption("models", "模型中心", ArcIcons.Cpu),
                        new SegmentedOption("general", "录制与存储", ArcIcons.Folder),
                        new SegmentedOption("ai", "AI 服务", ArcIcons.Sparkles)
                    ]
                }),

            Div(@class: "oc-scroll", children:
            [
                Div(@class: "oc-col", style: "gap:12px;max-width:980px;padding-bottom:24px;", children:
                [
                    tab switch
                    {
                        "general" => BuildGeneral(cfg),
                        "ai" => BuildAi(cfg),
                        _ => BuildModels(cfg)
                    }
                ])
            ])
        ]);
    }

    private Node BuildModels(AppSettings cfg)
    {
        List<InstalledOfflineModel> offline = InstalledOfflineModelCatalog.FindKnownLocations().ToList();
        List<InstalledOnlineModel> online = InstalledOnlineModelCatalog.FindKnownLocations().ToList();
        List<InstalledSpeakerModels> speakers = OfflineSpeakerAnalyzer.FindKnownLocations().ToList();
        List<InstalledPunctuationModel> punct = OfflinePunctuation.FindKnownLocations().ToList();
        bool busy = _installing.Value;

        Node? activeBanner = busy || !string.IsNullOrWhiteSpace(_installStatus.Value)
            ? Div(@class: "oc-subcard", style: "gap:6px;border-color:" + (busy ? "var(--arc-accent)" : "var(--arc-border-subtle)") + ";", children:
            [
                ArcUi.Row(
                    ArcUi.Text(busy ? $"正在下载：{_activeLabel.Value}" : _installStatus.Value, "oc-h2 oc-grow", "font-size:12.5px;"),
                    busy ? ArcUi.Btn("取消下载", CancelDownload, ButtonVariant.Danger, icon: ArcIcons.X) : Div()),
                busy ? new Progress { Value = _downloadPct.Value, Max = 100 } : Div(),
                busy && !string.IsNullOrWhiteSpace(_downloadDetail.Value)
                    ? ArcUi.Text(_downloadDetail.Value, "oc-caption oc-mono")
                    : Div()
            ])
            : null;

        return Div(@class: "oc-col", style: "gap:12px;", children:
        [
            activeBanner ?? Div(),

            ArcUi.CardBox("模型存储目录", ArcUi.Btn("打开目录", () => OpenDir(cfg.ModelDir), ButtonVariant.Ghost, icon: ArcIcons.FolderOpen),
                ArcUi.Row(
                    Div(@class: "oc-grow", children: [ArcUi.InputField(cfg.ModelDir, v => { cfg.ModelDir = v; Environment.SetEnvironmentVariable("OPENCAP_MODEL_DIR", v); cfg.Save(); }, "模型目录")]),
                    ArcUi.Btn("选择目录", () => _ = PickDirAsync("选择模型目录", p => { cfg.ModelDir = p; Environment.SetEnvironmentVariable("OPENCAP_MODEL_DIR", p); cfg.Save(); _rev.Value++; }), ButtonVariant.Secondary))),

            ArcUi.CardBox("实时流式模型（边说边出字）", new Badge { Variant = BadgeVariant.Outline, Children = [ArcUi.Text($"已装 {online.Count}")] },
                ModelRow("on:light", "Zipformer 中文轻量 (~31 MB)", "CPU 极低占用，推荐默认实时字幕", online.Any(m => m.Kind == OnlineModelKind.Light), () => InstallOnline("on:light", "Zipformer 中文轻量", cfg.ModelDir, OnlineModelKind.Light)),
                ModelRow("on:std", "Zipformer 中文标准 (~76 MB)", "更稳的实时中文识别", online.Any(m => m.Kind == OnlineModelKind.Standard), () => InstallOnline("on:std", "Zipformer 中文标准", cfg.ModelDir, OnlineModelKind.Standard)),
                ModelRow("on:enh", "Zipformer 中文增强 (~168 MB)", "高精度多语中文流式", online.Any(m => m.Kind == OnlineModelKind.Enhanced), () => InstallOnline("on:enh", "Zipformer 中文增强", cfg.ModelDir, OnlineModelKind.Enhanced))),

            ArcUi.CardBox("离线精转模型（3–4h 会议录后精转 / 文件导入）", new Badge { Variant = BadgeVariant.Outline, Children = [ArcUi.Text($"已装 {offline.Count}")] },
                ModelRow("off:fr2ctc", "FireRedASR2 CTC (~280 MB)", "中英高精度、速度快（强烈推荐）", offline.Any(m => m.DisplayName.Contains("FireRedASR2 CTC", StringComparison.OrdinalIgnoreCase)), () => InstallOffline("off:fr2ctc", "FireRedASR2 CTC", cfg.ModelDir, OfflineModelKind.FireRedAsr2Ctc)),
                ModelRow("off:fr2aed", "FireRedASR2 AED (~1.15 GB)", "中英旗舰准确率", offline.Any(m => m.DisplayName.Contains("FireRedASR2 AED", StringComparison.OrdinalIgnoreCase)), () => InstallOffline("off:fr2aed", "FireRedASR2 AED", cfg.ModelDir, OfflineModelKind.FireRedAsr2)),
                ModelRow("off:nano", "FunASR-Nano (~980 MB)", "通义轻量多任务，自带标点", offline.Any(m => m.DisplayName.Contains("FunASR-Nano", StringComparison.OrdinalIgnoreCase)), () => InstallOffline("off:nano", "FunASR-Nano", cfg.ModelDir, OfflineModelKind.FunAsrNano)),
                ModelRow("off:sv", "SenseVoice INT8 (~240 MB)", "中英日韩粤全能、自带标点", offline.Any(m => m.DisplayName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase)), () => InstallOffline("off:sv", "SenseVoice INT8", cfg.ModelDir, OfflineModelKind.SenseVoice)),
                ModelRow("off:pf", "Paraformer 标准 INT8 (~228 MB)", "经典中文离线模型", offline.Any(m => m.DisplayName.Contains("Paraformer", StringComparison.OrdinalIgnoreCase)), () => InstallOffline("off:pf", "Paraformer 标准 INT8", cfg.ModelDir, OfflineModelKind.ParaformerLarge))),

            ArcUi.CardBox("辅助模型（说话人声纹 & 标点）", null,
                ModelRow("spk:cam", "3D-Speaker CAM++ 中文 (~28 MB)", "区分多说话人，推荐", speakers.Any(m => m.Kind == SpeakerModelKind.CamPlusZh), () => InstallSpeaker("spk:cam", "CAM++ 中文", cfg.ModelDir, SpeakerModelKind.CamPlusZh)),
                ModelRow("spk:camen", "3D-Speaker CAM++ 中英增强 (~28 MB)", "中英混合会议", speakers.Any(m => m.Kind == SpeakerModelKind.CamPlusZhEn), () => InstallSpeaker("spk:camen", "CAM++ 中英增强", cfg.ModelDir, SpeakerModelKind.CamPlusZhEn)),
                ModelRow("spk:eres", "ERes2Net 基础声纹 (~40 MB)", "通用声纹聚类", speakers.Any(m => m.Kind == SpeakerModelKind.ERes2NetBase), () => InstallSpeaker("spk:eres", "ERes2Net", cfg.ModelDir, SpeakerModelKind.ERes2NetBase)),
                ModelRow("aux:punct", "CT-Transformer 标点模型 (~75 MB)", "为 FireRed / Paraformer / Zipformer 补标点", punct.Count > 0, () => InstallPunct("aux:punct", "CT-Transformer 标点", cfg.ModelDir)))
        ]);
    }

    private Node ModelRow(string key, string name, string desc, bool installed, Action onDownload)
    {
        bool thisActive = _installing.Value && _activeKey.Value == key;
        if (thisActive)
        {
            return Div(@class: "oc-subcard", style: "gap:6px;border-color:var(--arc-accent);", children:
            [
                ArcUi.Row(
                    Div(@class: "oc-col oc-grow", style: "gap:2px;", children:
                    [
                        ArcUi.Text(name, "oc-h2", "font-size:13px;"),
                        ArcUi.Text(_downloadDetail.Value.Length > 0 ? _downloadDetail.Value : "正在连接下载源…", "oc-caption oc-mono")
                    ]),
                    ArcUi.Text($"{_downloadPct.Value:F0}%", "oc-accent oc-mono"),
                    ArcUi.Btn("取消", CancelDownload, ButtonVariant.Danger, icon: ArcIcons.X)),
                new Progress { Value = _downloadPct.Value, Max = 100 }
            ]);
        }

        return ArcUi.Row(
            Div(@class: "oc-col oc-grow", style: "gap:2px;", children:
            [
                ArcUi.Text(name, "oc-h2", "font-size:13px;"),
                ArcUi.Text(desc, "oc-caption")
            ]),
            installed
                ? new Badge { Variant = BadgeVariant.Default, Children = [ArcUi.Text("已安装 ✓")] }
                : ArcUi.Btn("下载", onDownload, ButtonVariant.Secondary, disabled: _installing.Value, icon: ArcIcons.Download));
    }

    private Node BuildGeneral(AppSettings cfg)
    {
        string? ffmpegPath = FfmpegCli.FindFfmpeg();
        string[] encValues = ["automatic", "hardware", "software"];
        string[] encLabels = ["自动（优先硬件）", "强制硬件编码", "仅软件编码"];
        string[] gainValues = ["0.5", "1.0", "1.5", "2.0"];
        string[] gainLabels = ["50%（降低）", "100%（默认）", "150%（放大）", "200%（强放大）"];
        string curGain = gainValues.OrderBy(g => Math.Abs(float.Parse(g, System.Globalization.CultureInfo.InvariantCulture) - cfg.SystemAudioGain)).First();

        var sysOptions = new List<(string Id, string Label)> { ("", "跟随系统默认") };
        sysOptions.AddRange(_sysDevices.Select(d => (d.Id, d.Name)));
        var micOptions = new List<(string Id, string Label)> { ("", "跟随系统默认") };
        micOptions.AddRange(_micDevices.Select(d => (d.Id, d.Name)));

        List<InstalledOfflineModel> offlineModels = InstalledOfflineModelCatalog.FindKnownLocations().ToList();
        var revChoices = new List<(string Dir, string Label)> { ("", "自动推荐（SenseVoice INT8 · 低 CPU 自带标点）") };
        revChoices.AddRange(offlineModels.Select(m => (m.Directory, m.DisplayName.Split('·')[0].Trim())));

        return Div(@class: "oc-col", style: "gap:12px;", children:
        [
            ArcUi.CardBox("录制偏好（精简必备项）", null,
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.SwitchField("录制时隐藏本应用（防套娃入镜）", cfg.ExcludeAppFromCapture, v => { cfg.ExcludeAppFromCapture = v; cfg.Save(); _rev.Value++; }),
                    ArcUi.SwitchField("录制鼠标指针", cfg.IncludeCursor, v => { cfg.IncludeCursor = v; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; })
                ]),
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.SwitchField("麦克风降噪", cfg.MicrophoneDenoise, v => { cfg.MicrophoneDenoise = v; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; }),
                    ArcUi.SwitchField("保留独立音轨备份（system/mic.m4a）", cfg.SaveSeparateAudio, v => { cfg.SaveSeparateAudio = v; cfg.Save(); _rev.Value++; })
                ]),
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.Field("视频编码偏好", ArcUi.SelectOf(encValues, cfg.VideoEncoderPreference,
                        e => encLabels[Math.Max(0, Array.IndexOf(encValues, e))],
                        e => { cfg.VideoEncoderPreference = e; cfg.Save(); _rev.Value++; })),
                    ArcUi.Field("系统声音增益", ArcUi.SelectOf(gainValues, curGain,
                        g => gainLabels[Math.Max(0, Array.IndexOf(gainValues, g))],
                        g => { cfg.SystemAudioGain = float.Parse(g, System.Globalization.CultureInfo.InvariantCulture); cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; }))
                ]),
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.Field("系统声音设备", ArcUi.SelectOf(sysOptions, sysOptions.FirstOrDefault(x => x.Id == cfg.SystemAudioDeviceId),
                        x => x.Label, x => { cfg.SystemAudioDeviceId = x.Id; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; })),
                    ArcUi.Field("麦克风设备", ArcUi.SelectOf(micOptions, micOptions.FirstOrDefault(x => x.Id == cfg.MicrophoneDeviceId),
                        x => x.Label, x => { cfg.MicrophoneDeviceId = x.Id; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; }))
                ]),
                ArcUi.Row(
                    ArcUi.Btn("刷新音频设备", () => _ = LoadAudioDevicesAsync(), ButtonVariant.Ghost, icon: ArcIcons.RefreshCw),
                    ArcUi.Text("设备更改将在下次录制或录中热切时生效。", "oc-caption"))),

            ArcUi.CardBox("实时识别与修正组合偏好", null,
                ArcUi.SwitchField("实时声纹说话人识别（使用已装 CAM++，无需 NeMo）", cfg.EnableLiveSpeakerTag, v => { cfg.EnableLiveSpeakerTag = v; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; }),
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.SwitchField("实时标点恢复（CT-Transformer）", cfg.EnableLivePunctuation, v => { cfg.EnableLivePunctuation = v; cfg.Save(); _rev.Value++; }),
                    ArcUi.SwitchField("FFmpeg anlmdn 低 CPU 降噪（文件转写默认开）", cfg.EnableAnlmdnDenoise, v => { cfg.EnableAnlmdnDenoise = v; cfg.Save(); _rev.Value++; })
                ]),
                ArcUi.SwitchField("录后自动 AI 全文上下文校对", cfg.AutoAiCorrectionAfterStop, v => { cfg.AutoAiCorrectionAfterStop = v; cfg.Save(); _rev.Value++; }),
                ArcUi.Field("二遍精校 / 逐句模式使用的离线大模型",
                    ArcUi.SelectOf(revChoices, revChoices.FirstOrDefault(x => x.Dir == cfg.ReviewModelDir),
                        x => x.Label, x => { cfg.ReviewModelDir = x.Dir; cfg.Save(); State.Recorder.ApplyHardwarePreferences(); _rev.Value++; })),
                ArcUi.Field("热词词表（逗号分隔，同时用于流式识别与 AI 校对）",
                    ArcUi.InputField(cfg.Hotwords, v => { cfg.Hotwords = v; cfg.Save(); }, "例如：OpenCap,AwAUI,季度复盘,张三"))),

            ArcUi.CardBox("全局快捷键", null,
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.Field("开始 / 停止录制", ArcUi.InputField(cfg.HotkeyRecord, v => { cfg.HotkeyRecord = v.Trim(); cfg.Save(); }, "Ctrl+Alt+F9")),
                    ArcUi.Field("暂停 / 继续录制", ArcUi.InputField(cfg.HotkeyPause, v => { cfg.HotkeyPause = v.Trim(); cfg.Save(); }, "Ctrl+Alt+F10"))
                ]),
                ArcUi.Row(
                    ArcUi.Btn("应用快捷键", () =>
                    {
                        State.Tray.UpdateHotkeys(cfg.HotkeyRecord, cfg.HotkeyPause);
                        UiDispatcher.Post(() => _rev.Value++);
                    }, ButtonVariant.Secondary),
                    ArcUi.Text(string.IsNullOrWhiteSpace(State.Tray.HotkeyStatus) ? "支持 Ctrl/Alt/Shift + 字母/数字/F1–F24" : State.Tray.HotkeyStatus, "oc-caption"))),

            ArcUi.CardBox("会议存储目录与环境", null,
                ArcUi.Row(
                    Div(@class: "oc-grow", children: [ArcUi.InputField(cfg.LibraryDir, v => { cfg.LibraryDir = v; cfg.Save(); }, "会议根目录")]),
                    ArcUi.Btn("选择目录", () => _ = PickDirAsync("选择会议保存目录", p => { cfg.LibraryDir = p; cfg.Save(); State.RefreshLibrary(); _rev.Value++; }), ButtonVariant.Secondary),
                    ArcUi.Btn("打开", () => OpenDir(cfg.LibraryDir), ButtonVariant.Ghost)),
                ArcUi.SwitchField("深色模式", cfg.Theme == "dark", v => { AppThemeController.Apply(v ? "dark" : "light"); _rev.Value++; }),
                ArcUi.SubCard(
                    ArcUi.Row(
                        Div(@class: ffmpegPath is not null ? "oc-dot oc-dot-ok" : "oc-dot"),
                        ArcUi.Text(ffmpegPath is not null ? $"FFmpeg 已就绪：{ffmpegPath}" : "未检测到 ffmpeg.exe，请确保已安装并在 PATH 中。", "oc-caption"))))
        ]);
    }

    private Node BuildAi(AppSettings cfg)
    {
        AiProfile active = cfg.EnsureActiveAiProfile();
        bool fetching = _fetchingModels.Value;

        // Remote model dropdown items (merge fetched list + current model so selection is always visible)
        var modelChoices = new List<string>(active.CachedModels);
        if (!string.IsNullOrWhiteSpace(active.Model) && !modelChoices.Contains(active.Model, StringComparer.Ordinal))
            modelChoices.Insert(0, active.Model);

        return Div(@class: "oc-col", style: "gap:12px;", children:
        [
            // Multi-profile selector card
            ArcUi.CardBox("已保存的 AI 服务配置（支持多平台 / 多模型切换）",
                ArcUi.Row(
                    ArcUi.Btn("新增配置", () =>
                    {
                        var added = new AiProfile
                        {
                            Name = $"配置 {cfg.AiProfiles.Count + 1}",
                            Protocol = "OpenAI",
                            BaseUrl = "https://api.openai.com/v1",
                            Model = "gpt-4o-mini"
                        };
                        cfg.AiProfiles.Add(added);
                        cfg.SyncLegacyAiFields(added);
                        cfg.Save();
                        _aiStatus.Value = "已新增配置，请填写 API 地址和 Key。";
                        _rev.Value++;
                    }, ButtonVariant.Secondary, icon: ArcIcons.Plus),
                    cfg.AiProfiles.Count > 1
                        ? ArcUi.Btn("删除当前", () =>
                        {
                            cfg.AiProfiles.Remove(active);
                            cfg.EnsureActiveAiProfile();
                            cfg.Save();
                            _aiStatus.Value = "已删除配置。";
                            _rev.Value++;
                        }, ButtonVariant.Ghost, icon: ArcIcons.Trash2)
                        : Div()),
                ArcUi.RowWrap(
                    cfg.AiProfiles.Select(p =>
                    {
                        bool isAct = p.Id == active.Id;
                        return ArcUi.Btn($"{p.Name} ({p.Model})", () =>
                        {
                            cfg.SyncLegacyAiFields(p);
                            cfg.Save();
                            _aiStatus.Value = $"已切换至「{p.Name}」";
                            _rev.Value++;
                        }, isAct ? ButtonVariant.Primary : ButtonVariant.Secondary, size: ControlSize.Small);
                    }).ToArray())),

            // Active profile editor + remote /models pull dropdown
            ArcUi.CardBox($"编辑配置：{active.Name}", null,
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.Field("配置名称", ArcUi.InputField(active.Name, v => { active.Name = v; cfg.Save(); }, "例如 DeepSeek / 公司网关 / Ollama")),
                    ArcUi.Field("协议", ArcUi.SelectOf(["Anthropic", "OpenAI"], active.Protocol, p => p, p =>
                    {
                        active.Protocol = p;
                        cfg.SyncLegacyAiFields(active);
                        cfg.Save();
                        _rev.Value++;
                    }))
                ]),
                ArcUi.Field("服务基础地址", ArcUi.InputField(active.BaseUrl, v =>
                {
                    active.BaseUrl = v;
                    cfg.SyncLegacyAiFields(active);
                    cfg.Save();
                }, "https://api.deepseek.com/anthropic/v1")),
                ArcUi.Field("API Key", ArcUi.InputField(active.ApiKey, v =>
                {
                    active.ApiKey = v;
                    cfg.SyncLegacyAiFields(active);
                    cfg.Save();
                }, "sk-…", inputType: "password")),

                ArcUi.Field("远端模型（点击「获取模型列表」拉取下拉选项）",
                    ArcUi.Row(
                        Div(@class: "oc-grow", children:
                        [
                            modelChoices.Count > 0
                                ? ArcUi.SelectOf(modelChoices, active.Model, m => m, m =>
                                {
                                    active.Model = m;
                                    cfg.SyncLegacyAiFields(active);
                                    cfg.Save();
                                    _rev.Value++;
                                }, "选择远端模型…")
                                : ArcUi.Text("尚未拉取模型列表", "oc-caption")
                        ]),
                        ArcUi.Btn("获取模型列表", () => _ = FetchRemoteModelsAsync(cfg, active),
                            ButtonVariant.Secondary, disabled: fetching, icon: ArcIcons.RefreshCw, isLoading: fetching))),

                ArcUi.Field("自定义模型名称（手动覆盖，或远端未开放 /models 时填写）",
                    ArcUi.InputField(active.Model, v =>
                    {
                        active.Model = v;
                        cfg.SyncLegacyAiFields(active);
                        cfg.Save();
                    }, "deepseek-chat")),

                ArcUi.Field("自定义纪要模板（可选）", ArcUi.TextareaField(cfg.AiTemplate, v => { cfg.AiTemplate = v; cfg.Save(); }, "## 会议结论\n## 待办事项（负责人 + 截止时间）", rows: 4)),
                ArcUi.Row(
                    ArcUi.Btn("保存并测试连接", () => _ = FetchRemoteModelsAsync(cfg, active), ButtonVariant.Primary, icon: ArcIcons.Sparkles, isLoading: fetching),
                    ArcUi.Text(_aiStatus.Value, "oc-caption")))
        ]);
    }

    private void InstallOnline(string key, string label, string root, OnlineModelKind kind)
        => _ = RunInstall(key, label, async (prog, ct) =>
            await InstalledOnlineModelCatalog.InstallAsync(kind, root, prog, ct));

    private void InstallOffline(string key, string label, string root, OfflineModelKind kind)
        => _ = RunInstall(key, label, async (prog, ct) =>
            await InstalledOfflineModelCatalog.InstallAsync(kind, root, prog, ct));

    private void InstallSpeaker(string key, string label, string root, SpeakerModelKind kind)
        => _ = RunInstall(key, label, async (prog, ct) =>
            await OfflineSpeakerAnalyzer.InstallAsync(kind, root, prog, ct));

    private void InstallPunct(string key, string label, string root)
        => _ = RunInstall(key, label, async (prog, ct) =>
            await OfflinePunctuation.InstallAsync(root, prog, ct));

    private void CancelDownload()
    {
        _cts?.Cancel();
        _downloadDetail.Value = "正在取消并清理临时文件…";
    }

    private async Task RunInstall(string key, string label, Func<IProgress<ModelInstallProgress>, CancellationToken, Task> work)
    {
        if (_installing.Value) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _installing.Value = true;
        _activeKey.Value = key;
        _activeLabel.Value = label;
        _downloadPct.Value = 0;
        _downloadDetail.Value = "正在连接下载源…";
        _installStatus.Value = "";

        var sw = Stopwatch.StartNew();
        var progress = new Progress<ModelInstallProgress>(p =>
        {
            double pct = p.TotalBytes > 0 ? Math.Clamp(p.DownloadedBytes * 100.0 / p.TotalBytes, 0, 100) : 0;
            double sec = Math.Max(0.25, sw.Elapsed.TotalSeconds);
            double mbPerSec = (p.DownloadedBytes / 1_048_576.0) / sec;
            string detail = p.TotalBytes > 0
                ? $"{p.FileName} · {p.DownloadedBytes / 1_048_576.0:F1} / {p.TotalBytes / 1_048_576.0:F1} MB · {mbPerSec:F1} MB/s"
                : $"{p.FileName} · {p.DownloadedBytes / 1_048_576.0:F1} MB";
            UiDispatcher.Post(() =>
            {
                _downloadPct.Value = pct;
                _downloadDetail.Value = detail;
            });
        });

        try
        {
            await work(progress, cts.Token);
            _downloadPct.Value = 100;
            _installStatus.Value = $"✓ {label} 安装完成！";
            AppHost.Toast("模型安装完成", label, ToastTone.Success);
            _rev.Value++;
        }
        catch (OperationCanceledException)
        {
            _installStatus.Value = $"已取消下载：{label}";
        }
        catch (ModelInstallationInterruptedException ex) when (ex.Cancelled)
        {
            _installStatus.Value = $"已取消下载：{label}";
        }
        catch (Exception ex)
        {
            _installStatus.Value = $"下载失败（{label}）：{ex.InnerException?.Message ?? ex.Message}";
        }
        finally
        {
            _installing.Value = false;
            _activeKey.Value = "";
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
        }
    }

    private async Task FetchRemoteModelsAsync(AppSettings cfg, AiProfile active)
    {
        if (_fetchingModels.Value) return;
        cfg.SyncLegacyAiFields(active);
        cfg.Save();
        _fetchingModels.Value = true;
        _aiStatus.Value = "正在连接并拉取远端模型列表…";
        try
        {
            var client = new AiStreamClient();
            AiProtocol proto = active.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? AiProtocol.Responses : AiProtocol.Anthropic;
            var conn = new AiConnection(proto, active.BaseUrl, active.Model);
            AiModelList list = await client.ListModelsAsync(conn, active.ApiKey);
            active.CachedModels = list.Models.ToList();
            if (active.CachedModels.Count > 0 && !active.CachedModels.Contains(active.Model, StringComparer.Ordinal))
                active.Model = active.CachedModels[0];
            cfg.SyncLegacyAiFields(active);
            cfg.Save();
            _aiStatus.Value = $"✓ 连接成功！已获取 {active.CachedModels.Count} 个远端模型，可在上方下拉框直接选择。";
            _rev.Value++;
        }
        catch (Exception ex)
        {
            _aiStatus.Value = "获取失败：" + ex.Message;
        }
        finally { _fetchingModels.Value = false; }
    }

    private static async Task PickDirAsync(string title, Action<string> set)
    {
        string? p = await AppHost.PickFolderAsync(title);
        if (!string.IsNullOrWhiteSpace(p)) set(p);
    }

    private static void OpenDir(string dir)
    {
        try { Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); }
        catch { }
    }
}
