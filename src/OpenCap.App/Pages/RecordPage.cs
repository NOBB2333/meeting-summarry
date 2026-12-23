using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using static OpenCap.App.Shell.ArcUi;
using ArcMarkdown = AwA.Arc.Markdown;

namespace OpenCap.App.Shell.Pages;

/// <summary>
/// Two-screen Recording Workbench (exact user design):
///   Screen 1: Left 64% REAL live preview + capture mode selector | Right 36% audio switches, live meters,
///             quality preset, single ASR dropdown, and ONE primary action button (no premature Save/Recover!).
///   Screen 2 (scroll down): Full-width Live Transcript (left) + Live AI Summary / Scratchpad Notes (right).
/// </summary>
public sealed class RecordPage : Component
{
    public AppState State { get; set; } = null!;

    private readonly State<int> _rev = new(0);
    private readonly State<string> _screen2RightTab = new("notes");
    private readonly State<bool> _showPicker = new(false);
    private readonly State<Dictionary<string, ImageSource?>> _thumbs = new([]);
    private ScrollController _scroll = new();

    protected override void OnMount()
    {
        RecordingEngine r = State.Recorder;
        r.SetViewVisible(true);
        _ = r.RefreshTargetsAsync();
    }

    protected override void OnUnmount()
    {
        State.Recorder.SetViewVisible(false);
    }

