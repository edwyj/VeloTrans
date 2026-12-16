using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VeloTrans.Win32;

/// <summary>一次划词取词的结果；<see cref="Position"/> 是触发热键那一刻的光标与所在显示器工作区。</summary>
public sealed record SelectionCaptureResult(string? Text, CursorWorkArea Position)
{
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    public static SelectionCaptureResult Empty(CursorWorkArea position) => new(null, position);
}

/// <summary>
/// SendInput 用的 INPUT 结构。x64 下原生大小为 40 字节，union 必须完整包含 MOUSEINPUT / KEYBDINPUT / HARDWAREINPUT。
/// </summary>
/// <remarks>
/// 不能用 <c>LayoutKind.Sequential</c>：三个成员按 C 规则算出的 union 只有 24 字节，
/// 托管封送结果是 32，而 Win32 的 <c>sizeof(INPUT)</c> 是 40（union 区按 32 计）。
/// <c>SendInput</c> 只接受 cbSize=40，且按 40 字节步长读数组，所以这里显式固定大小，仅适用于 x64 进程。
/// </remarks>
[StructLayout(LayoutKind.Explicit, Size = 40)]
internal struct INPUT
{
    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;

    /// <summary>Win32 x64 下 INPUT 的字节数。</summary>
    public const int NativeSize = 40;

    [FieldOffset(0)] public uint type;
    [FieldOffset(8)] public INPUTUNION u;

    public static readonly int Size = Marshal.SizeOf<INPUT>();
}

