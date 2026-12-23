using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenCap.App.Shell;

/// <summary>
/// Real Windows taskbar icon + system tray icon controller using pure Win32 P/Invoke:
///   - Swaps BOTH window taskbar icon (WM_SETICON ICON_SMALL + ICON_BIG) and system tray icon
///     between normal (blue/idle) and RED (recording/paused) so the user can tell at a glance!
///   - Left-click / double-click tray icon restores window.
///   - Right-click tray icon offers Show, Start/Stop Recording, Pause/Resume, and Quit.
/// </summary>
public sealed class DesktopTrayController : IDisposable
{
    private const int WM_DESTROY = 0x0002;
    private const int WM_SETICON = 0x0080;
    private const int WM_COMMAND = 0x0111;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_APP = 0x8000;
    private const int WM_TRAY = WM_APP + 101;
    private const int WM_QUIT_LOOP = WM_APP + 102;
    private const int WM_UPDATE_HOTKEYS = WM_APP + 103;
    private const uint WDA_NONE = 0x00;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    private const int CMD_SHOW = 1001;
    private const int CMD_TOGGLE_REC = 1002;
    private const int CMD_TOGGLE_PAUSE = 1003;
    private const int CMD_QUIT = 1004;

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    private readonly Action _onToggleRecord;
    private readonly Action _onTogglePause;
    private readonly Action _onQuit;
    private readonly Thread? _thread;
    private WndProcDelegate? _wndProcKeepAlive;
    private nint _trayHwnd;
    private nint _idleIconSmall, _idleIconBig;
    private nint _recIconSmall, _recIconBig;
    private volatile bool _isRecording;
    private volatile bool _isPaused;
    private volatile string _tooltip = "OpenCap · 待机就绪";
    private readonly object _trayGate = new();
    private bool _trayAdded;
    private volatile bool _disposed;
    private volatile string _hotkeyRecord = "Ctrl+Alt+F9";
    private volatile string _hotkeyPause = "Ctrl+Alt+F10";
    public string HotkeyStatus { get; private set; } = "";