    protected override Node Build()
    {
        _ = _rev.Value;
        RecordingEngine r = State.Recorder;
        _ = r.Targets.Value;
        _ = r.PreviewError.Value;
        _ = r.Status.Value;
        _ = r.IsRecording.Value;
        _ = r.IsPaused.Value;
        _ = r.IsBusy.Value;
        _ = r.DurationText.Value;
        _ = r.SystemLevel.Value;
        _ = r.MicLevel.Value;
        _ = r.SystemLevelText.Value;
        _ = r.MicLevelText.Value;
        _ = r.LastSavedMeeting.Value;
        _ = r.LiveSummary.Value;
        _ = r.ActiveModelSummary.Value;
        _ = r.SwitchCount.Value;
        _ = r.PreviewFrame.Value;
        _ = r.SelectedTarget.Value;
        _ = _showPicker.Value;
        _ = _thumbs.Value;
        AppSettings cfg = State.Settings;
        bool isRec = r.IsRecording.Value;
        bool isPaused = r.IsPaused.Value;
        bool isBusy = r.IsBusy.Value;
        int mode = r.Mode.Value; // 0=screen, 1=window, 2=region, 3=audioOnly

        string[] presets = ["compact", "balanced", "quality"];
        string[] presetLabels = ["节省空间 (10fps)", "均衡 (15fps)", "高质量 (30fps)"];
        string[] asrModes = ["sentence", "balanced", "fast", "offline", "off"];
        string[] asrLabels = [
            "逐句高精度（SenseVoice + VAD · 推荐低 CPU）",
            "流式 + 二遍精校（边说边出 + 精校）",
            "极速流式（Zipformer 轻量）",
            "仅录后精转（录中零 CPU）",
            "关闭转写"
        ];

        // Screen 1 Left: LIVE preview stage
        Node stageContent;
        if (mode == 3)
        {
            stageContent = Div(@class: "oc-empty", style: "flex:1;min-height:360px;", children:
            [
                Div(@class: "oc-icon-box", children: [ArcUi.Icon(ArcIcons.Mic, 24)]),
                ArcUi.Text("纯音频会议模式", "oc-h1"),
                ArcUi.Text("不采集画面，极致省电，适合 3–4 小时超长会议录音（保存为 M4A）。", "oc-caption")
            ]);
        }
        else if (cfg.ShowPreview && r.PreviewFrame.Value is { } imgSrc)
        {
            stageContent = Div(@class: "oc-stage", children:
            [
                Image(src: imgSrc, style: "width:100%;height:100%;object-fit:contain;"),
                Div(@class: "oc-stage-badge", style: isRec ? "background:#dc2626;border-color:#fca5a5;" : null,
                    children: [ArcUi.Text(isRec ? (isPaused ? $"❚❚ 已暂停 · {r.DurationText.Value}" : $"● 录制中 · {r.DurationText.Value}") : "实时预览（无边框）")])
            ]);
        }
        else
        {
            string msg = !cfg.ShowPreview
                ? "已关闭画面预览（点击右上角开关恢复）"
                : !string.IsNullOrWhiteSpace(r.PreviewError.Value)
                    ? $"预览提示：{r.PreviewError.Value}"
                    : "正在初始化画面预览…";
            stageContent = Div(@class: "oc-stage", children:
            [
                Div(@class: "oc-empty", children:
                [
                    ArcUi.Icon(ArcIcons.Monitor, 28),
                    ArcUi.Text(msg, style: "color:#cbd5e1;font-size:13px;")
                ])
            ]);
        }

        // Note: Live transcript is rendered by an isolated child component so streaming updates NEVER rebuild Screen 1!

        // Right-panel primary action block (clean, contextual — NO premature Save/Recover!)
        Node actionBlock = isRec
            ? Div(@class: "oc-col", style: "gap:8px;", children:
            [
                ArcUi.Row(
                    Div(@class: "oc-dot oc-dot-rec"),
                    ArcUi.Text(r.DurationText.Value, "oc-timer"),
                    ArcUi.Text(isPaused ? "已暂停" : "正在录制", "oc-caption oc-grow")),
                Div(@class: "oc-grid-2", children:
                [
                    ArcUi.Btn(isPaused ? "继续录制" : "暂停", () => r.TogglePause(),
                        ButtonVariant.Secondary, ControlSize.Medium, icon: isPaused ? ArcIcons.Play : ArcIcons.Pause),
                    ArcUi.Btn("停止并保存", () => _ = StopAndNotifyAsync(),
                        ButtonVariant.Danger, ControlSize.Medium, icon: ArcIcons.Square, isLoading: isBusy)
                ])
            ])
            : Div(@class: "oc-col", style: "gap:8px;", children:
            [
                ArcUi.Btn(mode == 3 ? "开始录音" : "开始录制", () => _ = r.StartAsync(),
                    ButtonVariant.Primary, ControlSize.Large,
                    disabled: isBusy || (mode != 3 && r.SelectedTarget.Value is null),
                    icon: ArcIcons.CircleDot, isLoading: isBusy, cls: "w-full"),
                r.LastSavedMeeting.Value is { } saved
                    ? Div(@class: "oc-subcard", style: "padding:8px 10px;", children:
                    [
                        ArcUi.Row(
                            ArcUi.Text($"已保存：{saved.Title}", "oc-caption oc-grow"),
                            ArcUi.Btn("打开剪辑 / 纪要", () => State.OpenMeeting(saved), ButtonVariant.Ghost, icon: ArcIcons.ArrowRight))
                    ])
                    : Div()
            ]);

        Node pageScroll = new AwAUI.UI.Div
        {
            Class = "oc-scroll oc-page",
            ScrollController = _scroll,
            Children = new NodeList(
            [
                // ====== SCREEN 1: Preview (64%) + Settings & Primary Button (36%) ======
                Div(@class: "oc-rec-screen1", children:
                [
                    // Left: Preview card
                    Div(@class: "oc-rec-left", children:
                    [
                        Div(@class: "oc-card-flush oc-grow", children:
                        [
                            Div(@class: "oc-card-head", children:
                            [
                                ArcUi.Row(
                                    ArcUi.Text("画面预览", "oc-h2"),
                                    mode != 3 ? ArcUi.SwitchField("显示预览", cfg.ShowPreview, v =>
                                    {
                                        cfg.ShowPreview = v; cfg.Save();
                                        r.SyncPreviewNow();
                                    }) : Div()),
                                ArcUi.Btn("↓ 实时转录", () => _scroll.ScrollTo(0, 560), ButtonVariant.Ghost)
                            ]),

                            Div(@class: "oc-col", style: "padding:10px 14px;gap:8px;flex-shrink:0;", children:
                            [
                                new SegmentedControl
                                {
                                    FullWidth = true,
                                    Size = ControlSize.Small,
                                    Disabled = isBusy,
                                    Value = mode.ToString(),
                                    ValueChanged = v => r.SetMode(int.Parse(v)),
                                    Options =
                                    [
                                        new SegmentedOption("0", "整个屏幕", ArcIcons.Monitor),
                                        new SegmentedOption("1", "应用窗口", ArcIcons.ExternalLink),
                                        new SegmentedOption("2", "指定区域", ArcIcons.ScanText),
                                        new SegmentedOption("3", "仅录音", ArcIcons.Mic)
                                    ]
                                },
                                mode != 3
                                    ? ArcUi.Row(
                                        Div(@class: "oc-grow", children:
                                        [
                                            ArcUi.SelectOf<ScreenRecordingTarget>(r.Targets.Value, r.SelectedTarget.Value,
                                                t => t.Label, t => r.SelectTarget(t), "选择显示器或窗口", isBusy)
                                        ]),
                                        ArcUi.Btn(mode == 1 ? "缩略图选窗口" : "缩略图选屏", () => _ = OpenPickerAsync(), ButtonVariant.Primary, disabled: isBusy, icon: ArcIcons.Layers),
                                        ArcUi.Btn("刷新", () => _ = r.RefreshTargetsAsync(), ButtonVariant.Secondary, disabled: isBusy, icon: ArcIcons.RefreshCw))
                                    : Div(),
                                isRec
                                    ? ArcUi.Text("录中热切已启用：可随时切换窗口、视频↔纯音频或下方音源开关。", "oc-caption", "color:var(--arc-accent);")
                                    : Div(),
                                mode == 2
                                    ? ArcUi.RowWrap(
                                        ArcUi.Btn("鼠标框选区域", () => _ = PickRegionAsync(), ButtonVariant.Primary, disabled: isBusy, icon: ArcIcons.ScanText),
                                        ArcUi.Text("X", "oc-caption"), Div(style: "width:60px;", children: [ArcUi.InputField(r.RegionX, v => { r.RegionX = v; r.SyncPreviewNow(); }, "0", isBusy)]),
                                        ArcUi.Text("Y", "oc-caption"), Div(style: "width:60px;", children: [ArcUi.InputField(r.RegionY, v => { r.RegionY = v; r.SyncPreviewNow(); }, "0", isBusy)]),
                                        ArcUi.Text("宽", "oc-caption"), Div(style: "width:68px;", children: [ArcUi.InputField(r.RegionWidth, v => { r.RegionWidth = v; r.SyncPreviewNow(); }, "1280", isBusy)]),
                                        ArcUi.Text("高", "oc-caption"), Div(style: "width:68px;", children: [ArcUi.InputField(r.RegionHeight, v => { r.RegionHeight = v; r.SyncPreviewNow(); }, "720", isBusy)]))
                                    : Div()
                            ]),

                            stageContent
                        ])
                    ]),

                    // Right: Audio + Quality + Single ASR Selector + Start Button
                    Div(@class: "oc-rec-right", children:
                    [
                        Div(@class: "oc-card", style: "flex:1;justify-content:space-between;", children:
                        [
                            Div(@class: "oc-col", style: "gap:12px;", children:
                            [
                                // Audio sources + LIVE idle/recording meters
                                ArcUi.SubCard(
                                    ArcUi.Text("声音来源（录中可随时开关）", "oc-h2"),
                                    ArcUi.SwitchField("系统声音（对方说话）", cfg.IncludeSystemAudio, v => { cfg.IncludeSystemAudio = v; cfg.Save(); r.SyncAudioMonitors(); }, isBusy),
                                    ArcUi.Meter("输出", r.SystemLevel.Value, r.SystemLevelText.Value, green: true),
                                    ArcUi.SwitchField("麦克风（我的声音）", cfg.IncludeMicrophone, v => { cfg.IncludeMicrophone = v; cfg.Save(); r.SyncAudioMonitors(); }, isBusy),
                                    ArcUi.Meter("输入", r.MicLevel.Value, r.MicLevelText.Value, green: false)),

                                // Quality + single clean ASR preset
                                ArcUi.SubCard(
                                    ArcUi.Field("录制画质",
                                        ArcUi.SelectOf(presets, cfg.QualityPreset,
                                            p => presetLabels[Math.Max(0, Array.IndexOf(presets, p))],
                                            p =>
                                            {
                                                cfg.QualityPreset = p;
                                                cfg.Fps = p switch { "compact" => 10, "quality" => 30, _ => 15 };
                                                cfg.Save();
                                                _rev.Value++;
                                            }, "画质", isRec)),
                                    ArcUi.Field("本地语音转写（录中可切换，自动衔接不丢稿）",
                                        ArcUi.SelectOf(asrModes, cfg.AsrMode,
                                            m => asrLabels[Math.Max(0, Array.IndexOf(asrModes, m))],
                                            m => { cfg.AsrMode = m; cfg.Save(); r.OnAsrModeChanged(); _rev.Value++; }, "转写档位", isBusy)),
                                    ArcUi.Text(r.ActiveModelSummary.Value, "oc-caption", "line-height:1.45;color:var(--arc-text-secondary);")),

                                string.IsNullOrWhiteSpace(r.Status.Value) ? Div() : ArcUi.Text(r.Status.Value, "oc-caption")
                            ]),

                            actionBlock
                        ])
                    ])
                ]),

                // ====== SCREEN 2: Isolated Real-Time Transcript + Live Summary / Notes ======
                Div(@class: "oc-rec-screen2", children:
                [
                    new LiveTranscriptPanel { State = State },

                    // Right (~42%): Notes / Live AI Summary
                    Div(@class: "oc-rec-pane-card", style: "flex:1;min-width:260px;", children:
                    [
                        Div(@class: "oc-card-head", style: "flex-shrink:0;", children:
                        [
                            new SegmentedControl
                            {
                                Size = ControlSize.Small,
                                Value = _screen2RightTab.Value,
                                ValueChanged = v => _screen2RightTab.Value = v,
                                Options =
                                [
                                    new SegmentedOption("notes", "会中笔记", ArcIcons.Pencil),
                                    new SegmentedOption("ai", "实时 AI 纪要", ArcIcons.Sparkles)
                                ]
                            },
                            _screen2RightTab.Value == "ai"
                                ? ArcUi.Btn("立即整理", () => _ = r.GenerateLiveSummaryAsync(), ButtonVariant.Secondary, icon: ArcIcons.Sparkles)
                                : Div()
                        ]),
                        Div(@class: "oc-col oc-grow", style: "padding:12px 14px;min-height:0;overflow:hidden;", children:
                        [
                            _screen2RightTab.Value == "notes"
                                ? ArcUi.TextareaField(r.MeetingNotes, v => r.MeetingNotes = v, "随手记录关键结论、待办事项或负责人（停止录制后自动随会议保存）…", rows: 14)
                                : Div(@class: "oc-scroll oc-grow", children:
                                [
                                    string.IsNullOrWhiteSpace(r.LiveSummary.Value)
                                        ? ArcUi.Empty(ArcIcons.Sparkles, "暂无实时纪要", "录制产生转录文字后，点击「立即整理」即可用所选 AI 服务生成阶段性纪要。")
                                        : new ArcMarkdown { Text = r.LiveSummary.Value }
                                ])
                        ])
                    ])
                ])
            ])
        };

        return _showPicker.Value
            ? Div(style: "position:relative;flex:1;min-width:0;min-height:0;display:flex;", children: [pageScroll, BuildPickerOverlay(r)])
            : pageScroll;
    }