/// <summary>INPUT 的 union：三个成员都从偏移 0 开始，其中最大者（MOUSEINPUT / KEYBDINPUT）为 24 字节。</summary>
[StructLayout(LayoutKind.Explicit)]
internal struct INPUTUNION
{
    [FieldOffset(0)] public MOUSEINPUT mi;
    [FieldOffset(0)] public KEYBDINPUT ki;
    [FieldOffset(0)] public HARDWAREINPUT hi;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MOUSEINPUT
{
    public int dx;
    public int dy;
    public uint mouseData;
    public uint dwTime;
    public nint dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct KEYBDINPUT
{
    public ushort wVk;
    public ushort wScan;
    public uint dwFlags;
    public uint time;
    public nint dwExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HARDWAREINPUT
{
    public uint uMsg;
    public ushort wParamL;
    public ushort wParamH;
}

/// <summary>划词取词：等待修饰键抬起 → 备份剪贴板 → SendInput Ctrl+C → 轮询剪贴板 → 读文本 → 还原剪贴板。</summary>
public static class SelectionCapturer
{
    private const uint VK_SHIFT = 0x10;
    private const uint VK_CONTROL = 0x11;
    private const uint VK_MENU = 0x12;
    private const uint VK_LWIN = 0x5B;
    private const uint VK_RWIN = 0x5C;
    private const uint VK_C = 0x43;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const short KeyDownMask = unchecked((short)0x8000);

    /// <summary>等待修饰键全部抬起的上限；超时则放弃本次取词，避免 Alt+D 与 Ctrl+C 打架。</summary>
    public static readonly TimeSpan ModifierReleaseTimeout = TimeSpan.FromMilliseconds(400);

    /// <summary>SendInput 之后等待剪贴板变化的上限。</summary>
    public static readonly TimeSpan ClipboardSettleTimeout = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);
    private const int ClipboardRetryCount = 20;

    private static readonly uint[] ModifierKeys = [VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN];

    /// <summary>
    /// 取当前选中文本。整个过程是异步的：等待期间不占用调用线程，剪贴板操作始终在 STA 线程执行
    /// （调用方有 SynchronizationContext 时投回该线程，否则用专用 STA 线程）。
    /// 无论成功与否，结束时都会把剪贴板恢复为取词前的内容；剪贴板未被改动时不动它。
    /// </summary>
    public static async Task<SelectionCaptureResult> CaptureSelectionAsync(CancellationToken cancellationToken = default)
    {
        // 先记下光标位置：浮窗应贴着触发热键时的光标，而不是之后的移动位置。
        CursorWorkArea position = MonitorBoundsHelper.GetCursorAndWorkAreaDip();

        if (!await WaitForModifiersReleasedAsync(cancellationToken).ConfigureAwait(true))
        {
            return SelectionCaptureResult.Empty(position);
        }

        ClipboardSnapshot? backup = await RunOnStaAsync(ClipboardSnapshot.Take, cancellationToken).ConfigureAwait(true);
        string? text = null;
        try
        {
            SendCopyGesture();

            if (await WaitForClipboardChangeAsync(backup.Sequence, cancellationToken).ConfigureAwait(true))
            {
                text = await RunOnStaAsync(ReadText, cancellationToken).ConfigureAwait(true);
            }
        }
        finally
        {
            try
            {
                await RunOnStaAsync(backup.Restore, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[VeloTrans] 剪贴板还原失败（忽略）：{ex.Message}");
            }
        }

        return string.IsNullOrWhiteSpace(text) ? SelectionCaptureResult.Empty(position) : new(text, position);
    }

    // ------------------------------------------------------------------ 各步骤

    /// <summary>每 10ms 检查一次修饰键，全部抬起返回 true；超时或取消返回 false。</summary>
    public static async Task<bool> WaitForModifiersReleasedAsync(CancellationToken cancellationToken = default)
    {
        DateTime deadline = DateTime.UtcNow + ModifierReleaseTimeout;
        while (AreModifiersDown())
        {
            if (DateTime.UtcNow >= deadline || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(true);
        }

        return true;
    }

    public static bool AreModifiersDown()
    {
        foreach (uint key in ModifierKeys)
        {
            if ((Native.GetAsyncKeyState((int)key) & KeyDownMask) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>发送 Ctrl+C：Ctrl down → C down → C up → Ctrl up。</summary>
    internal static void SendCopyGesture()
    {
        ushort scan = (ushort)Native.MapVirtualKeyW(VK_C, MAPVK_VK_TO_VSC);
        INPUT[] inputs =
        [
            Keyboard(VK_CONTROL, 0, 0),
            Keyboard(VK_C, scan, 0),
            Keyboard(VK_C, scan, Native.KEYEVENTF_KEYUP),
            Keyboard(VK_CONTROL, 0, Native.KEYEVENTF_KEYUP),
        ];

        if (INPUT.Size != INPUT.NativeSize)
        {
            // 当前不是 x64 进程：这个布局不适用，宁可不发也不能发出错位的按键。
            throw new InvalidOperationException($"INPUT 结构大小为 {INPUT.Size} 字节，而非 x64 的 {INPUT.NativeSize} 字节");
        }

        uint sent = Native.SendInput((uint)inputs.Length, inputs, INPUT.NativeSize);
        if (sent != inputs.Length)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"SendInput 只发送了 {sent}/{inputs.Length} 个按键事件");
        }
    }

    private static INPUT Keyboard(uint vk, ushort scan, uint flags) => new()
    {
        type = INPUT.INPUT_KEYBOARD,
        u = new INPUTUNION { ki = new KEYBDINPUT { wVk = (ushort)vk, wScan = scan, dwFlags = flags } },
    };

    /// <summary>每 10ms 轮询剪贴板序列号；变化返回 true，超时返回 false。</summary>
    private static async Task<bool> WaitForClipboardChangeAsync(uint originalSequence, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + ClipboardSettleTimeout;
        while (Native.GetClipboardSequenceNumber() == originalSequence)
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(true);
        }

        return true;
    }

    private static string? ReadText()
    {
        // 首次读取时目标程序可能还在写剪贴板：重试到读到非空文本或重试耗尽。
        return RetryClipboard(() =>
        {
            string text = Clipboard.GetText(TextDataFormat.UnicodeText);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        });
    }

    /// <summary>
    /// 在 STA 线程上执行 <paramref name="func"/>：调用方有同步上下文（WPF Dispatcher）时投递回该线程，
    /// 调用线程本身是 STA 则就地执行，否则起一个专用 STA 线程。
    /// </summary>
    private static Task<T> RunOnStaAsync<T>(Func<T> func, CancellationToken cancellationToken)
    {
        var context = SynchronizationContext.Current;
        if (context is not null && context.GetType() != typeof(SynchronizationContext))
        {
            return Task.Factory.StartNew(
                func,
                cancellationToken,
                TaskCreationOptions.None,
                TaskScheduler.FromCurrentSynchronizationContext());
        }

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return Task.FromResult(func());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunOnDedicatedStaThread(func, tcs))
        {
            IsBackground = true,
            Name = "VeloTrans.Clipboard",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static void RunOnDedicatedStaThread<T>(Func<T> func, TaskCompletionSource<T> tcs)
    {
        try
        {
            tcs.SetResult(func());
        }
        catch (Exception ex)
        {
            tcs.SetException(ex);
        }
    }

    /// <summary>剪贴板被其他进程短暂占用时会抛 COM 异常：等 10ms 后重试，重试期间处理投递到本线程的消息。</summary>
    private static T RetryClipboard<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < ClipboardRetryCount && ex is COMException or ExternalException)
            {
                Thread.Sleep(PollInterval);
                PumpPendingMessages();
            }
        }
    }

    private static void PumpPendingMessages()
    {
        while (Native.PeekMessageW(out Native.MSG msg, 0, 0, 0, Native.PM_REMOVE))
        {
            _ = Native.TranslateMessage(ref msg);
            _ = Native.DispatchMessageW(ref msg);
        }
    }

    // ------------------------------------------------------------------ 剪贴板快照

    private sealed record ClipboardEntry(string Format, object Data);

    /// <summary>
    /// 剪贴板的内存快照：每种格式取一次值并转成可跨线程的数据（字符串、字节数组、已冻结的 BitmapSource）。
    /// 不保存 COM 代理，因此还原可以在任意 STA 线程执行。
    /// </summary>
    private sealed record ClipboardSnapshot(uint Sequence, IReadOnlyList<ClipboardEntry> Entries)
    {
        public static ClipboardSnapshot Take()
        {
            return RetryClipboard(() =>
            {
                uint sequence = Native.GetClipboardSequenceNumber();
                var entries = new List<ClipboardEntry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                IDataObject? data = Clipboard.GetDataObject();
                if (data is not null)
                {
                    foreach (string format in data.GetFormats(autoConvert: false))
                    {
                        if (string.IsNullOrWhiteSpace(format) || !seen.Add(format))
                        {
                            continue;
                        }

                        object? value;
                        try
                        {
                            value = Materialize(data.GetData(format, autoConvert: false));
                        }
                        catch (Exception)
                        {
                            // 延迟渲染的源程序已退出、或该格式无法读取：放弃这一种格式。
                            continue;
                        }

                        if (value is not null)
                        {
                            entries.Add(new ClipboardEntry(format, value));
                        }
                    }
                }

                return new ClipboardSnapshot(sequence, entries);
            });
        }

        /// <summary>剪贴板自快照以来未被改动则不动它；否则按快照内容原样写回。</summary>
        public bool Restore()
        {
            return RetryClipboard(() =>
            {
                if (Native.GetClipboardSequenceNumber() == Sequence)
                {
                    return false;
                }

                if (Entries.Count == 0)
                {
                    Clipboard.Clear();
                    return true;
                }

                var target = new DataObject();
                foreach (ClipboardEntry entry in Entries)
                {
                    try
                    {
                        target.SetData(entry.Format, entry.Data, autoConvert: false);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"[VeloTrans] 剪贴板格式 {entry.Format} 无法还原（忽略）：{ex.Message}");
                    }
                }

                Clipboard.SetDataObject(target, copy: true);
                return true;
            });
        }

        private static object? Materialize(object? value)
        {
            switch (value)
            {
                case string:
                case string[]:
                case StringCollection:
                case byte[]:
                    return value;
                case MemoryStream stream:
                    // 只保留未读部分；位置归零以便写回时从头读取。
                    byte[] bytes = stream.ToArray()[(int)Math.Min(stream.Position, stream.Length)..];
                    return bytes.Length == 0 ? null : new MemoryStream(bytes, writable: false);
                case Stream stream:
                    using (var copy = new MemoryStream())
                    {
                        stream.CopyTo(copy);
                        byte[] buffer = copy.ToArray();
                        return buffer.Length == 0 ? null : new MemoryStream(buffer, writable: false);
                    }
                case BitmapSource bitmap:
                    if (!bitmap.IsFrozen)
                    {
                        bitmap.Freeze();
                    }

                    return bitmap;
                default:
                    // 其余类型（多为线程绑定的 COM 对象）无法安全跨线程保存，放弃。
                    return null;
            }
        }
    }

    private static class Native
    {
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint PM_REMOVE = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public nint hwnd;
            public uint message;
            public nuint wParam;
            public nint lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern nint DispatchMessageW(ref MSG lpMsg);
    }
}
