using AwA.Arc;
using AwAUI.UI;
using OpenCap.AI;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Speech;
using static OpenCap.App.Shell.ArcUi;
using ArcMarkdown = AwA.Arc.Markdown;

namespace OpenCap.App.Shell.Pages;

/// <summary>
/// Clean, dead-simple Capwise-style Library, Cut &amp; Splice Workbench:
///   - Removed confusing fake waveform &amp; A/B endpoints completely.
///   - 逐字稿与快剪: check to keep, uncheck to cut, click edit to fix typos, 1-click FFmpeg export + subtitle export.
///   - 多段拼接: add 2+ video/audio clips -> reorder -> 1-click FFmpeg concat.
///   - AI 纪要: AwA.Arc.Markdown + multi-profile AI selector + bottom composer.
///   - 说话人: always responsive; clear action to transcribe if empty, or run Sherpa-ONNX diarization + rename.
///   - 笔记: auto-saved notes.txt.
/// </summary>
public sealed class LibraryPage : Component
{
    public AppState State { get; set; } = null!;

    private readonly State<string> _query = new("");
    private readonly State<string> _tab = new("transcript");
    private readonly State<int> _rev = new(0);
    private readonly State<bool> _busy = new(false);
    private readonly State<string> _status = new("");
    private readonly State<bool> _editSummary = new(false);
    private readonly State<string> _aiPrompt = new("");
    private readonly State<bool> _showEditTitle = new(false);
    private readonly State<string> _titleDraft = new("");
    private readonly State<string> _editingSegId = new("");
    private readonly State<string> _segTextDraft = new("");
    private readonly State<string> _renameDraft = new("");
    private readonly State<string> _renameTarget = new("");
    private readonly State<int> _speakerCount = new(0);
    private readonly State<List<string>> _spliceClips = new([]);

    private MeetingDetail? _detail;
    private string _loadedFolder = "";
    private CancellationTokenSource? _cts;

    protected override void OnMount()
    {
        List<MeetingMeta> all = State.Store.ListMeetings();
        if (State.SelectedMeeting.Value is null && all.Count > 0)
            State.SelectedMeeting.Value = all[0];
        else if (State.SelectedMeeting.Value is { } current)
            LoadMeetingCore(current);
    }

    protected override void OnUnmount() => _cts?.Cancel();

    private void LoadMeetingCore(MeetingMeta meta)
    {
        _loadedFolder = meta.FolderPath;
        _detail = State.Store.LoadDetail(meta);
        _status.Value = "";
        _showEditTitle.Value = false;
        _titleDraft.Value = meta.Title;
        _editingSegId.Value = "";
    }