    private Node BuildPickerOverlay(RecordingEngine r)
    {
        IReadOnlyList<ScreenRecordingTarget> targets = r.Targets.Value;
        Dictionary<string, ImageSource?> thumbs = _thumbs.Value;
        ScreenRecordingTarget? selected = r.SelectedTarget.Value;

        return Div(@class: "oc-modal-backdrop", children:
        [
            Div(@class: "oc-modal", children:
            [
                Div(@class: "oc-card-head", children:
                [
                    ArcUi.Row(ArcUi.Icon(ArcIcons.Layers, 16), ArcUi.Text(r.Mode.Value == 1 ? $"选择要录制的应用窗口（{targets.Count} 个）" : $"选择要录制的显示器（{targets.Count} 个）", "oc-h1")),
                    ArcUi.Row(
                        ArcUi.Btn("刷新缩略图", () => _ = OpenPickerAsync(), ButtonVariant.Secondary, icon: ArcIcons.RefreshCw),
                        ArcUi.Btn("关闭", () => _showPicker.Value = false, ButtonVariant.Ghost, icon: ArcIcons.X))
                ]),
                Div(@class: "oc-scroll oc-grow", children:
                [
                    targets.Count == 0
                        ? ArcUi.Empty(ArcIcons.Monitor, "未检测到可用窗口或屏幕", "点击右上角「刷新缩略图」重试。")
                        : Div(@class: "oc-thumb-grid", children:
                            targets.Select(t =>
                            {
                                bool active = selected?.Id == t.Id;
                                thumbs.TryGetValue(t.Id, out ImageSource? img);
                                string shortTitle = t.Label.Contains(" · ") ? t.Label[..t.Label.LastIndexOf(" · ", StringComparison.Ordinal)] : t.Label;
                                return Div(@class: active ? "oc-thumb-card oc-thumb-card-active" : "oc-thumb-card",
                                    onClick: _ =>
                                    {
                                        r.SelectTarget(t);
                                        _showPicker.Value = false;
                                    },
                                    children:
                                    [
                                        Div(@class: "oc-thumb-box", children:
                                            img is not null
                                                ? [Image(src: img, style: "width:100%;height:100%;object-fit:contain;")]
                                                : [ArcUi.Text("窗口已最小化或暂不可抓图", "oc-caption", "color:#94a3b8;")]),
                                        ArcUi.Row(
                                            ArcUi.Text(shortTitle, "oc-h2 oc-grow", "font-size:12.5px;white-space:nowrap;overflow:hidden;"),
                                            new Badge { Variant = active ? BadgeVariant.Default : BadgeVariant.Outline, Children = [ArcUi.Text(active ? "当前 ✓" : $"{t.Width}×{t.Height}")] })
                                    ]);
                            }).ToArray())
                ])
            ])
        ]);
    }

