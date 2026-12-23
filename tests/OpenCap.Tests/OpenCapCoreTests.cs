using System.Diagnostics;
using System.IO.Compression;
using OpenCap.Core.Simple;
using OpenCap.Media;
using Xunit;

namespace OpenCap.Tests;

public sealed class OpenCapCoreTests : IDisposable
{
    private readonly string _tempDir;

    public OpenCapCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OpenCapTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void MeetingStore_RoundTrips_Metadata_Transcript_Summary_Notes_And_Delete()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "library"));
        MeetingMeta meta = store.CreateMeeting("周会讨论", sourceMediaPath: null, durationSeconds: 125.5);

        var segs = new List<SimpleSegment>
        {
            new() { StartMs = 0, EndMs = 3000, Speaker = "张三", Text = "今天确认 Q4 目标与排期。" },
            new() { StartMs = 3200, EndMs = 6000, Speaker = "李四", Text = "同意，我们先清理旧架构。", Deleted = true }
        };
        store.SaveTranscript(meta, segs);
        store.SaveSummary(meta, "# 会议纪要\n- 确认 Q4 目标");
        store.SaveNotes(meta, "会后联系设计同学");

        List<MeetingMeta> listed = store.ListMeetings();
        Assert.Single(listed);
        Assert.Equal("周会讨论", listed[0].Title);

        MeetingDetail detail = store.LoadDetail(listed[0]);
        Assert.Equal(2, detail.Segments.Count);
        Assert.True(detail.Segments[1].Deleted);
        Assert.Contains("Q4 目标", detail.SummaryMarkdown);
        Assert.Equal("会后联系设计同学", detail.Notes);

        store.RenameMeeting(listed[0], "季度产品周会");
        Assert.Equal("季度产品周会", store.ListMeetings()[0].Title);

        store.DeleteMeeting(listed[0]);
        Assert.Empty(store.ListMeetings());
    }

    [Fact]
    public void MeetingSearchIndex_Finds_Chinese_Substrings()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "lib_search"));
        MeetingMeta meta = store.CreateMeeting("架构重构评审");
        store.SaveTranscript(meta,
        [
            new() { StartMs = 1500, EndMs = 4000, Text = "我们决定保留本地离线识别模型。" },
            new() { StartMs = 5000, EndMs = 7000, Text = "这句已删除不应出现。", Deleted = true }
        ]);
        store.SaveSummary(meta, "结论：采用 FFmpeg 命令行做裁剪。");

        using var index = new MeetingSearchIndex(Path.Combine(_tempDir, "search.sqlite3"));
        index.Rebuild(store);

        Assert.NotEmpty(index.Search("离线识别"));
        Assert.NotEmpty(index.Search("FFmpeg"));
        Assert.Empty(index.Search("不应出现"));
    }

    [Fact]
    public void SimpleExporter_Writes_Txt_Md_Srt_Json_And_Valid_Docx()
    {
        var meta = new MeetingMeta { Title = "导出测试", FolderPath = _tempDir, DurationSeconds = 10 };
        var detail = new MeetingDetail(meta,
        [
            new() { StartMs = 0, EndMs = 2500, Speaker = "王五", Text = "第一句内容" },
            new() { StartMs = 3000, EndMs = 5000, Speaker = "王五", Text = "被删除句", Deleted = true }
        ], "## 摘要\n- 完成了测试", "");

        string txt = Path.Combine(_tempDir, "out.txt");
        string md = Path.Combine(_tempDir, "out.md");
        string srt = Path.Combine(_tempDir, "out.srt");
        string json = Path.Combine(_tempDir, "out.json");
        string docx = Path.Combine(_tempDir, "out.docx");

        SimpleExporter.ExportTranscript(txt, detail);
        SimpleExporter.ExportTranscript(md, detail);
        SimpleExporter.ExportTranscript(srt, detail);
        SimpleExporter.ExportTranscript(json, detail);
        SimpleExporter.ExportTranscript(docx, detail);

        Assert.Contains("第一句内容", File.ReadAllText(txt));
        Assert.DoesNotContain("被删除句", File.ReadAllText(txt));
        Assert.Contains("# 导出测试", File.ReadAllText(md));
        Assert.Contains("00:00:00,000 --> 00:00:02,500", File.ReadAllText(srt));
        Assert.Contains("第一句内容", File.ReadAllText(json));

        using ZipArchive zip = ZipFile.OpenRead(docx);
        Assert.Contains(zip.Entries, e => e.FullName == "word/document.xml");
    }

    [Fact]
    public async Task FfmpegCli_Probe_Waveform_SingleCut_And_MultiRangeTrim_Work()
    {
        string? ffmpeg = FfmpegCli.FindFfmpeg();
        if (ffmpeg is null) return;

        string sample = Path.Combine(_tempDir, "sample.mp4");
        using (var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }
        })
        {
            foreach (string a in new[]
            {
                "-y", "-f", "lavfi", "-i", "color=c=blue:s=320x240:r=15:d=4",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-shortest", sample
            }) proc.StartInfo.ArgumentList.Add(a);
            proc.Start();
            await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, proc.ExitCode);
        }

        MediaProbeInfo info = await FfmpegCli.ProbeAsync(sample, TestContext.Current.CancellationToken);
        Assert.True(info.HasVideo);
        Assert.True(info.HasAudio);
        Assert.InRange(info.DurationSeconds, 3.5, 4.5);

        float[] peaks = await FfmpegCli.ExtractWaveformAsync(sample, barCount: 40, TestContext.Current.CancellationToken);
        Assert.Equal(40, peaks.Length);
        Assert.Contains(peaks, p => p > 0.5f);

        string singleCut = Path.Combine(_tempDir, "cut_single.mp4");
        await FfmpegCli.TrimSingleRangeAsync(sample, singleCut, 500, 2500, fastCopy: false, TestContext.Current.CancellationToken);
        MediaProbeInfo cutInfo = await FfmpegCli.ProbeAsync(singleCut, TestContext.Current.CancellationToken);
        Assert.InRange(cutInfo.DurationSeconds, 1.5, 2.5);

        string multiCut = Path.Combine(_tempDir, "cut_multi.mp4");
        await FfmpegCli.TrimKeepRangesAsync(sample, multiCut,
        [
            new MediaTimeRange(0, 1000),
            new MediaTimeRange(2500, 3500)
        ], TestContext.Current.CancellationToken);
        MediaProbeInfo multiInfo = await FfmpegCli.ProbeAsync(multiCut, TestContext.Current.CancellationToken);
        Assert.InRange(multiInfo.DurationSeconds, 1.5, 2.5);

        // Also test multi-segment concat (simulating hot-switch video + audio-only splice!)
        string audioOnly = Path.Combine(_tempDir, "audio_only.m4a");
        await FfmpegCli.ExtractAudioAsync(singleCut, audioOnly, TestContext.Current.CancellationToken);
        string spliced = Path.Combine(_tempDir, "spliced.mp4");
        await FfmpegCli.ConcatMediaAsync([singleCut, audioOnly], spliced, TestContext.Current.CancellationToken);
        MediaProbeInfo splicedInfo = await FfmpegCli.ProbeAsync(spliced, TestContext.Current.CancellationToken);
        Assert.True(splicedInfo.HasVideo);
        Assert.True(splicedInfo.HasAudio);
        Assert.InRange(splicedInfo.DurationSeconds, 3.2, 4.8);
    }

    [Fact]
    public void AppSettings_Migrates_And_Switches_Multiple_AiProfiles()
    {
        string path = Path.Combine(_tempDir, "settings.json");
        var cfg = new AppSettings
        {
            AiProtocol = "OpenAI",
            AiBaseUrl = "https://api.openai.com/v1",
            AiModel = "gpt-4o-mini",
            AiApiKey = "sk-test"
        };
        AiProfile first = cfg.EnsureActiveAiProfile();
        Assert.Equal("OpenAI", first.Name);
        Assert.Single(cfg.AiProfiles);

        var second = new AiProfile { Name = "DeepSeek", Protocol = "Anthropic", BaseUrl = "https://api.deepseek.com/anthropic/v1", Model = "deepseek-chat", CachedModels = ["deepseek-chat", "deepseek-reasoner"] };
        cfg.AiProfiles.Add(second);
        cfg.SyncLegacyAiFields(second);
        cfg.Save(path);

        AppSettings reloaded = AppSettings.Load(path);
        Assert.Equal(2, reloaded.AiProfiles.Count);
        Assert.Equal("deepseek-chat", reloaded.EnsureActiveAiProfile().Model);
        Assert.Equal(2, reloaded.EnsureActiveAiProfile().CachedModels.Count);
    }
}