    public DesktopTrayController(Action onToggleRecord, Action onTogglePause, Action onQuit)
    {
        _onToggleRecord = onToggleRecord;
        _onTogglePause = onTogglePause;
        _onQuit = onQuit;
        if (!OperatingSystem.IsWindows()) return;

        string idlePath = Path.Combine(AppContext.BaseDirectory, "Assets", "opencap.ico");
        string recPath = Path.Combine(AppContext.BaseDirectory, "Assets", "opencap-recording.ico");
        _idleIconSmall = LoadIconFile(idlePath, 32);
        _idleIconBig = LoadIconFile(idlePath, 256);
        _recIconSmall = LoadIconFile(recPath, 32);
        _recIconBig = LoadIconFile(recPath, 256);

        _thread = new Thread(RunMessageLoop) { IsBackground = true, Name = "OpenCap-Tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void UpdateState(bool recording, bool paused, string durationText)
    {
        if (!OperatingSystem.IsWindows() || _disposed) return;
        _isRecording = recording;
        _isPaused = paused;
        _tooltip = recording
            ? (paused ? $"OpenCap · 已暂停 ({durationText})" : $"OpenCap · 正在录制 ({durationText})")
            : "OpenCap · 待机就绪";

        ApplyTaskbarIcon(recording);
        UpdateTrayIcon();
    }

    public void UpdateHotkeys(string recordHotkey, string pauseHotkey)
    {
        _hotkeyRecord = recordHotkey;
        _hotkeyPause = pauseHotkey;
        if (_trayHwnd != 0) PostMessageW(_trayHwnd, WM_UPDATE_HOTKEYS, 0, 0);
    }

    public static bool ApplyCaptureExclusion(bool exclude)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return false;
        try
        {
            nint mainHwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (mainHwnd == 0) return false;
            return SetWindowDisplayAffinity(mainHwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch { return false; }
    }

    public void ApplyTaskbarIcon(bool recording)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            nint mainHwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (mainHwnd == 0) return;
            nint small = recording ? _recIconSmall : _idleIconSmall;
            nint big = recording ? _recIconBig : _idleIconBig;
            if (small != 0) SendMessageW(mainHwnd, WM_SETICON, ICON_SMALL, small);
            if (big != 0) SendMessageW(mainHwnd, WM_SETICON, ICON_BIG, big);
        }
        catch { }
    }

    private void RunMessageLoop()
    {
        string cls = "OpenCapTrayMsgClass_" + Environment.ProcessId;
        _wndProcKeepAlive = WndProc;
        nint hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
            hInstance = hInst,
            lpszClassName = cls
        };
        RegisterClassExW(ref wc);
        _trayHwnd = CreateWindowExW(0, cls, "OpenCapTray", 0, 0, 0, 0, 0, 0, 0, hInst, 0);
        if (_trayHwnd == 0) return;

        // Wait briefly for main window handle to exist, then apply crisp full-size taskbar icon!
        for (int i = 0; i < 40 && !_disposed; i++)
        {
            if (Process.GetCurrentProcess().MainWindowHandle != 0)
            {
                ApplyTaskbarIcon(_isRecording);
                break;
            }
            Thread.Sleep(150);
        }

        UpdateTrayIcon();
        ApplyHotkeysOnTrayThread();

        while (!_disposed && GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        UnregisterHotKey(_trayHwnd, 1);
        UnregisterHotKey(_trayHwnd, 2);

        lock (_trayGate)
        {
            if (_trayAdded)
            {
                var del = new NOTIFYICONDATAW { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = _trayHwnd, uID = 1 };
                Shell_NotifyIconW(NIM_DELETE, ref del);
                _trayAdded = false;
            }
            if (_trayHwnd != 0) { DestroyWindow(_trayHwnd); _trayHwnd = 0; }
            DestroyIconsLocked();
        }
    }

    private void UpdateTrayIcon()
    {
        lock (_trayGate)
        {
            if (_trayHwnd == 0 || _disposed) return;
            nint icon = _isRecording ? _recIconSmall : _idleIconSmall;
            if (icon == 0) return;
            string tip = _tooltip;
            if (tip.Length > 120) tip = tip[..120];
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _trayHwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAY,
                hIcon = icon,
                szTip = tip
            };
            if (!_trayAdded)
                _trayAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
            else
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_TRAY)
        {
            int evt = (int)(lParam.ToInt64() & 0xFFFF);
            if (evt is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
                RestoreMainWindow();
            else if (evt == WM_RBUTTONUP)
                ShowContextMenu(hWnd);
            return 0;
        }
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == 1) UiDispatcher.Post(_onToggleRecord);
            else if (id == 2) UiDispatcher.Post(_onTogglePause);
            return 0;
        }
        if (msg == WM_UPDATE_HOTKEYS)
        {
            ApplyHotkeysOnTrayThread();
            return 0;
        }
        if (msg == WM_COMMAND)
        {
            HandleCommand((int)(wParam.ToInt64() & 0xFFFF));
            return 0;
        }
        if (msg == WM_QUIT_LOOP || msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(nint hWnd)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, _tooltip);
            AppendMenuW(menu, MF_SEPARATOR, 0, "");
            AppendMenuW(menu, MF_STRING, CMD_SHOW, "显示 OpenCap");
            AppendMenuW(menu, MF_STRING, CMD_TOGGLE_REC, _isRecording ? "停止并保存录制" : "开始录制");
            if (_isRecording)
                AppendMenuW(menu, MF_STRING, CMD_TOGGLE_PAUSE, _isPaused ? "继续录制" : "暂停录制");
            AppendMenuW(menu, MF_SEPARATOR, 0, "");
            AppendMenuW(menu, MF_STRING, CMD_QUIT, "退出");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hWnd);
            uint cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, 0, hWnd, 0);
            if (cmd != 0) HandleCommand((int)cmd);
        }
        finally { DestroyMenu(menu); }
    }

    private void ApplyHotkeysOnTrayThread()
    {
        if (_trayHwnd == 0) return;
        UnregisterHotKey(_trayHwnd, 1);
        UnregisterHotKey(_trayHwnd, 2);
        bool ok1 = TryParseHotkey(_hotkeyRecord, out uint m1, out uint k1) && RegisterHotKey(_trayHwnd, 1, m1 | MOD_NOREPEAT, k1);
        bool ok2 = TryParseHotkey(_hotkeyPause, out uint m2, out uint k2) && RegisterHotKey(_trayHwnd, 2, m2 | MOD_NOREPEAT, k2);
        HotkeyStatus = (ok1 && ok2)
            ? $"全局快捷键已生效：{_hotkeyRecord} 开始/停止，{_hotkeyPause} 暂停/继续"
            : $"快捷键部分冲突或无效（{_hotkeyRecord}:{(ok1 ? "✓" : "×")} / {_hotkeyPause}:{(ok2 ? "✓" : "×")}）";
    }

    private static bool TryParseHotkey(string spec, out uint modifiers, out uint vk)
    {
        modifiers = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        foreach (string raw in spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string t = raw.ToUpperInvariant();
            if (t is "CTRL" or "CONTROL") modifiers |= MOD_CONTROL;
            else if (t == "ALT") modifiers |= MOD_ALT;
            else if (t == "SHIFT") modifiers |= MOD_SHIFT;
            else if (t.Length == 1 && char.IsAsciiLetterOrDigit(t[0])) vk = t[0];
            else if (t.StartsWith('F') && int.TryParse(t[1..], out int fn) && fn is >= 1 and <= 24) vk = (uint)(0x70 + fn - 1);
            else return false;
        }
        return vk != 0;
    }

    private void HandleCommand(int cmd)
    {
        switch (cmd)
        {
            case CMD_SHOW: RestoreMainWindow(); break;
            case CMD_TOGGLE_REC: UiDispatcher.Post(_onToggleRecord); break;
            case CMD_TOGGLE_PAUSE: UiDispatcher.Post(_onTogglePause); break;
            case CMD_QUIT: UiDispatcher.Post(_onQuit); break;
        }
    }

    private static void RestoreMainWindow()
    {
        try
        {
            nint mainHwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (mainHwnd == 0) return;
            ShowWindow(mainHwnd, SW_SHOW);
            ShowWindow(mainHwnd, SW_RESTORE);
            SetForegroundWindow(mainHwnd);
        }
        catch { }
    }

    private static nint LoadIconFile(string path, int size)
    {
        if (!File.Exists(path)) return 0;
        nint h = LoadImageW(0, path, IMAGE_ICON, size, size, LR_LOADFROMFILE);
        return h != 0 ? h : LoadImageW(0, path, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
    }

    private void DestroyIconsLocked()
    {
        if (_idleIconSmall != 0) { DestroyIcon(_idleIconSmall); _idleIconSmall = 0; }
        if (_idleIconBig != 0) { DestroyIcon(_idleIconBig); _idleIconBig = 0; }
        if (_recIconSmall != 0) { DestroyIcon(_recIconSmall); _recIconSmall = 0; }
        if (_recIconBig != 0) { DestroyIcon(_recIconBig); _recIconBig = 0; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        nint hwnd = _trayHwnd;
        if (hwnd != 0) PostMessageW(hwnd, WM_QUIT_LOOP, 0, 0);
        else lock (_trayGate) DestroyIconsLocked();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint hMenu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint hMenu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint hMenu, uint flags, int x, int y, int reserved, nint hWnd, nint prcRect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
}
