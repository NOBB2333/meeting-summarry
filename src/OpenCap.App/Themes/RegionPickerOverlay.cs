using System.Runtime.InteropServices;
using OpenCap.Core.Recording;

namespace OpenCap.App.Shell;

/// <summary>
/// Interactive full-screen drag-to-select region picker overlay (pure Win32 layered topmost window).
/// Drag left mouse to select any area, release to confirm; press Esc or right-click to cancel.
/// Returns coordinates relative to the specified monitor origin (matching ScreenRecordingRegion).
/// </summary>
public static class RegionPickerOverlay
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_DESTROY = 0x0002;
    private const int VK_ESCAPE = 0x1B;
    private const int IDC_CROSS = 32515;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public nint hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[]? rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam, lParam;
        public uint time;
        public int ptX, ptY;
    }

    public static Task<ScreenRecordingRegion?> PickAsync(int maxWidth, int maxHeight)
    {
        var tcs = new TaskCompletionSource<ScreenRecordingRegion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!OperatingSystem.IsWindows()) { tcs.SetResult(null); return tcs.Task; }

        var thread = new Thread(() =>
        {
            try { tcs.SetResult(RunModal(maxWidth, maxHeight)); }
            catch { tcs.SetResult(null); }
        }) { IsBackground = true, Name = "OpenCap-RegionPicker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static ScreenRecordingRegion? RunModal(int maxWidth, int maxHeight)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(320, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(240, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        bool dragging = false;
        int sx = 0, sy = 0, cx = 0, cy = 0;
        ScreenRecordingRegion? result = null;
        string cls = "OpenCapRegionPicker_" + Guid.NewGuid().ToString("N")[..8];
        nint hInst = GetModuleHandleW(null);
        nint cross = LoadCursorW(0, IDC_CROSS);

        WndProcDelegate proc = (hWnd, msg, wParam, lParam) =>
        {
            switch (msg)
            {
                case WM_ERASEBKGND:
                    return 1;
                case WM_LBUTTONDOWN:
                    dragging = true;
                    sx = cx = (short)(lParam.ToInt64() & 0xFFFF);
                    sy = cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    SetCapture(hWnd);
                    InvalidateRect(hWnd, 0, false);
                    return 0;
                case WM_MOUSEMOVE:
                    if (dragging)
                    {
                        cx = (short)(lParam.ToInt64() & 0xFFFF);
                        cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        InvalidateRect(hWnd, 0, false);
                    }
                    return 0;
                case WM_LBUTTONUP:
                    if (dragging)
                    {
                        dragging = false;
                        ReleaseCapture();
                        int x = Math.Min(sx, cx);
                        int y = Math.Min(sy, cy);
                        int w = Math.Abs(cx - sx);
                        int h = Math.Abs(cy - sy);
                        if (w >= 64 && h >= 64)
                        {
                            // Clamp to primary/selected display even-aligned pixels
                            x = Math.Clamp(x + vx, 0, Math.Max(0, maxWidth - 64));
                            y = Math.Clamp(y + vy, 0, Math.Max(0, maxHeight - 64));
                            w = Math.Clamp(w & ~1, 64, Math.Max(64, maxWidth - x));
                            h = Math.Clamp(h & ~1, 64, Math.Max(64, maxHeight - y));
                            result = new ScreenRecordingRegion(x, y, w, h);
                        }
                        DestroyWindow(hWnd);
                    }
                    return 0;
                case WM_RBUTTONDOWN:
                    DestroyWindow(hWnd);
                    return 0;
                case WM_KEYDOWN:
                    if (wParam.ToInt32() == VK_ESCAPE) DestroyWindow(hWnd);
                    return 0;
                case WM_PAINT:
                {
                    nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                    var bgBrush = CreateSolidBrush(0x0018120C); // dark slate
                    var full = new RECT { Left = 0, Top = 0, Right = vw, Bottom = vh };
                    FillRect(hdc, ref full, bgBrush);
                    DeleteObject(bgBrush);

                    SetBkMode(hdc, 1); // TRANSPARENT
                    SetTextColor(hdc, 0x00FFFFFF);
                    string hint = dragging ? $"松开鼠标确认区域  {Math.Abs(cx - sx)} × {Math.Abs(cy - sy)}   (Esc / 右键取消)" : "按住鼠标左键拖动框选录制区域   (Esc / 右键取消)";
                    TextOutW(hdc, 28, 28, hint, hint.Length);

                    if (dragging)
                    {
                        int rx = Math.Min(sx, cx), ry = Math.Min(sy, cy), rw = Math.Abs(cx - sx), rh = Math.Abs(cy - sy);
                        var selBrush = CreateSolidBrush(0x00805020);
                        var selRect = new RECT { Left = rx, Top = ry, Right = rx + rw, Bottom = ry + rh };
                        FillRect(hdc, ref selRect, selBrush);
                        DeleteObject(selBrush);

                        var pen = CreatePen(0, 3, 0x00FF9038); // crisp blue border
                        nint oldPen = SelectObject(hdc, pen);
                        nint oldBrush = SelectObject(hdc, GetStockObject(5)); // NULL_BRUSH
                        Rectangle(hdc, rx, ry, rx + rw, ry + rh);
                        SelectObject(hdc, oldBrush);
                        SelectObject(hdc, oldPen);
                        DeleteObject(pen);

                        string dim = $"{rw} × {rh}";
                        TextOutW(hdc, rx + 8, Math.Max(4, ry - 22), dim, dim.Length);
                    }
                    EndPaint(hWnd, ref ps);
                    return 0;
                }
                case WM_DESTROY:
                    PostQuitMessage(0);
                    return 0;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        };

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = hInst,
            hCursor = cross,
            lpszClassName = cls
        };
        RegisterClassExW(ref wc);

        nint hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED, cls, "OpenCap Region",
            WS_POPUP | WS_VISIBLE, vx, vy, vw, vh, 0, 0, hInst, 0);
        if (hwnd == 0) return null;

        SetLayeredWindowAttributes(hwnd, 0, 128, LWA_ALPHA);
        SetForegroundWindow(hwnd);
        while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        GC.KeepAlive(proc);
        return result;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, int style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint hInstance, int lpCursorName);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hWnd, out PAINTSTRUCT lpPaint);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hWnd, ref PAINTSTRUCT lpPaint);
    [DllImport("user32.dll")] private static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern nint CreatePen(int style, int width, uint color);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int i);
    [DllImport("gdi32.dll")] private static extern bool Rectangle(nint hdc, int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool TextOutW(nint hdc, int x, int y, string lpString, int c);
}
