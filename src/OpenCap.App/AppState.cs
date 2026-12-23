using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell;

public static class AppHost
{
    public static UIHost? Host { get; private set; }
    public static PlatformServices? Platform => Host?.Platform;
    public static ToastStore Toasts { get; } = new();

    public static void Attach(UIHost host)
    {
        Host = host;
        if (host.Root is { } root)
        {
            try { ArcTheme.Attach(root); } catch (InvalidOperationException) { }
        }
    }

    public static void Toast(string title, string? desc = null, ToastTone tone = ToastTone.Default)
    {
        UiDispatcher.Post(() =>
        {
            try { Toasts.Show(new ToastOptions { Title = title, Description = desc, Tone = tone }); }
            catch { }
        });
    }

    public static async Task<string?> PickOpenFileAsync(string title)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickFilesAsync(new FilePickerOptions { Title = title, AllowMultiple = false, Owner = Host?.Window });
        return res.IsOk && res.Value?.Count > 0 ? res.Value[0].Path : null;
    }

    public static async Task<string?> PickSaveFileAsync(string title, string suggestedName, string ext)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickSaveFileAsync(new FilePickerOptions { Title = title, SuggestedFileName = suggestedName, DefaultExtension = ext, Owner = Host?.Window });
        return res.IsOk ? res.Value?.Path : null;
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickFolderAsync(new FilePickerOptions { Title = title, Owner = Host?.Window });
        return res.IsOk ? res.Value?.Path : null;
    }

    public static async Task CopyTextAsync(string text)
    {
        if (Platform?.Clipboard is { IsSupported: true } cb)
            await cb.SetTextAsync(text);
    }
}

public enum StudioPage { Record, Library, Transcribe, Settings }

/// <summary>Clean single source of truth for the entire OpenCap 5 studio app.</summary>
public sealed class AppState : IDisposable
{
    public AppSettings Settings { get; }
    public MeetingStore Store { get; }
    public MeetingSearchIndex Search { get; }
    public RecordingEngine Recorder { get; }
    public DesktopTrayController Tray { get; }

    public State<StudioPage> ActivePage { get; } = new(StudioPage.Record);
    public State<int> MeetingsRev { get; } = new(0);
    public State<MeetingMeta?> SelectedMeeting { get; } = new((MeetingMeta?)null);
    public State<bool> IsDark { get; } = new(false);
    public string PendingTranscribePath { get; set; } = "";

    public AppState()
    {
        Settings = AppSettings.Load();
        Environment.SetEnvironmentVariable("OPENCAP_MODEL_DIR", Settings.ModelDir);
        Directory.CreateDirectory(Settings.LibraryDir);
        Store = new MeetingStore(Settings.LibraryDir);
        Search = new MeetingSearchIndex(Path.Combine(AppSettings.SettingsDirectory, "search.sqlite3"));
        Tray = new DesktopTrayController(
            onToggleRecord: () =>
            {
                if (Recorder?.IsRecording.Value == true) _ = Recorder.StopAsync();
                else if (Recorder is not null) _ = Recorder.StartAsync();
            },
            onTogglePause: () => Recorder?.TogglePause(),
            onQuit: () =>
            {
                if (Recorder?.IsRecording.Value == true)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Recorder.StopAsync(); } catch { }
                        UiDispatcher.Post(() => Environment.Exit(0));
                    });
                }
                else
                {
                    Environment.Exit(0);
                }
            });
        Recorder = new RecordingEngine(Settings, Store, () =>
        {
            Search.Rebuild(Store);
            MeetingsRev.Value++;
        }, (rec, paused, timer) => Tray.UpdateState(rec, paused, timer));
        Tray.UpdateHotkeys(Settings.HotkeyRecord, Settings.HotkeyPause);
        IsDark.Value = Settings.Theme == "dark";
        AppThemeController.ThemeChanged += OnThemeChanged;

        Task.Run(() =>
        {
            try { Search.Rebuild(Store); } catch { }
        });
    }

    private void OnThemeChanged()
    {
        bool dark = AppThemeController.IsCurrentlyDark();
        Settings.Theme = dark ? "dark" : "light";
        Settings.Save();
        UiDispatcher.Post(() => IsDark.Value = dark);
    }

    public void RefreshLibrary()
    {
        Store.LibraryDir = Settings.LibraryDir;
        Task.Run(() =>
        {
            try { Search.Rebuild(Store); } catch { }
            UiDispatcher.Post(() => MeetingsRev.Value++);
        });
    }

    public void OpenMeeting(MeetingMeta meta)
    {
        SelectedMeeting.Value = meta;
        ActivePage.Value = StudioPage.Library;
    }

    public void SendToTranscribe(string mediaPath)
    {
        PendingTranscribePath = mediaPath;
        ActivePage.Value = StudioPage.Transcribe;
    }

    public void Dispose()
    {
        AppThemeController.ThemeChanged -= OnThemeChanged;
        Tray.Dispose();
        Recorder.Dispose();
        Search.Dispose();
    }
}
