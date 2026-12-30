using System.Runtime.InteropServices;

namespace VeloTrans.App;

/// <summary>
/// App 层自用的少量 Win32 调用（托盘图标句柄回收、修饰键状态、前台激活、Win11 DWM 亚克力材质）。
/// <see cref="VeloTrans.Win32"/> 是下层库，App 依赖它而非被它依赖，所以不放过去。
/// </summary>
internal static class AppNative
{
    private const short KeyDownMask = unchecked((short)0x8000);
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic（Win11 22H2+）

    private static readonly int[] ModifierKeys =
    [
        0x10, // VK_SHIFT
        0x11, // VK_CONTROL
        0x12, // VK_MENU
        0x5B, // VK_LWIN
        0x5C, // VK_RWIN
    ];

    /// <summary>Shift / Ctrl / Alt / Win 是否有任一处于按下状态。</summary>
    public static bool AreModifiersDown()
    {
        foreach (int key in ModifierKeys)
        {
            if ((GetAsyncKeyState(key) & KeyDownMask) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>请求把窗口切到前台；失败（前台锁）不抛异常，返回 false。</summary>
    public static bool SetForeground(nint hwnd)
    {
        return hwnd != 0 && SetForegroundWindow(hwnd);
    }

    /// <summary>回收 <c>Bitmap.GetHicon</c> 创建的图标句柄。</summary>
    public static void DestroyIcon(nint hIcon)
    {
        if (hIcon != 0)
        {
            _ = DestroyIconCore(hIcon);
        }
    }

    /// <summary>
    /// 尝试为窗口启用 Win11 22H2+ 原生亚克力毛玻璃背景与系统圆角。
    /// Win10 或调用失败时安全返回 false（调用方应退回纯色卡片背景）。
    /// </summary>
    public static bool TryApplyWin11Acrylic(nint hwnd, bool isDark)
    {
        if (hwnd == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            return false;
        }

        try
        {
            var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int dark = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int corner = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            int backdrop = DWMSBT_TRANSIENTWINDOW;
            return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>动态更新窗口的 DWM 深浅色模式，让原生亚克力色调跟随主题即时切换。</summary>
    public static void SetImmersiveDarkMode(nint hwnd, bool isDark)
    {
        if (hwnd == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return;
        }

        try
        {
            int dark = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch
        {
            // 忽略 DWM 不可用情况。
        }
    }

    /// <summary>获取当前鼠标光标的物理屏幕坐标。</summary>
    public static bool TryGetCursorPos(out int x, out int y)
    {
        if (GetCursorPos(out POINT pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIconCore(nint hIcon);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmExtendFrameIntoClientArea(nint hWnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
