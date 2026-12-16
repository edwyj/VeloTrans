using System.Runtime.InteropServices;

namespace VeloTrans.Win32;

/// <summary>本适配层用到的 user32 / kernel32 原生入口。</summary>
internal static class NativeMethods
{
    private const string Kernel32 = "kernel32.dll";
    private const string User32 = "user32.dll";

    // ---------- JobObject ----------

    [DllImport(Kernel32, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport(Kernel32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(SafeHandle hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport(Kernel32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(SafeHandle hJob, nint hProcess);

    [DllImport(Kernel32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint hObject);

    // ---------- 消息窗口 / 热键 ----------

    [DllImport(Kernel32, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport(Kernel32, ExactSpelling = true)]
    public static extern uint GetCurrentThreadId();

    // 用 RegisterClassW 而非 RegisterClassExW：Ex 版只多一个用不到的小图标字段，
    // 而本机（Windows 11 26300）上 RegisterClassExW 对任何参数都返回 0 / ERROR_INVALID_PARAMETER(87)。
    [DllImport(User32, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern ushort RegisterClassW(ref WNDCLASSW lpwcx);

    [DllImport(User32, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyWindow(nint hWnd);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

    [DllImport(User32, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport(User32, SetLastError = true, ExactSpelling = true)]
    public static extern int GetMessageW(out NativeMessage lpMsg, nint hWnd, uint min, uint max);

    [DllImport(User32, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref NativeMessage lpMsg);

    [DllImport(User32)]
    public static extern nint DispatchMessageW(ref NativeMessage lpMsg);

    [DllImport(User32, ExactSpelling = true)]
    public static extern void PostQuitMessage(int nExitCode);

    // ---------- DXGI ----------

    [DllImport("dxgi.dll", ExactSpelling = true)]
    public static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);
}

// 注意：两个字符串字段必须是裸指针，避免封送器把它们当成内联缓冲。x64 下恰好 72 字节。
[StructLayout(LayoutKind.Sequential)]
internal struct WNDCLASSW
{
    public uint style;
    public nint lpfnWndProc;
    public int cbClsExtra;
    public int cbWndExtra;
    public nint hInstance;
    public nint hIcon;
    public nint hCursor;
    public nint hbrBackground;
    public nint lpszMenuName;
    public nint lpszClassName;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeMessage
{
    public nint hwnd;
    public uint message;
    public nuint wParam;
    public nint lParam;
    public uint time;
    public int ptX;
    public int ptY;
}
