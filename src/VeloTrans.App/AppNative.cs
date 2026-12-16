using System.Runtime.InteropServices;

namespace VeloTrans.App;

/// <summary>
/// App 层自用的少量 Win32 调用（托盘图标句柄回收、修饰键状态、前台激活）。
/// <see cref="VeloTrans.Win32"/> 是下层库，App 依赖它而非被它依赖，所以不放过去。
/// </summary>
internal static class AppNative
{
    private const short KeyDownMask = unchecked((short)0x8000);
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

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIconCore(nint hIcon);
}