    private async Task OpenPickerAsync()
    {
        _showPicker.Value = true;
        await State.Recorder.RefreshTargetsAsync();
        IReadOnlyList<ScreenRecordingTarget> targets = State.Recorder.Targets.Value.ToList();
        var map = new Dictionary<string, ImageSource?>(StringComparer.Ordinal);
        await Task.Run(() =>
        {
            foreach (ScreenRecordingTarget t in targets)
                map[t.Id] = WindowThumbnailCapture.CaptureTarget(t);
        });
        UiDispatcher.Post(() => _thumbs.Value = map);
    }

    private async Task PickRegionAsync()
    {
        RecordingEngine r = State.Recorder;
        ScreenRecordingTarget? target = r.SelectedTarget.Value;
        int maxW = target?.Width ?? 1920;
        int maxH = target?.Height ?? 1080;
        ScreenRecordingRegion? picked = await RegionPickerOverlay.PickAsync(maxW, maxH);
        if (picked is not null)
        {
            r.RegionX = picked.X.ToString();
            r.RegionY = picked.Y.ToString();
            r.RegionWidth = picked.Width.ToString();
            r.RegionHeight = picked.Height.ToString();
            if (r.IsRecording.Value) _ = r.SwitchActiveSourcesAsync($"已框选新区域 {picked.Width}×{picked.Height}");
            else r.SyncPreviewNow();
            _rev.Value++;
        }
    }