    protected override Node Build()
    {
        _ = _rev.Value;
        _ = State.MeetingsRev.Value;
        MeetingMeta? stateSel = State.SelectedMeeting.Value;
        if (stateSel is not null && stateSel.FolderPath != _loadedFolder)
        {
            _loadedFolder = stateSel.FolderPath;
            _detail = State.Store.LoadDetail(stateSel);
            MeetingMeta captured = stateSel;
            UiDispatcher.Post(() =>
            {
                _status.Value = "";
                _showEditTitle.Value = false;
                _titleDraft.Value = captured.Title;
                _editingSegId.Value = "";
            });
        }

        string q = _query.Value;
        List<MeetingMeta> all = State.Store.ListMeetings();
        List<MeetingMeta> visible;
        Dictionary<string, string>? hitSnippets = null;

        if (string.IsNullOrWhiteSpace(q))
        {
            visible = all;
        }
        else
        {
            List<SearchHit> hits = State.Search.Search(q);
            var hitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            hitSnippets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (SearchHit h in hits)
            {
                hitIds.Add(h.MeetingId);
                hitSnippets.TryAdd(h.MeetingId, $"[{h.Kind}] {h.Snippet}");
            }
            visible = all.Where(m => hitIds.Contains(m.Id) || m.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        MeetingMeta? selected = _detail?.Meta;
        if (selected is not null && !all.Any(m => m.FolderPath == selected.FolderPath))
        {
            _detail = null;
            _loadedFolder = "";
            selected = null;
        }

        return Div(@class: "oc-page", children:
        [
            Div(@class: "oc-toolbar", children:
            [
                Div(style: "width:300px;", children:
                [
                    ArcUi.InputField(q, v => _query.Value = v, "搜索会议标题、逐字稿、纪要或笔记…")
                ]),
                ArcUi.Text($"共 {visible.Count} 场会议", "oc-caption"),
                Div(@class: "oc-grow"),
                ArcUi.Btn("导入媒体", () => _ = ImportMediaAsync(), ButtonVariant.Secondary, icon: ArcIcons.Upload, disabled: _busy.Value),
                ArcUi.Btn("刷新", () => State.RefreshLibrary(), ButtonVariant.Ghost, icon: ArcIcons.RefreshCw)
            ]),

            Div(@class: "oc-split", children:
            [
                Div(@class: "oc-list-pane", children:
                    visible.Count == 0
                        ? [ArcUi.Empty(ArcIcons.Folder, "暂无会议", string.IsNullOrWhiteSpace(q) ? "录制或导入音视频后，会议将自动出现在这里。" : "没有匹配的搜索结果。")]
                        : visible.Select(m =>
                        {
                            bool active = selected?.FolderPath == m.FolderPath;
                            string? snippet = hitSnippets is not null && hitSnippets.TryGetValue(m.Id, out string? sn) ? sn : null;
                            return Div(@class: active ? "oc-item oc-item-active" : "oc-item",
                                onClick: _ =>
                                {
                                    State.SelectedMeeting.Value = m;
                                    _rev.Value++;
                                },
                                children:
                                [
                                    ArcUi.Text(m.Title, "oc-h2", "font-size:13px;"),
                                    ArcUi.Text($"{m.CreatedAt:MM-dd HH:mm} · {m.DurationLabel} · {m.SizeLabel}", "oc-caption"),
                                    snippet is not null ? ArcUi.Text(snippet, "oc-caption", "color:var(--arc-accent);") : Div()
                                ]);
                        }).ToArray()),

                Div(@class: "oc-detail-pane", children:
                    _detail is null
                        ? [BuildSpliceOnlyHint()]
                        : BuildDetail(_detail))
            ])
        ]);
    }

    private Node BuildSpliceOnlyHint()
        => Div(@class: "oc-col oc-grow", style: "gap:12px;", children:
        [
            ArcUi.Empty(ArcIcons.FileText, "选择一场会议", "在左侧点击会议查看逐字稿快剪、多段拼接、AI 纪要和说话人分析。"),
            BuildSpliceCard(null)
        ]);

    private Node[] BuildDetail(MeetingDetail detail)
    {
        MeetingMeta meta = detail.Meta;
        string tab = _tab.Value;
        bool hasMedia = !string.IsNullOrWhiteSpace(meta.MediaPath) && File.Exists(meta.MediaPath);
        int delCount = detail.Segments.Count(s => s.Deleted);

        Node titleRow = _showEditTitle.Value
            ? ArcUi.Row(
                Div(style: "width:320px;", children: [ArcUi.InputField(_titleDraft.Value, v => _titleDraft.Value = v, "输入新标题", onSubmit: SaveRename)]),
                ArcUi.Btn("保存", SaveRename, ButtonVariant.Primary),
                ArcUi.Btn("取消", () => _showEditTitle.Value = false, ButtonVariant.Ghost))
            : ArcUi.Row(
                ArcUi.Text(meta.Title, "oc-h1"),
                ArcUi.Btn("", () => { _titleDraft.Value = meta.Title; _showEditTitle.Value = true; }, ButtonVariant.Ghost, icon: ArcIcons.Pencil));

        return
        [
            ArcUi.Row(
                Div(@class: "oc-col oc-grow", style: "gap:2px;", children:
                [
                    titleRow,
                    ArcUi.Text($"{meta.CreatedAt:yyyy-MM-dd HH:mm} · 时长 {meta.DurationLabel} · {meta.SizeLabel} · {detail.Segments.Count} 句" + (delCount > 0 ? $"（将剪掉 {delCount} 句）" : ""), "oc-caption")
                ]),
                hasMedia ? ArcUi.Btn("外部播放", () => OpenShell(meta.MediaPath), ButtonVariant.Secondary, icon: ArcIcons.Play) : Div(),
                ArcUi.Btn("打开文件夹", () => OpenShell(meta.FolderPath), ButtonVariant.Ghost, icon: ArcIcons.FolderOpen),
                ArcUi.Btn("删除", () => DeleteCurrent(meta), ButtonVariant.Ghost, icon: ArcIcons.Trash2, disabled: _busy.Value)),

            ArcUi.Row(
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Value = tab,
                    ValueChanged = v => { _tab.Value = v; _rev.Value++; },
                    Options =
                    [
                        new SegmentedOption("transcript", "逐字稿与快剪", ArcIcons.ScanText),
                        new SegmentedOption("splice", "多段拼接", ArcIcons.Layers),
                        new SegmentedOption("ai", "AI 纪要", ArcIcons.Sparkles),
                        new SegmentedOption("speakers", "说话人", ArcIcons.Users),
                        new SegmentedOption("notes", "笔记", ArcIcons.Pencil)
                    ]
                },
                _busy.Value ? ArcUi.Btn("取消任务", () => _cts?.Cancel(), ButtonVariant.Danger, icon: ArcIcons.X) : Div(),
                string.IsNullOrWhiteSpace(_status.Value) ? Div() : ArcUi.Text(_status.Value, "oc-caption oc-grow")),

            tab switch
            {
                "splice" => BuildSpliceTab(meta),
                "ai" => BuildAiTab(detail),
                "speakers" => BuildSpeakersTab(detail, hasMedia),
                "notes" => BuildNotesTab(detail),
                _ => BuildTranscriptTab(detail, hasMedia)
            }
        ];
    }

    private Node BuildTranscriptTab(MeetingDetail detail, bool hasMedia)
    {
        MeetingMeta meta = detail.Meta;
        List<SimpleSegment> segs = detail.Segments;
        int totalCount = segs.Count;
        int delCount = segs.Count(s => s.Deleted);
        int keepCount = totalCount - delCount;
        long keepMs = segs.Where(s => !s.Deleted).Sum(s => Math.Max(0, (s.EndMs > s.StartMs ? s.EndMs : s.StartMs + 2500) - s.StartMs));
        bool busy = _busy.Value;

        Node segList = segs.Count == 0
            ? ArcUi.Empty(ArcIcons.ScanText, "当前会议暂无逐字稿",
                hasMedia ? "点击下方按钮用本地离线模型一键识别，识别后即可勾选文字快速剪掉不需要的片段。" : "未找到关联音视频文件。",
                hasMedia ? ArcUi.Btn("去文件转写（离线高精度）", () => State.SendToTranscribe(meta.MediaPath), ButtonVariant.Primary, icon: ArcIcons.FilePlay) : null)
            : Div(@class: "oc-col", style: "gap:6px;", children:
                segs.Select(seg =>
                {
                    bool editing = _editingSegId.Value == seg.Id;
                    return Div(@class: seg.Deleted ? "oc-seg oc-seg-del" : "oc-seg", children:
                    [
                        ArcUi.CheckboxField("", !seg.Deleted, keep =>
                        {
                            seg.Deleted = !keep;
                            State.Store.SaveTranscript(meta, detail.Segments);
                            _rev.Value++;
                        }),
                        ArcUi.Text(seg.TimeLabel, "oc-seg-time"),
                        Div(@class: "oc-col oc-grow", style: "gap:3px;", children:
                        [
                            string.IsNullOrWhiteSpace(seg.Speaker) ? Div() : ArcUi.Text(seg.Speaker, "oc-accent", "font-size:11.5px;"),
                            editing
                                ? ArcUi.Row(
                                    Div(@class: "oc-grow", children:
                                    [
                                        ArcUi.InputField(_segTextDraft.Value, v => _segTextDraft.Value = v, "修改文字…", onSubmit: () => SaveSegmentText(detail, seg))
                                    ]),
                                    ArcUi.Btn("保存", () => SaveSegmentText(detail, seg), ButtonVariant.Primary),
                                    ArcUi.Btn("取消", () => { _editingSegId.Value = ""; _rev.Value++; }, ButtonVariant.Ghost))
                                : ArcUi.Text(seg.Text, style: seg.Deleted ? "font-size:13px;line-height:1.5;text-decoration:line-through;" : "font-size:13px;line-height:1.5;")
                        ]),
                        !editing
                            ? ArcUi.Btn("", () => { _editingSegId.Value = seg.Id; _segTextDraft.Value = seg.Text; _rev.Value++; }, ButtonVariant.Ghost, icon: ArcIcons.Pencil)
                            : Div()
                    ]);
                }).ToArray());

        return Div(@class: "oc-col oc-grow", style: "min-height:0;gap:10px;", children:
        [
            // Simple Capwise-style clip action strip (no confusing fake waveform!)
            Div(@class: "oc-subcard", style: "gap:8px;flex-shrink:0;", children:
            [
                ArcUi.RowWrap(
                    ArcUi.Text(totalCount > 0 ? $"已保留 {keepCount} / {totalCount} 句 · 预计成品 {SimpleSegment.FormatTime(keepMs)}" : "文字快剪：取消勾选即剪掉对应音视频片段（原文件永不改动）", "oc-h2", "font-size:12.5px;"),
                    Div(@class: "oc-grow"),
                    totalCount > 0 ? ArcUi.Btn("全选保留", () => SetAllDeleted(detail, false), ButtonVariant.Ghost) : Div(),
                    totalCount > 0 ? ArcUi.Btn("反选", () => InvertDeleted(detail), ButtonVariant.Ghost) : Div(),
                    totalCount > 0 ? ArcUi.Btn("全文 AI 校对", () => _ = RunContextCorrectAsync(detail), ButtonVariant.Secondary, disabled: busy, icon: ArcIcons.Sparkles) : Div(),
                    ArcUi.Btn(delCount > 0 ? $"导出剪辑成品（删 {delCount} 句）" : "导出剪辑成品",
                        () => _ = TrimByTextAsync(detail),
                        delCount > 0 ? ButtonVariant.Primary : ButtonVariant.Secondary,
                        disabled: busy || !hasMedia || totalCount == 0 || keepCount == 0,
                        icon: ArcIcons.Download),
                    ArcUi.Btn("导出音频 (.m4a)", () => _ = ExtractAudioAsync(detail), ButtonVariant.Secondary, disabled: busy || !hasMedia, icon: ArcIcons.Volume2)),
                ArcUi.Row(
                    ArcUi.Text("导出字幕 / 文档：", "oc-caption"),
                    ArcUi.Btn("TXT", () => _ = ExportTranscriptAsync(detail, "txt"), ButtonVariant.Ghost, disabled: totalCount == 0),
                    ArcUi.Btn("MD", () => _ = ExportTranscriptAsync(detail, "md"), ButtonVariant.Ghost, disabled: totalCount == 0),
                    ArcUi.Btn("SRT", () => _ = ExportTranscriptAsync(detail, "srt"), ButtonVariant.Ghost, disabled: totalCount == 0),
                    ArcUi.Btn("JSON", () => _ = ExportTranscriptAsync(detail, "json"), ButtonVariant.Ghost, disabled: totalCount == 0),
                    ArcUi.Btn("DOCX", () => _ = ExportTranscriptAsync(detail, "docx"), ButtonVariant.Ghost, disabled: totalCount == 0))
            ]),

            Div(@class: "oc-card-flush oc-grow", style: "min-height:0;", children:
            [
                Div(@class: "oc-scroll", style: "padding:10px 12px;", children: [segList])
            ])
        ]);
    }

    private Node BuildSpliceTab(MeetingMeta meta)
        => Div(@class: "oc-col oc-grow", style: "min-height:0;gap:10px;", children:
        [
            BuildSpliceCard(meta)
        ]);

    private Node BuildSpliceCard(MeetingMeta? currentMeta)
    {
        List<string> clips = _spliceClips.Value;
        bool busy = _busy.Value;
        bool canAddCurrent = currentMeta is not null && !string.IsNullOrWhiteSpace(currentMeta.MediaPath) && File.Exists(currentMeta.MediaPath);

        return Div(@class: "oc-card-flush oc-grow", style: "min-height:0;", children:
        [
            Div(@class: "oc-card-head", children:
            [
                ArcUi.Text($"多段音视频拼接（已添加 {clips.Count} 个片段）", "oc-h2"),
                ArcUi.Row(
                    canAddCurrent ? ArcUi.Btn("+ 加入当前会议", () =>
                    {
                        var next = clips.ToList();
                        next.Add(currentMeta!.MediaPath);
                        _spliceClips.Value = next;
                    }, ButtonVariant.Secondary) : Div(),
                    ArcUi.Btn("添加文件", () => _ = AddSpliceFileAsync(), ButtonVariant.Secondary, icon: ArcIcons.Plus, disabled: busy),
                    ArcUi.Btn("清空", () => _spliceClips.Value = [], ButtonVariant.Ghost, disabled: clips.Count == 0 || busy),
                    ArcUi.Btn("一键拼接导出", () => _ = RunSpliceAsync(), ButtonVariant.Primary, disabled: busy || clips.Count < 2, icon: ArcIcons.Download, isLoading: busy))
            ]),
            Div(@class: "oc-scroll oc-col", style: "padding:12px 14px;gap:6px;", children:
                clips.Count == 0
                    ? [ArcUi.Empty(ArcIcons.Layers, "简单拼接多段录屏 / 音频", "添加 2 个及以上视频或音频文件，按列表顺序一键无缝合并为一个成品（FFmpeg 自动统一分辨率与采样率）。")]
                    : clips.Select((path, i) =>
                    {
                        string name = Path.GetFileName(path);
                        string sizeText = File.Exists(path) ? $"{new FileInfo(path).Length / 1_048_576.0:F1} MB" : "文件不存在";
                        return Div(@class: "oc-seg", children:
                        [
                            new Badge { Variant = BadgeVariant.Outline, Children = [ArcUi.Text((i + 1).ToString())] },
                            Div(@class: "oc-col oc-grow", style: "gap:1px;", children:
                            [
                                ArcUi.Text(name, "oc-h2", "font-size:13px;"),
                                ArcUi.Text($"{path} · {sizeText}", "oc-caption")
                            ]),
                            ArcUi.Btn("↑", () => MoveClip(i, -1), ButtonVariant.Ghost, disabled: i == 0 || busy),
                            ArcUi.Btn("↓", () => MoveClip(i, 1), ButtonVariant.Ghost, disabled: i == clips.Count - 1 || busy),
                            ArcUi.Btn("移除", () => RemoveClip(i), ButtonVariant.Ghost, icon: ArcIcons.Trash2, disabled: busy)
                        ]);
                    }).ToArray())
        ]);
    }

    private Node BuildAiTab(MeetingDetail detail)
    {
        bool edit = _editSummary.Value;
        bool busy = _busy.Value;
        bool hasSummary = !string.IsNullOrWhiteSpace(detail.SummaryMarkdown);
        AppSettings cfg = State.Settings;
        AiProfile activeProfile = cfg.EnsureActiveAiProfile();

        return Div(@class: "oc-col oc-grow", style: "min-height:0;gap:10px;", children:
        [
            ArcUi.Row(
                ArcUi.Btn(edit ? "完成编辑" : "编辑纪要", () => _editSummary.Value = !edit, ButtonVariant.Secondary, icon: ArcIcons.Pencil),
                ArcUi.Btn("复制", () => _ = AppHost.CopyTextAsync(detail.SummaryMarkdown), ButtonVariant.Ghost, disabled: !hasSummary, icon: ArcIcons.Copy),
                ArcUi.Btn("导出 MD", () => _ = ExportSummaryAsync(detail, "md"), ButtonVariant.Ghost, disabled: !hasSummary),
                ArcUi.Btn("导出 DOCX", () => _ = ExportSummaryAsync(detail, "docx"), ButtonVariant.Ghost, disabled: !hasSummary),
                Div(@class: "oc-grow"),
                Div(style: "width:210px;", children:
                [
                    ArcUi.SelectOf(cfg.AiProfiles, activeProfile, p => $"{p.Name} · {p.Model}", p =>
                    {
                        cfg.SyncLegacyAiFields(p);
                        cfg.Save();
                        _rev.Value++;
                    }, "选择 AI 模型")
                ]),
                ArcUi.Btn("配置", () => State.ActivePage.Value = StudioPage.Settings, ButtonVariant.Ghost, icon: ArcIcons.Settings)),

            Div(@class: "oc-card-flush oc-grow", style: "min-height:0;", children:
            [
                edit
                    ? Div(@class: "oc-col oc-grow", style: "padding:12px;", children:
                    [
                        ArcUi.TextareaField(detail.SummaryMarkdown, v =>
                        {
                            _detail = detail with { SummaryMarkdown = v };
                            State.Store.SaveSummary(detail.Meta, v);
                        }, "在此编辑 Markdown 会议纪要…", rows: 18)
                    ])
                    : Div(@class: "oc-scroll", style: "padding:14px 18px;", children:
                    [
                        hasSummary
                            ? new ArcMarkdown { Text = detail.SummaryMarkdown }
                            : ArcUi.Empty(ArcIcons.Sparkles, "尚未生成 AI 纪要", "点击下方「生成纪要」或输入自定义要求，仅向所选 AI 服务发送纯文字逐字稿。")
                    ])
            ]),

            ArcUi.Row(
                Div(@class: "oc-grow", children:
                [
                    ArcUi.InputField(_aiPrompt.Value, v => _aiPrompt.Value = v, "输入指令，例如：提取待办事项并按负责人分组、总结 3 条关键结论…",
                        disabled: busy, onSubmit: () => _ = RunAiAsync(detail, _aiPrompt.Value))
                ]),
                ArcUi.Btn("生成纪要", () => _ = RunAiAsync(detail, ""), ButtonVariant.Primary, disabled: busy || detail.Segments.Count == 0, icon: ArcIcons.Sparkles, isLoading: busy),
                ArcUi.Btn("提问/修改", () => _ = RunAiAsync(detail, _aiPrompt.Value), ButtonVariant.Secondary, disabled: busy || string.IsNullOrWhiteSpace(_aiPrompt.Value)))
        ]);
    }

    private Node BuildSpeakersTab(MeetingDetail detail, bool hasMedia)
    {
        List<InstalledSpeakerModels> models = OfflineSpeakerAnalyzer.FindKnownLocations().ToList();
        var speakerGroups = detail.Segments
            .Where(s => !string.IsNullOrWhiteSpace(s.Speaker))
            .GroupBy(s => s.Speaker)
            .OrderBy(g => g.Key)
            .ToList();
        bool hasSegs = detail.Segments.Count > 0;

        return Div(@class: "oc-col oc-grow", style: "min-height:0;gap:10px;", children:
        [
            ArcUi.SubCard(
                ArcUi.RowWrap(
                    ArcUi.Text(models.Count > 0 ? $"声纹模型：{models[0].DisplayName.Split('·')[0].Trim()}" : "未安装声纹模型（请在设置下载 CAM++）", "oc-caption oc-grow"),
                    ArcUi.Text("人数(0=自动)", "oc-caption"),
                    Div(style: "width:62px;", children:
                    [
                        ArcUi.InputField(_speakerCount.Value.ToString(), v =>
                        {
                            if (int.TryParse(v, out int n)) _speakerCount.Value = Math.Clamp(n, 0, 20);
                        }, "0", _busy.Value)
                    ]),
                    ArcUi.Btn("分析说话人", () => _ = AnalyzeSpeakersAsync(detail, models.FirstOrDefault()), ButtonVariant.Primary,
                        disabled: _busy.Value || !hasMedia || models.Count == 0 || !hasSegs, icon: ArcIcons.Users, isLoading: _busy.Value),
                    ArcUi.Btn("复制带说话人全文", () => _ = AppHost.CopyTextAsync(
                        string.Join("\n", detail.Segments.Where(s => !s.Deleted).Select(s => $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"))),
                        ButtonVariant.Ghost, disabled: !hasSegs, icon: ArcIcons.Copy))),

            Div(@class: "oc-card-flush oc-grow", style: "min-height:0;", children:
            [
                Div(@class: "oc-scroll oc-col", style: "padding:12px 14px;gap:8px;", children:
                    !hasSegs
                        ? [ArcUi.Empty(ArcIcons.Users, "请先生成逐字稿", "当前会议没有逐字稿，暂无法分配说话人标签。点击下方按钮用本地模型离线转写。",
                            hasMedia ? ArcUi.Btn("去文件转写", () => State.SendToTranscribe(detail.Meta.MediaPath), ButtonVariant.Primary, icon: ArcIcons.FilePlay) : null)]
                        : speakerGroups.Count == 0
                            ? [ArcUi.Empty(ArcIcons.Users, "尚未区分说话人", "点击上方「分析说话人」，使用本地 Sherpa-ONNX 声纹聚类自动识别不同发言人，并可一键重命名为真实姓名。")]
                            : speakerGroups.Select(g =>
                            {
                                string spk = g.Key;
                                bool editing = _renameTarget.Value == spk;
                                return Div(@class: "oc-subcard", style: "gap:6px;", children:
                                [
                                    editing
                                        ? ArcUi.Row(
                                            Div(style: "width:220px;", children: [ArcUi.InputField(_renameDraft.Value, v => _renameDraft.Value = v, "输入真实姓名", onSubmit: () => ApplySpeakerRename(detail, spk))]),
                                            ArcUi.Btn("确认重命名", () => ApplySpeakerRename(detail, spk), ButtonVariant.Primary),
                                            ArcUi.Btn("取消", () => { _renameTarget.Value = ""; _rev.Value++; }, ButtonVariant.Ghost))
                                        : ArcUi.Row(
                                            new Badge { Variant = BadgeVariant.Default, Children = [ArcUi.Text(spk)] },
                                            ArcUi.Text($"共 {g.Count()} 句", "oc-caption oc-grow"),
                                            ArcUi.Btn("重命名", () => { _renameTarget.Value = spk; _renameDraft.Value = spk; _rev.Value++; }, ButtonVariant.Ghost, icon: ArcIcons.Pencil)),
                                    ArcUi.Text(string.Join(" ", g.Take(3).Select(s => s.Text)), "oc-caption")
                                ]);
                            }).ToArray())
            ])
        ]);
    }

    private Node BuildNotesTab(MeetingDetail detail)
        => Div(@class: "oc-card-flush oc-grow", style: "padding:12px;gap:8px;min-height:0;", children:
        [
            ArcUi.Row(
                ArcUi.Text("会中 / 会后笔记（自动保存至 notes.txt）", "oc-h2 oc-grow"),
                ArcUi.Btn("复制笔记", () => _ = AppHost.CopyTextAsync(detail.Notes), ButtonVariant.Ghost, icon: ArcIcons.Copy)),
            ArcUi.TextareaField(detail.Notes, v =>
            {
                _detail = detail with { Notes = v };
                State.Store.SaveNotes(detail.Meta, v);
            }, "记录你的补充想法、关键决策、链接或待办…", rows: 20)
        ]);

    private void SaveSegmentText(MeetingDetail detail, SimpleSegment seg)
    {
        seg.Text = _segTextDraft.Value.Trim();
        State.Store.SaveTranscript(detail.Meta, detail.Segments);
        _editingSegId.Value = "";
        _rev.Value++;
    }

    private void SetAllDeleted(MeetingDetail detail, bool deleted)
    {
        foreach (SimpleSegment s in detail.Segments) s.Deleted = deleted;
        State.Store.SaveTranscript(detail.Meta, detail.Segments);
        _rev.Value++;
    }

    private void InvertDeleted(MeetingDetail detail)
    {
        foreach (SimpleSegment s in detail.Segments) s.Deleted = !s.Deleted;
        State.Store.SaveTranscript(detail.Meta, detail.Segments);
        _rev.Value++;
    }

    private void MoveClip(int index, int delta)
    {
        var list = _spliceClips.Value.ToList();
        int target = index + delta;
        if (target < 0 || target >= list.Count) return;
        (list[index], list[target]) = (list[target], list[index]);
        _spliceClips.Value = list;
    }

    private void RemoveClip(int index)
    {
        var list = _spliceClips.Value.ToList();
        if (index >= 0 && index < list.Count) list.RemoveAt(index);
        _spliceClips.Value = list;
    }

    private async Task AddSpliceFileAsync()
    {
        string? p = await AppHost.PickOpenFileAsync("选择要拼接的视频或音频文件");
        if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) return;
        var next = _spliceClips.Value.ToList();
        next.Add(p);
        _spliceClips.Value = next;
    }

    private async Task RunSpliceAsync()
    {
        List<string> clips = _spliceClips.Value;
        if (clips.Count < 2) return;
        string? outPath = await AppHost.PickSaveFileAsync("保存拼接后的成品", $"拼接成品_{DateTime.Now:MMdd_HHmm}.mp4", "mp4");
        if (string.IsNullOrWhiteSpace(outPath)) return;
        await RunBusyAsync($"正在用 FFmpeg 拼接 {clips.Count} 个片段…", async ct =>
        {
            await FfmpegCli.ConcatMediaAsync(clips, outPath, ct);
            _status.Value = "拼接完成：" + Path.GetFileName(outPath);
            AppHost.Toast("拼接完成", Path.GetFileName(outPath), ToastTone.Success);
        });
    }

    private void SaveRename()
    {
        if (_detail is null || string.IsNullOrWhiteSpace(_titleDraft.Value)) return;
        MeetingMeta updated = State.Store.RenameMeeting(_detail.Meta, _titleDraft.Value);
        _detail = _detail with { Meta = updated };
        _showEditTitle.Value = false;
        State.RefreshLibrary();
        AppHost.Toast("已重命名", updated.Title, ToastTone.Success);
    }

    private void DeleteCurrent(MeetingMeta meta)
    {
        State.Store.DeleteMeeting(meta);
        _detail = null;
        _loadedFolder = "";
        State.SelectedMeeting.Value = null;
        State.RefreshLibrary();
        AppHost.Toast("已删除会议", meta.Title);
    }

    private void ApplySpeakerRename(MeetingDetail detail, string oldName)
    {
        string newName = _renameDraft.Value.Trim();
        if (string.IsNullOrEmpty(newName)) return;
        foreach (SimpleSegment seg in detail.Segments)
            if (seg.Speaker == oldName) seg.Speaker = newName;
        State.Store.SaveTranscript(detail.Meta, detail.Segments);
        _renameTarget.Value = "";
        _rev.Value++;
    }

    private async Task ImportMediaAsync()
    {
        string? path = await AppHost.PickOpenFileAsync("导入音视频文件到会议库");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        _busy.Value = true;
        _status.Value = "正在导入媒体…";
        try
        {
            double dur = 0;
            try { dur = (await FfmpegCli.ProbeAsync(path)).DurationSeconds; } catch { }
            MeetingMeta meta = await Task.Run(() => State.Store.CreateMeeting(Path.GetFileNameWithoutExtension(path), path, copyMedia: true, durationSeconds: dur, sourceKind: "imported"));
            State.RefreshLibrary();
            State.SelectedMeeting.Value = meta;
            _status.Value = $"已导入：{meta.Title}";
        }
        catch (Exception ex) { _status.Value = "导入失败：" + ex.Message; }
        finally { _busy.Value = false; }
    }

    private async Task RunContextCorrectAsync(MeetingDetail detail)
    {
        await RunBusyAsync("正在结合整场上下文与热词执行 AI 校对…", async ct =>
        {
            int changed = await AiTranscriptCorrector.CorrectAsync(State.Settings, detail.Segments, ct);
            State.Store.SaveTranscript(detail.Meta, detail.Segments);
            State.RefreshLibrary();
            _status.Value = $"上下文校对完成，修正了 {changed} 处同音/断词。";
            AppHost.Toast("AI 校对完成", _status.Value, ToastTone.Success);
            _rev.Value++;
        });
    }

    private async Task TrimByTextAsync(MeetingDetail detail)
    {
        List<MediaTimeRange> keep = detail.Segments
            .Where(s => !s.Deleted)
            .Select(s => new MediaTimeRange(s.StartMs, s.EndMs > s.StartMs ? s.EndMs : s.StartMs + 2500))
            .ToList();
        if (keep.Count == 0) { _status.Value = "至少保留一句再执行剪辑导出。"; return; }

        string ext = Path.GetExtension(detail.Meta.MediaPath).TrimStart('.');
        if (string.IsNullOrEmpty(ext)) ext = "mp4";
        string? outPath = await AppHost.PickSaveFileAsync("保存剪辑成品", $"{detail.Meta.Title}_剪辑版.{ext}", ext);
        if (string.IsNullOrWhiteSpace(outPath)) return;

        await RunBusyAsync($"正在按勾选保留 {keep.Count} 句并由 FFmpeg 拼接…", async ct =>
        {
            await FfmpegCli.TrimKeepRangesAsync(detail.Meta.MediaPath, outPath, keep, ct);
            _status.Value = "剪辑导出完成：" + Path.GetFileName(outPath);
            AppHost.Toast("剪辑导出成功", Path.GetFileName(outPath), ToastTone.Success);
        });
    }

    private async Task ExtractAudioAsync(MeetingDetail detail)
    {
        string? outPath = await AppHost.PickSaveFileAsync("导出独立音频", $"{detail.Meta.Title}.m4a", "m4a");
        if (string.IsNullOrWhiteSpace(outPath)) return;
        await RunBusyAsync("正在提取 AAC 音频…", async ct =>
        {
            await FfmpegCli.ExtractAudioAsync(detail.Meta.MediaPath, outPath, ct);
            _status.Value = "音频提取完成：" + Path.GetFileName(outPath);
            AppHost.Toast("音频导出成功", Path.GetFileName(outPath), ToastTone.Success);
        });
    }

    private async Task ExportTranscriptAsync(MeetingDetail detail, string ext)
    {
        string? outPath = await AppHost.PickSaveFileAsync($"导出 {ext.ToUpperInvariant()} 逐字稿", $"{detail.Meta.Title}.{ext}", ext);
        if (string.IsNullOrWhiteSpace(outPath)) return;
        SimpleExporter.ExportTranscript(outPath, detail);
        AppHost.Toast("已导出逐字稿", Path.GetFileName(outPath), ToastTone.Success);
    }

    private async Task ExportSummaryAsync(MeetingDetail detail, string ext)
    {
        string? outPath = await AppHost.PickSaveFileAsync($"导出 {ext.ToUpperInvariant()} 会议纪要", $"{detail.Meta.Title}_纪要.{ext}", ext);
        if (string.IsNullOrWhiteSpace(outPath)) return;
        SimpleExporter.ExportMarkdownOrWord(outPath, detail.Meta.Title + " - 会议纪要", detail.SummaryMarkdown);
        AppHost.Toast("已导出纪要", Path.GetFileName(outPath), ToastTone.Success);
    }

    private async Task AnalyzeSpeakersAsync(MeetingDetail detail, InstalledSpeakerModels? model)
    {
        if (model is null) return;
        await RunBusyAsync("正在启动本地说话人声纹分析…", async ct =>
        {
            var progress = new Progress<string>(msg => UiDispatcher.Post(() => _status.Value = msg));
            List<SimpleSpeakerRunner.SpeakerSegmentTurn> turns = await SimpleSpeakerRunner.RunAsync(detail.Meta.MediaPath, model, _speakerCount.Value, 0.55f, progress, ct);
            SimpleSpeakerRunner.ApplyToSegments(detail.Segments, turns);
            State.Store.SaveTranscript(detail.Meta, detail.Segments);
            _status.Value = $"说话人分析完成，检测到 {turns.Select(t => t.SpeakerId).Distinct().Count()} 位发言人。";
            AppHost.Toast("说话人分析完成", _status.Value, ToastTone.Success);
            _rev.Value++;
        });
    }

    private async Task RunAiAsync(MeetingDetail detail, string customPrompt)
    {
        AiProfile prof = State.Settings.EnsureActiveAiProfile();
        if (string.IsNullOrWhiteSpace(prof.ApiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
        {
            _status.Value = "请先前往「设置与模型 → AI 服务」填写 API 地址与 Key。";
            return;
        }
        string transcriptText = string.Join("\n", detail.Segments.Where(s => !s.Deleted)
            .Select(s => $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"));
        if (transcriptText.Length > 85_000) transcriptText = transcriptText[..85_000] + "\n…（已截断）";

        string system = "你是严谨的中文会议纪要助手。仅基于提供的会议逐字稿输出结构化 Markdown，不得编造不存在的结论。";
        string prompt = string.IsNullOrWhiteSpace(customPrompt)
            ? (string.IsNullOrWhiteSpace(State.Settings.AiTemplate)
                ? $"请为会议《{detail.Meta.Title}》生成清晰纪要（包含：核心摘要、关键议题与结论、待办事项）。\n\n逐字稿：\n{transcriptText}"
                : $"请按以下模板生成纪要：\n{State.Settings.AiTemplate}\n\n逐字稿：\n{transcriptText}")
            : $"已有纪要：\n{detail.SummaryMarkdown}\n\n用户指令：{customPrompt}\n\n逐字稿：\n{transcriptText}";

        await RunBusyAsync($"正在用 {prof.Name} ({prof.Model}) 流式生成纪要…", async ct =>
        {
            var client = new AiStreamClient();
            AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? AiProtocol.Responses : AiProtocol.Anthropic;
            var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);
            var sb = new System.Text.StringBuilder();
            string result = await client.GenerateAsync(conn, prof.ApiKey, system, prompt, delta =>
            {
                sb.Append(delta);
                string snap = sb.ToString();
                UiDispatcher.Post(() =>
                {
                    _detail = (_detail ?? detail) with { SummaryMarkdown = snap };
                    _rev.Value++;
                });
            }, ct);
            _detail = (_detail ?? detail) with { SummaryMarkdown = result };
            State.Store.SaveSummary(detail.Meta, result);
            _aiPrompt.Value = "";
            State.RefreshLibrary();
            _status.Value = "AI 纪要已生成并保存。";
            _rev.Value++;
        });
    }

    private async Task RunBusyAsync(string startMsg, Func<CancellationToken, Task> work)
    {
        if (_busy.Value) return;
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _busy.Value = true;
        _status.Value = startMsg;
        try { await work(cts.Token); }
        catch (OperationCanceledException) { _status.Value = "任务已取消。"; }
        catch (Exception ex) { _status.Value = "操作失败：" + ex.Message; }
        finally { _busy.Value = false; if (ReferenceEquals(_cts, cts)) _cts = null; cts.Dispose(); }
    }

    private static void OpenShell(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }
}
