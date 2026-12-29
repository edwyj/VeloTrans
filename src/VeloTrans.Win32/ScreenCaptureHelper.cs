using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VeloTrans.Win32;

/// <summary>物理像素矩形（支持多屏负坐标原点）。</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>整个虚拟桌面（跨所有显示器）的一帧冻结截屏快照（BGRA32 顶部向下）。</summary>
public sealed class VirtualScreenCapture
{
    public VirtualScreenCapture(PixelRect bounds, byte[] bgraPixels, int stride)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bounds), "截图尺寸必须为正。");
        }

        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (stride < bounds.Width * 4 || bgraPixels.Length < stride * bounds.Height)
        {
            throw new ArgumentException("像素缓冲区尺寸不足。", nameof(bgraPixels));
        }

        Bounds = bounds;
        BgraPixels = bgraPixels;
        Stride = stride;
    }

    public PixelRect Bounds { get; }
    public byte[] BgraPixels { get; }
    public int Stride { get; }
}

/// <summary>
/// 多屏高分屏虚拟桌面截图工具（纯 Win32 GDI + WPF BitmapSource，零 System.Drawing / OpenCV 依赖）。
/// 所有 GDI 句柄均在 <c>finally</c> 中严格释放。
/// </summary>
public static class ScreenCaptureHelper
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly nint HWND_TOPMOST = new(-1);

    /// <summary>捕获完整虚拟桌面（跨所有显示器，含负坐标副屏）。</summary>
    public static VirtualScreenCapture CaptureVirtualScreen()
    {
        int x = Native.GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = Native.GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = Native.GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = Native.GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"无效的虚拟桌面尺寸：{width}×{height}。");
        }

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];

        nint screenDc = 0;
        nint memDc = 0;
        nint hBitmap = 0;
        nint oldBitmap = 0;
        try
        {
            screenDc = Native.GetDC(0);
            if (screenDc == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDC(0) 失败。");
            }

            memDc = Native.CreateCompatibleDC(screenDc);
            if (memDc == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC 失败。");
            }

            hBitmap = Native.CreateCompatibleBitmap(screenDc, width, height);
            if (hBitmap == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleBitmap 失败。");
            }

            oldBitmap = Native.SelectObject(memDc, hBitmap);
            if (!Native.BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY | CAPTUREBLT))
            {
                // 部分环境下 CAPTUREBLT 会失败，退回纯 SRCCOPY 再试一次。
                if (!Native.BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt 截屏失败。");
                }
            }

            var bmi = new Native.BITMAPINFO
            {
                bmiHeader = new Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // 负高度 = 顶部向下的 DIB，与 WPF Bgra32 布局一致
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                },
            };

            int copied = Native.GetDIBits(memDc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            if (copied == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDIBits 读取像素失败。");
            }

            return new VirtualScreenCapture(new PixelRect(x, y, width, height), pixels, stride);
        }
        finally
        {
            if (oldBitmap != 0 && memDc != 0)
            {
                _ = Native.SelectObject(memDc, oldBitmap);
            }

            if (hBitmap != 0)
            {
                _ = Native.DeleteObject(hBitmap);
            }

            if (memDc != 0)
            {
                _ = Native.DeleteDC(memDc);
            }

            if (screenDc != 0)
            {
                _ = Native.ReleaseDC(0, screenDc);
            }
        }
    }

    /// <summary>
    /// 把任意框选矩形（支持反向拖拽的负宽高及多屏负坐标）规范化并钳制到虚拟桌面边界内。
    /// 无交集或宽高 ≤ 0 时返回宽高为 0 的空矩形。
    /// </summary>
    public static PixelRect ClampCropRect(PixelRect selection, PixelRect screenBounds)
    {
        int x1 = selection.X;
        int y1 = selection.Y;
        int x2 = selection.X + selection.Width;
        int y2 = selection.Y + selection.Height;

        int left = Math.Min(x1, x2);
        int top = Math.Min(y1, y2);
        int right = Math.Max(x1, x2);
        int bottom = Math.Max(y1, y2);

        int boundRight = screenBounds.X + screenBounds.Width;
        int boundBottom = screenBounds.Y + screenBounds.Height;

        left = Math.Clamp(left, screenBounds.X, boundRight);
        top = Math.Clamp(top, screenBounds.Y, boundBottom);
        right = Math.Clamp(right, screenBounds.X, boundRight);
        bottom = Math.Clamp(bottom, screenBounds.Y, boundBottom);

        int width = Math.Max(0, right - left);
        int height = Math.Max(0, bottom - top);
        return new PixelRect(left, top, width, height);
    }

    /// <summary>把整屏快照转为冻结的 WPF BitmapSource（用于覆层背景显示）。</summary>
    public static BitmapSource ToBitmapSource(VirtualScreenCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        BitmapSource source = BitmapSource.Create(
            capture.Bounds.Width,
            capture.Bounds.Height,
            96,
            96,
            PixelFormats.Bgr32,
            null,
            capture.BgraPixels,
            capture.Stride);
        source.Freeze();
        return source;
    }

    /// <summary>按物理像素矩形裁剪并编码为 PNG 字节流。</summary>
    public static byte[] CropToPng(VirtualScreenCapture capture, PixelRect physicalSelection)
    {
        ArgumentNullException.ThrowIfNull(capture);
        PixelRect clamped = ClampCropRect(physicalSelection, capture.Bounds);
        if (clamped.Width <= 0 || clamped.Height <= 0)
        {
            return [];
        }

        int srcX = clamped.X - capture.Bounds.X;
        int srcY = clamped.Y - capture.Bounds.Y;
        int dstStride = checked(clamped.Width * 4);
        byte[] cropped = new byte[checked(dstStride * clamped.Height)];

        for (int row = 0; row < clamped.Height; row++)
        {
            int srcOffset = (srcY + row) * capture.Stride + srcX * 4;
            Buffer.BlockCopy(capture.BgraPixels, srcOffset, cropped, row * dstStride, dstStride);
        }

        BitmapSource bitmap = BitmapSource.Create(
            clamped.Width,
            clamped.Height,
            96,
            96,
            PixelFormats.Bgr32,
            null,
            cropped,
            dstStride);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>以物理像素精准放置窗口（避免跨不同 DPI 显示器时的 DIP 舍入偏差）。</summary>
    public static bool SetWindowPhysicalBounds(nint hwnd, PixelRect bounds, bool activate = true)
    {
        if (hwnd == 0)
        {
            return false;
        }

        uint flags = SWP_SHOWWINDOW | (activate ? 0u : SWP_NOACTIVATE);
        return Native.SetWindowPos(hwnd, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
    }

    /// <summary>仅移动窗口左上角到指定物理像素位置（不改变尺寸与 Z 序，不触发激活）。</summary>
    public static bool SetWindowPhysicalPosition(nint hwnd, int x, int y)
    {
        if (hwnd == 0)
        {
            return false;
        }

        return Native.SetWindowPos(hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>获取窗口当前物理像素外框。</summary>
    public static bool TryGetWindowPhysicalRect(nint hwnd, out PixelRect rect)
    {
        rect = default;
        if (hwnd == 0 || !Native.GetWindowRect(hwnd, out Native.RECT r))
        {
            return false;
        }

        rect = new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return true;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern nint GetDC(nint hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern int ReleaseDC(nint hWnd, nint hDC);

        [DllImport("gdi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern nint CreateCompatibleDC(nint hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteDC(nint hdc);

        [DllImport("gdi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        public static extern nint SelectObject(nint hdc, nint h);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(nint ho);

        [DllImport("gdi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BitBlt(
            nint hdc, int x, int y, int cx, int cy,
            nint hdcSrc, int x1, int y1, uint rop);

        [DllImport("gdi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern int GetDIBits(
            nint hdc, nint hbm, uint start, uint cLines,
            [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            nint hWnd, nint hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    }
}
