using System.Runtime.InteropServices;
using AwAUI.Graphics;
using AwAUI.UI;
using OpenCap.Core.Recording;

namespace OpenCap.App.Shell;

/// <summary>
/// Fast, borderless thumbnail capture for the spacious window &amp; monitor picker grid.
/// Uses Win32 PrintWindow(PW_RENDERFULLCONTENT) for windows and BitBlt for monitors,
/// downscaled cleanly to 320x180 RGBA with zero WGC capture borders!
/// </summary>
public static class WindowThumbnailCapture
{
    private const int ThumbW = 320;
    private const int ThumbH = 180;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    public static ImageSource? CaptureTarget(ScreenRecordingTarget target)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (target.Id.StartsWith("win-window:", StringComparison.Ordinal))
            {
                string raw = target.Id["win-window:".Length..].Split(':')[0];
                if (!ulong.TryParse(raw, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong hwndVal) || hwndVal == 0)
                    return null;
                return CaptureWindow((nint)hwndVal);
            }
            return CapturePrimaryScreenRegion(target);
        }
        catch { return null; }
    }

    private static ImageSource? CaptureWindow(nint hwnd)
    {
        if (!IsWindow(hwnd) || IsIconic(hwnd)) return null;
        if (!GetWindowRect(hwnd, out RECT rc)) return null;
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        if (w < 16 || h < 16) return null;

        nint srcDc = GetDC(hwnd);
        nint memFull = CreateCompatibleDC(srcDc);
        nint bmpFull = CreateCompatibleBitmap(srcDc, w, h);
        nint oldFull = SelectObject(memFull, bmpFull);

        bool ok = PrintWindow(hwnd, memFull, PW_RENDERFULLCONTENT);
        if (!ok) ok = PrintWindow(hwnd, memFull, 0);

        ImageSource? img = ok ? ScaleDcToImage(memFull, w, h) : null;

        SelectObject(memFull, oldFull);
        DeleteObject(bmpFull);
        DeleteDC(memFull);
        ReleaseDC(hwnd, srcDc);
        return img;
    }

    private static ImageSource? CapturePrimaryScreenRegion(ScreenRecordingTarget target)
    {
        nint screenDc = GetDC(0);
        int sx = 0, sy = 0, sw = target.Width, sh = target.Height;
        // If multi-monitor with known handle we fall back to primary origin bounds cleanly
        if (sw <= 0 || sh <= 0) { ReleaseDC(0, screenDc); return null; }
        nint memFull = CreateCompatibleDC(screenDc);
        nint bmpFull = CreateCompatibleBitmap(screenDc, ThumbW, ThumbH);
        nint oldFull = SelectObject(memFull, bmpFull);
        SetStretchBltMode(memFull, HALFTONE);
        StretchBlt(memFull, 0, 0, ThumbW, ThumbH, screenDc, sx, sy, sw, sh, SRCCOPY);
        ImageSource? img = ReadBitmapToImage(memFull, bmpFull, ThumbW, ThumbH);
        SelectObject(memFull, oldFull);
        DeleteObject(bmpFull);
        DeleteDC(memFull);
        ReleaseDC(0, screenDc);
        return img;
    }

    private static ImageSource? ScaleDcToImage(nint srcDc, int srcW, int srcH)
    {
        // Fit preserving aspect ratio centered inside 320x180 dark canvas
        double scale = Math.Min(ThumbW / (double)srcW, ThumbH / (double)srcH);
        int dw = Math.Max(2, (int)(srcW * scale));
        int dh = Math.Max(2, (int)(srcH * scale));
        int ox = (ThumbW - dw) / 2;
        int oy = (ThumbH - dh) / 2;

        nint dstDc = CreateCompatibleDC(srcDc);
        nint dstBmp = CreateCompatibleBitmap(srcDc, ThumbW, ThumbH);
        nint old = SelectObject(dstDc, dstBmp);
        SetStretchBltMode(dstDc, HALFTONE);
        StretchBlt(dstDc, ox, oy, dw, dh, srcDc, 0, 0, srcW, srcH, SRCCOPY);
        ImageSource? img = ReadBitmapToImage(dstDc, dstBmp, ThumbW, ThumbH);
        SelectObject(dstDc, old);
        DeleteObject(dstBmp);
        DeleteDC(dstDc);
        return img;
    }

    private static ImageSource? ReadBitmapToImage(nint hdc, nint hBmp, int w, int h)
    {
        var bi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };
        byte[] bgra = new byte[w * h * 4];
        int rows = GetDIBits(hdc, hBmp, 0, (uint)h, bgra, ref bi, 0);
        if (rows == 0) return null;

        byte[] rgba = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = 255;
        }
        return ImageSource.FromBitmap(Bitmap.FromRgbaUnpremultiplied(rgba, new AwAUI.PixelSize(w, h)));
    }

    [DllImport("user32.dll")] private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hWnd, nint hdcBlt, uint nFlags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);
}
