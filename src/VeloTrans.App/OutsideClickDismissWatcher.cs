using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VeloTrans.App;

/// <summary>
/// 弹窗外部点击关闭计数器（纯逻辑，便于单测）。
/// 默认连续点击弹窗外部 2 次才关闭；期间点回弹窗内部或固定/下拉展开时重置或忽略。
/// </summary>
public sealed class OutsideClickDismissTracker
{
    private readonly int _requiredOutsideClicks;

    public OutsideClickDismissTracker(int requiredOutsideClicks = 2)
    {
        if (requiredOutsideClicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requiredOutsideClicks), "所需点击次数必须为正。");
        }

        _requiredOutsideClicks = requiredOutsideClicks;
    }

    public int OutsideClicks { get; private set; }

    public void Reset() => OutsideClicks = 0;

    /// <summary>记录一次全局鼠标按下事件；返回 true 表示达到关闭阈值，调用方应关闭弹窗。</summary>
    public bool RecordMouseDown(bool isInsidePopup, bool isDropdownOpen, bool isPinned)
    {
        if (isPinned || isDropdownOpen)
        {
            return false;
        }

        if (isInsidePopup)
        {
            OutsideClicks = 0;
            return false;
        }

        OutsideClicks++;
        if (OutsideClicks >= _requiredOutsideClicks)
        {
            OutsideClicks = 0;
            return true;
        }

        return false;
    }
}

/// <summary>
/// 按需挂载的全局低级鼠标钩子（WH_MOUSE_LL）：仅在翻译弹窗可见且未固定时安装，
/// 隐藏或固定时立即卸载（常驻零开销）。回调直接返回，避免阻塞系统鼠标消息链。
/// </summary>
internal sealed class OutsideClickDismissWatcher : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;

    private readonly LowLevelMouseProc _proc;
    private nint _hook;
    private Action<int, int>? _onMouseDown;
    private bool _disposed;

    public OutsideClickDismissWatcher()
    {
        _proc = HookCallback;
    }

    public bool IsRunning => _hook != 0;

    public void Start(Action<int, int> onMouseDown)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _onMouseDown = onMouseDown ?? throw new ArgumentNullException(nameof(onMouseDown));

        if (_hook != 0)
        {
            return;
        }

        nint module = GetModuleHandleW(null);
        _hook = SetWindowsHookExW(WH_MOUSE_LL, _proc, module, 0);
        if (_hook == 0)
        {
            Trace.WriteLine($"[VeloTrans] 安装鼠标外部点击钩子失败：{Marshal.GetLastWin32Error()}");
        }
    }

    public void Stop()
    {
        _onMouseDown = null;
        nint hook = _hook;
        _hook = 0;
        if (hook != 0)
        {
            _ = UnhookWindowsHookEx(hook);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN && _onMouseDown is { } callback)
            {
                try
                {
                    MSLLHOOKSTRUCT info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    callback(info.pt.X, info.pt.Y);
                }
                catch
                {
                    // 钩子回调绝不抛异常。
                }
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
