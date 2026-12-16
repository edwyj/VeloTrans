using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VeloTrans.Win32;

/// <summary>
/// 全局热键管理：在专用线程上维护一个仅消息窗口（HWND_MESSAGE），用 RegisterHotKey 注册。
/// 回调默认投递回注册时调用线程的 SynchronizationContext（WPF 即 UI 线程）；没有则直接在热键线程执行。
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_APP_TICK = 0x8000 + 1; // 通知热键线程处理跨线程请求
    private static readonly nint HWND_MESSAGE = new(-3);

    private const string WindowClassName = "VeloTrans.HotkeyWindow";
    // 窗口类在进程存活期间一直存在，类名指针必须常驻（整个进程只分配这一次）。
    private static readonly nint s_classNamePtr = Marshal.StringToHGlobalUni(WindowClassName);
    private static readonly object ClassGate = new();
    private static bool s_classRegistered;

    // 窗口过程只可能在创建它的线程上执行，用 ThreadStatic 找回对应实例。
    [ThreadStatic] private static GlobalHotkeyManager? t_current;

    // 根引用防止委托被 GC。
    private static readonly WindowProcDelegate s_wndProc = WndProc;

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    // PostThreadMessageW 需要的是 Win32 线程 id，不是托管 Thread.ManagedThreadId。
    private volatile uint _nativeThreadId;
    private Thread? _thread;
    // Dispose 会清空 _thread，判断“是否在热键线程上”要用这份不清空的引用。
    private readonly Thread _ownerThread;
    private nint _hwnd;
    private Exception? _startupError;
    private int _nextHotkeyId = 1;
    private bool _disposed;

    // 以下两个字典仅在热键线程上访问。
    private Dictionary<string, Registration>? _byId;
    private Dictionary<int, Registration>? _byHotkeyId;

    /// <summary>注册时捕获的同步上下文投递回调失败时触发（热键线程执行）。</summary>
    public event Action<string, Exception>? CallbackError;

    /// <summary>启动热键线程并创建消息窗口。失败不抛异常，由 <see cref="TryRegister"/> 返回错误。</summary>
    public GlobalHotkeyManager()
    {
        var thread = new Thread(ThreadMain) { IsBackground = true, Name = "VeloTrans.Hotkey" };
        _thread = thread;
        _ownerThread = thread;
        thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
            _startupError = new TimeoutException("热键窗口线程未能在 10 秒内就绪");
    }

    private delegate nint WindowProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    /// <summary>当前线程是否就是热键窗口所在线程。</summary>
    private bool OnOwnerThread => Thread.CurrentThread == _ownerThread;

    // -------------------------------------------------------------- 解析

    /// <summary>解析 "Ctrl+Alt+S" 形式的热键文本（大小写不敏感）。</summary>
    public static bool TryParse(string hotkeyText, out uint modifiers, out uint virtualKey, out string? error)
    {
        modifiers = 0;
        virtualKey = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(hotkeyText))
        {
            error = "热键不能为空";
            return false;
        }

        uint mods = 0;
        uint key = 0;
        string? keyToken = null;
        string[] parts = hotkeyText.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = "热键格式应为 \"修饰键+按键\"，例如 Ctrl+Alt+S";
            return false;
        }

        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i];
            if (TryParseModifier(token, out uint mod))
            {
                if ((mods & mod) != 0)
                {
                    error = $"修饰键重复: {token}";
                    return false;
                }
                mods |= mod;
                continue;
            }

            if (!TryParseKey(token, out uint vk))
            {
                error = $"无法识别的按键: {token}";
                return false;
            }

            // 主键必须在最后一段；之后不能再出现内容
            if (i != parts.Length - 1 || keyToken is not null)
            {
                error = "主键必须是最后一段，且只能有一个";
                return false;
            }
            keyToken = token;
            key = vk;
        }

        if (keyToken is null)
        {
            error = "缺少主键（如 D、F1、Space）";
            return false;
        }

        modifiers = mods;
        virtualKey = key;
        return true;
    }

    private static bool TryParseModifier(string token, out uint mod)
    {
        switch (token.ToLowerInvariant())
        {
            case "ctrl":
            case "control": mod = MOD_CONTROL; return true;
            case "alt": mod = MOD_ALT; return true;
            case "shift": mod = MOD_SHIFT; return true;
            case "win":
            case "windows": mod = MOD_WIN; return true;
            default: mod = 0; return false;
        }
    }

    private static bool TryParseKey(string token, out uint vk)
    {
        vk = 0;
        string s = token.ToUpperInvariant();

        switch (s)
        {
            case "SPACE": vk = 0x20; return true;
            case "ENTER":
            case "RETURN": vk = 0x0D; return true;
            case "ESC":
            case "ESCAPE": vk = 0x1B; return true;
            case "TAB": vk = 0x09; return true;
        }

        if (s.Length == 1)
        {
            char c = s[0];
            if (c is >= 'A' and <= 'Z') { vk = c; return true; }  // VK_A..VK_Z == 'A'..'Z'
            if (c is >= '0' and <= '9') { vk = c; return true; }  // VK_0..VK_9 == '0'..'9'
            return false;
        }

        if (s.Length is 2 or 3 && s[0] == 'F' && int.TryParse(s.AsSpan(1), out int f) && f >= 1 && f <= 12)
        {
            vk = 0x70 + (uint)(f - 1); // VK_F1 = 0x70
            return true;
        }

        return false;
    }

    // -------------------------------------------------------------- 注册 / 注销

    /// <summary>注册全局热键。成功返回 true；失败（格式错误、已被占用、id 重复）返回 false 并给出 <paramref name="error"/>。</summary>
    public bool TryRegister(string id, string hotkeyText, Action callback, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(id)) { error = "id 不能为空"; return false; }
        ArgumentNullException.ThrowIfNull(callback);

        if (!TryParse(hotkeyText, out uint modifiers, out uint virtualKey, out string? parseError))
        {
            error = parseError;
            return false;
        }

        if (_startupError is not null) { error = _startupError.Message; return false; }
        if (Volatile.Read(ref _disposed)) { error = "GlobalHotkeyManager 已释放"; return false; }

        // 必须在调用方线程上捕获：下面的 lambda 可能被转到热键线程执行。
        var context = SynchronizationContext.Current;
        string? localError = null;

        bool ok = InvokeOnOwnerThread(() =>
        {
            if (_byId!.ContainsKey(id))
            {
                localError = $"热键 id 已存在: {id}";
                return false;
            }

            int hotkeyId = _nextHotkeyId++;
            if (!NativeMethods.RegisterHotKey(_hwnd, hotkeyId, modifiers | MOD_NOREPEAT, virtualKey))
            {
                int win32 = Marshal.GetLastWin32Error();
                localError = win32 == 1409 // ERROR_HOTKEY_ALREADY_REGISTERED
                    ? $"热键已被其他程序占用: {hotkeyText}"
                    : $"RegisterHotKey 失败 (Win32={win32})";
                return false;
            }

            var reg = new Registration(id, hotkeyId, callback, context);
            _byId[id] = reg;
            _byHotkeyId![hotkeyId] = reg;
            return true;
        });

        error = localError;
        return ok;
    }

    /// <summary>注销指定 id 的热键；未知 id 忽略。</summary>
    public void Unregister(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || _startupError is not null || _disposed) return;
        InvokeOnOwnerThread(() => { RemoveRegistration(id); return true; });
    }

    private void RemoveRegistration(string id)
    {
        if (_byId!.Remove(id, out Registration? reg))
        {
            _byHotkeyId!.Remove(reg.HotkeyId);
            NativeMethods.UnregisterHotKey(_hwnd, reg.HotkeyId);
        }
    }

    /// <summary>关闭消息窗口并结束热键线程。可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true)) return;
        if (_startupError is not null) return;

        Thread? thread = Interlocked.Exchange(ref _thread, null);
        if (thread is null || thread == Thread.CurrentThread)
        {
            // 自己线程上释放（例如无同步上下文的回调里）：无法在这里跑消息循环，直接销毁窗口，
            // 线程收到 WM_QUIT 后自行退出。
            // 本线程此刻可能正处在热键回调里，消息循环还要靠 WM_QUIT 才会退出。
            nint ownHwnd = Volatile.Read(ref _hwnd);
            Volatile.Write(ref _hwnd, 0);
            if (ownHwnd != 0) NativeMethods.DestroyWindow(ownHwnd);
            NativeMethods.PostQuitMessage(0);
            return;
        }

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0)
        {
            try { NativeMethods.PostMessageW(hwnd, WM_CLOSE, 0, 0); } catch { /* 窗口已销毁 */ }
        }
        // 线程是后台线程；Join 超时就放弃等待，不影响进程退出。
        thread.Join(TimeSpan.FromSeconds(3));
    }

    // -------------------------------------------------------------- 线程与窗口

    private T InvokeOnOwnerThread<T>(Func<T> action)
    {
        if (OnOwnerThread) return action();

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (!NativeMethods.PostThreadMessageW(_nativeThreadId, WM_APP_TICK, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "PostThreadMessage 失败");

        // 热键线程死掉时不能让调用方永久挂起。
        if (!tcs.Task.Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("热键线程无响应");
        return tcs.Task.Result;
    }

    private void ThreadMain()
    {
        t_current = this;
        _nativeThreadId = NativeMethods.GetCurrentThreadId();
        _byId = new Dictionary<string, Registration>(StringComparer.Ordinal);
        _byHotkeyId = new Dictionary<int, Registration>();

        try
        {
            Volatile.Write(ref _hwnd, CreateMessageWindow());
            _ready.Set();
            MessageLoop();
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _ready.Set();
        }
        finally
        {
            // 先清零再销毁：DestroyFromOwnerThread 已销毁过窗口时这里拿到 0，不会重复 DestroyWindow。
            nint hwnd = Interlocked.Exchange(ref _hwnd, 0);
            if (hwnd != 0) NativeMethods.DestroyWindow(hwnd);
            _byId = null;
            _byHotkeyId = null;
            t_current = null;
        }
    }

    private static void MessageLoop()
    {
        while (true)
        {
            int r = NativeMethods.GetMessageW(out NativeMessage msg, 0, 0, 0);
            if (r <= 0) break; // 0 = WM_QUIT；-1 = 出错

            // PostThreadMessage 投递的是线程消息（hwnd == 0）：DispatchMessage 不会把它交给任何窗口过程，
            // 必须在这里就地处理。
            if (msg.hwnd == 0)
            {
                if (msg.message == WM_APP_TICK) t_current?.DrainQueue();
                continue;
            }

            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
    }

    private static nint CreateMessageWindow()
    {
        lock (ClassGate)
        {
            if (!s_classRegistered)
            {
                var wc = new WNDCLASSW
                {
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
                    hInstance = NativeMethods.GetModuleHandleW(null),
                    lpszClassName = s_classNamePtr,
                };
                ushort atom = NativeMethods.RegisterClassW(ref wc);
                if (atom == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassW 失败");
                s_classRegistered = true;
            }
        }

        nint hwnd = NativeMethods.CreateWindowExW(0, WindowClassName, string.Empty, 0, 0, 0, 0, 0, HWND_MESSAGE, 0, 0, 0);
        if (hwnd == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW 失败");
        return hwnd;
    }

    private static nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        GlobalHotkeyManager? self = t_current;
        if (self is null) return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);

        switch (msg)
        {
            case WM_HOTKEY:
                self.Dispatch((int)wParam);
                return 0;

            case WM_CLOSE:
                self.DestroyFromOwnerThread();
                return 0;
        }

        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void DrainQueue()
    {
        while (_queue.TryDequeue(out Action? action))
        {
            try { action(); }
            catch { /* 异常已由调用方通过 TCS 收到 */ }
        }
    }

    private void Dispatch(int hotkeyId)
    {
        if (_byHotkeyId is null || !_byHotkeyId.TryGetValue(hotkeyId, out Registration? reg)) return;

        if (reg.Context is { } ctx)
        {
            ctx.Post(_ =>
            {
                try { reg.Callback(); }
                catch (Exception ex) { CallbackError?.Invoke(reg.Id, ex); }
            }, null);
        }
        else
        {
            try { reg.Callback(); }
            catch (Exception ex) { CallbackError?.Invoke(reg.Id, ex); }
        }
    }

    private void DestroyFromOwnerThread()
    {
        foreach (string id in _byId!.Keys.ToList()) RemoveRegistration(id);
        nint hwnd = Volatile.Read(ref _hwnd);
        Volatile.Write(ref _hwnd, 0);
        if (hwnd != 0) NativeMethods.DestroyWindow(hwnd);
        NativeMethods.PostQuitMessage(0);
    }

    private sealed record Registration(string Id, int HotkeyId, Action Callback, SynchronizationContext? Context);

    // -------------------------------------------------------------- 测试辅助

    /// <summary>消息窗口句柄（仅测试用）。</summary>
    internal nint Handle => Volatile.Read(ref _hwnd);

    /// <summary>取某 id 对应的 RegisterHotKey 整数 id（仅测试用）。</summary>
    internal int GetHotkeyId(string id)
    {
        return InvokeOnOwnerThread(() => _byId!.TryGetValue(id, out Registration? reg) ? reg.HotkeyId : -1);
    }
}
