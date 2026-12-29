using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VeloTrans.Win32;

/// <summary>某显示器工作区（不含任务栏），单位 DIP。</summary>
public readonly record struct WorkAreaDip(double Left, double Top, double Width, double Height);

/// <summary>光标位置，单位 DIP。</summary>
public readonly record struct CursorPointDip(double X, double Y);

/// <summary>某显示器工作区与锚点（物理像素），以及该显示器 DPI 缩放比（dpi / 96）。</summary>
public sealed record PhysicalMonitorArea(int AnchorX, int AnchorY, PixelRect WorkArea, double DpiScale);

/// <summary>光标所在显示器及其工作区（保留 DIP 字段兼容旧调用，并附带精确物理像素信息）。</summary>
public sealed record CursorWorkArea(CursorPointDip Cursor, WorkAreaDip WorkArea, PhysicalMonitorArea? Physical = null);

/// <summary>
/// 光标位置与显示器工作区查询，以及浮窗在光标旁的防越界定位（纯函数）。
/// 多屏负坐标（副屏在主屏左侧 / 上方）由工作区原点原样保留来支持。
/// </summary>
public static class MonitorBoundsHelper
{
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MONITORINFO_SIZE = 40;
    private const uint MDT_EFFECTIVE_DPI = 0;
    private const double BaseDpi = 96.0;

    /// <summary>
    /// 取光标位置与所在显示器的工作区。显示器原点保留物理像素值，显示器内的偏移按该显示器 DPI 换算为 DIP。
    /// DPI 查询失败时按 96 DPI（即不缩放）处理。
    /// </summary>
    public static CursorWorkArea GetCursorAndWorkAreaDip()
    {
        if (!Native.GetCursorPos(out Native.POINT pixel))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetCursorPos 失败");
        }

        return GetWorkAreaForPixel(pixel.X, pixel.Y);
    }

    /// <summary>取指定物理像素点所在显示器的锚点与工作区（DIP + 物理像素）。</summary>
    public static CursorWorkArea GetWorkAreaForPixel(int pixelX, int pixelY)
    {
        PhysicalMonitorArea physical = GetPhysicalWorkAreaForPixel(pixelX, pixelY);
        double invScale = 1.0 / physical.DpiScale;

        // rc.left + (pt - rc.left) * invScale：保留既有 DIP 契约兼容旧测试。
        return new CursorWorkArea(
            new CursorPointDip(
                physical.WorkArea.X + (pixelX - physical.WorkArea.X) * invScale,
                physical.WorkArea.Y + (pixelY - physical.WorkArea.Y) * invScale),
            new WorkAreaDip(
                physical.WorkArea.X,
                physical.WorkArea.Y,
                physical.WorkArea.Width * invScale,
                physical.WorkArea.Height * invScale),
            physical);
    }

    /// <summary>取指定物理像素点所在显示器的精确物理像素工作区与 DPI 缩放比（dpi / 96）。</summary>
    public static PhysicalMonitorArea GetPhysicalWorkAreaForPixel(int pixelX, int pixelY)
    {
        var pixel = new Native.POINT { X = pixelX, Y = pixelY };
        nint monitor = Native.MonitorFromPoint(pixel, MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = MONITORINFO_SIZE };
        if (monitor == 0 || !Native.GetMonitorInfoW(monitor, ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetMonitorInfo 失败");
        }

        double dpiScale = GetMonitorDpi(monitor) / BaseDpi;
        var workArea = new PixelRect(
            info.rcWork.left,
            info.rcWork.top,
            info.rcWork.right - info.rcWork.left,
            info.rcWork.bottom - info.rcWork.top);
        return new PhysicalMonitorArea(pixelX, pixelY, workArea, dpiScale);
    }

    /// <summary>
    /// 在物理像素坐标系下计算浮窗左上角（支持异构 DPI 多屏与负坐标副屏）：
    /// 按目标显示器 <paramref name="dpiScale"/> 换算浮窗宽高、偏移与边距，并钳制在 <paramref name="workAreaPx"/> 内。
    /// </summary>
    public static (int LeftPx, int TopPx) ClampPopupPositionPhysical(
        int anchorX,
        int anchorY,
        double popupWidthDip,
        double popupHeightDip,
        PixelRect workAreaPx,
        double dpiScale,
        double offsetDip = 12,
        double marginDip = 8)
    {
        double scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        (double x, double y) = ClampPopupPosition(
            anchorX,
            anchorY,
            popupWidthDip * scale,
            popupHeightDip * scale,
            workAreaPx.X,
            workAreaPx.Y,
            workAreaPx.Width,
            workAreaPx.Height,
            offsetDip * scale,
            marginDip * scale);
        return ((int)Math.Round(x), (int)Math.Round(y));
    }

    private static uint GetMonitorDpi(nint monitor)
    {
        try
        {
            if (Native.GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) >= 0 && dpiX > 0)
            {
                return dpiX;
            }
        }
        catch (Exception)
        {
            // shcore.dll 缺失或入口不存在（极老的系统）：按 96 DPI。
        }

        return (uint)BaseDpi;
    }

    /// <summary>
    /// 计算浮窗左上角：默认在光标右下方 <c>(anchorX + offset, anchorY + offset)</c>；
    /// 右侧 / 下方放不下时翻到光标左侧 / 上方，仍放不下则钳制到边界，
    /// 使浮窗落在 [workLeft + margin, workLeft + workWidth - popupWidth - margin]（垂直同理）。
    /// 浮窗比工作区还大时居中（两侧对称溢出），不会返回 NaN 或反向区间。
    /// </summary>
    public static (double X, double Y) ClampPopupPosition(
        double anchorX,
        double anchorY,
        double popupWidth,
        double popupHeight,
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double offsetDip = 12,
        double marginDip = 8)
    {
        return (
            Place(anchorX, popupWidth, workLeft, workWidth, offsetDip, marginDip),
            Place(anchorY, popupHeight, workTop, workHeight, offsetDip, marginDip));
    }

    private static double Place(
        double anchor, double popupSize, double workStart, double workSize, double offset, double margin)
    {
        double min = workStart + margin;
        double max = workStart + workSize - popupSize - margin;
        if (max < min)
        {
            // 浮窗大于可用工作区：居中，溢出量两边均摊。
            return workStart + (workSize - popupSize) / 2.0;
        }

        // 优先右下方；其次翻到左 / 上方；光标离工作区太远时两者都落在区间外，钳制到最近的边界。
        double below = anchor + offset;
        if (below >= min && below <= max)
        {
            return below;
        }

        double flipped = anchor - popupSize - offset;
        if (flipped >= min && flipped <= max)
        {
            return flipped;
        }

        return Math.Clamp(below, min, max);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        // cbSize(4) + RECT×2(32) + dwFlags(4) = 40 字节。
        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

        [DllImport("shcore.dll", ExactSpelling = true)]
        public static extern int GetDpiForMonitor(nint hmonitor, uint dpiType, out uint dpiX, out uint dpiY);
    }
}