    private async Task StopAndNotifyAsync()
    {
        MeetingMeta? saved = await State.Recorder.StopAsync();
        if (saved is not null)
            AppHost.Toast("录制已保存", $"{saved.Title} · {saved.DurationLabel}", ToastTone.Success);
    }
}

/// <summary>Isolated Screen 2 caption component with auto-scroll-to-bottom so streaming never jitters Screen 1.</summary>
public sealed class LiveTranscriptPanel : Component
{
    public AppState State { get; set; } = null!;

    private readonly State<bool> _autoScroll = new(true);
    private readonly ScrollController _scroll = new();
    private int _lastCount;
    private string _lastTail = "";

    protected override Node Build()
    {
        RecordingEngine r = State.Recorder;
        List<SimpleSegment> segs = r.LiveSegments.Value;
        Dictionary<string, string> badges = r.LiveBadges.Value;
        bool isRec = r.IsRecording.Value;
        string status = r.LiveStatus.Value;
        bool follow = _autoScroll.Value;

        string curTail = segs.Count > 0 ? segs[^1].Text : "";
        if (follow && (segs.Count != _lastCount || curTail != _lastTail))
        {
            _lastCount = segs.Count;
            _lastTail = curTail;
            UiDispatcher.Post(() => _scroll.ScrollTo(0, 1_000_000));
        }
        else
        {
            _lastCount = segs.Count;
            _lastTail = curTail;
        }

        Node body = segs.Count == 0
            ? ArcUi.Empty(ArcIcons.ScanText, "等待实时字幕",
                State.Settings.AsrMode == "off"
                    ? "当前已关闭实时转写，可在第一屏右侧选择转写组合模式。"
                    : "开始录制后，本地识别、二遍精校与实时声纹说话人标签将在此丝滑滚动显示。")
            : Div(@class: "oc-col", style: "gap:6px;", children:
                segs.Select(s =>
                {
                    string stateLabel = badges.TryGetValue(s.Id, out string? b) ? b : "";
                    return Div(@class: "oc-seg", children:
                    [
                        ArcUi.Text(s.TimeLabel, "oc-seg-time"),
                        Div(@class: "oc-col oc-grow", style: "gap:2px;", children:
                        [
                            ArcUi.Row(
                                string.IsNullOrWhiteSpace(s.Speaker) ? Div() : new Badge { Variant = BadgeVariant.Outline, Children = [ArcUi.Text(s.Speaker)] },
                                string.IsNullOrEmpty(stateLabel) ? Div() : ArcUi.Text(stateLabel, "oc-caption")),
                            ArcUi.Text(s.Text, style: "font-size:13.5px;line-height:1.55;")
                        ])
                    ]);
                }).ToArray());

        return Div(@class: "oc-rec-pane-card", style: "flex:1.4;min-width:0;", children:
        [
            // Responsive 2-group wrapping header — never squishes 自动滚动 vertically or clips buttons!
            Div(@class: "oc-tx-head", children:
            [
                Div(@class: "oc-tx-head-row", children:
                [
                    Div(@class: "oc-tx-group", children:
                    [
                        ArcUi.Icon(ArcIcons.ScanText, 15),
                        ArcUi.Text($"实时转录全文（{segs.Count} 句）", "oc-h2 oc-nowrap"),
                        new Badge { Variant = isRec ? BadgeVariant.Default : BadgeVariant.Outline, Class = "oc-nowrap", Children = [ArcUi.Text(status)] }
                    ]),
                    Div(@class: "oc-tx-group-right", children:
                    [
                        Div(@class: "oc-nowrap", children: [ArcUi.SwitchField("自动滚动", follow, v => _autoScroll.Value = v)]),
                        ArcUi.Btn("复制", () => _ = AppHost.CopyTextAsync(string.Join("\n", segs.Select(s => $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"))),
                            ButtonVariant.Ghost, disabled: segs.Count == 0, icon: ArcIcons.Copy, cls: "oc-nowrap"),
                        ArcUi.Btn("清空", () => r.LiveSegments.Value = [], ButtonVariant.Ghost, disabled: segs.Count == 0, cls: "oc-nowrap")
                    ])
                ]),
                Div(@class: "oc-tx-subbar", children:
                [
                    ArcUi.Text(r.PipelineDetail.Value)
                ])
            ]),
            new AwAUI.UI.Div
            {
                Class = "oc-scroll",
                Style = "flex:1;min-height:0;padding:12px 14px;overflow-y:auto;",
                ScrollController = _scroll,
                Children = new NodeList([body])
            }
        ]);
    }
}
