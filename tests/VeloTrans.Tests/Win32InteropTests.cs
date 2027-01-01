using System.Diagnostics;
using System.Runtime.InteropServices;
using VeloTrans.Win32;
using Xunit;

namespace VeloTrans.Tests;

public class Win32InteropTests
{
    // ------------------------------------------------------------ 结构体布局

    [Fact]
    public void NativeMessage_IsExactly48BytesOnX64()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(48, Marshal.SizeOf<NativeMessage>());
    }

    // ------------------------------------------------------------ JobObjectGuard

    [Fact]
    public void JobObjectExtendedLimitInformation_IsExactly144BytesOnX64()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(144, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        Assert.Equal(64, Marshal.SizeOf<JOBOBJECT_BASIC_LIMIT_INFORMATION>());
        Assert.Equal(48, Marshal.SizeOf<IO_COUNTERS>());
    }

    [Fact]
    public void JobObjectGuard_AttachShortLivedProcess_DoesNotThrow()
    {
        using var guard = new JobObjectGuard();
        Assert.False(guard.IsDisposed);

        using var child = StartCmd("/c \"set /p = & exit /b 0\"");
        guard.Attach(child);
        child.StandardInput.Close();
        Assert.True(child.WaitForExit(10000), "cmd.exe 应自行退出");
        Assert.Equal(0, child.ExitCode);

        guard.Dispose();
        Assert.True(guard.IsDisposed);
    }

    [Fact]
    public void JobObjectGuard_Dispose_KillsAttachedChildProcess()
    {
        var guard = new JobObjectGuard();
        using var child = StartCmd("/c pause");
        guard.Attach(child);

        // 句柄关闭 => KILL_ON_JOB_CLOSE => 挂起的 cmd.exe 被内核结束，不留僵尸进程。
        guard.Dispose();

        Assert.True(child.WaitForExit(10000), "JobObject 关闭后子进程应被结束");
        Assert.True(child.HasExited);
    }

    [Fact]
    public void JobObjectGuard_AttachAfterDispose_Throws()
    {
        var guard = new JobObjectGuard();
        guard.Dispose();
        using var child = StartCmd("/c exit 0");
        Assert.Throws<ObjectDisposedException>(() => guard.Attach(child));
    }

    private static Process StartCmd(string args)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
    }

    // ------------------------------------------------------------ GlobalHotkeyManager.TryParse

    [Theory]
    [InlineData("Alt+D", 0x0001, 0x44)]
    [InlineData("Alt+Space", 0x0001, 0x20)]
    [InlineData("Ctrl+Alt+S", 0x0003, 0x53)]
    [InlineData("ctrl+alt+s", 0x0003, 0x53)]
    [InlineData("Control+Shift+F12", 0x0006, 0x7B)]
    [InlineData("Win+Tab", 0x0008, 0x09)]
    [InlineData("Ctrl + Enter", 0x0002, 0x0D)]
    [InlineData("Escape", 0x0000, 0x1B)]
    [InlineData("Esc", 0x0000, 0x1B)]
    [InlineData("Shift+0", 0x0004, 0x30)]
    [InlineData("Alt+F1", 0x0001, 0x70)]
    public void TryParse_ValidHotkeys(string text, uint expectedModifiers, uint expectedVirtualKey)
    {
        Assert.True(GlobalHotkeyManager.TryParse(text, out uint modifiers, out uint vk, out string? error), error);
        Assert.Equal(expectedModifiers, modifiers);
        Assert.Equal(expectedVirtualKey, vk);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+")]
    [InlineData("D+Alt")]
    [InlineData("Ctrl+Ctrl+S")]
    [InlineData("Ctrl+Foo")]
    [InlineData("Ctrl+F13")]
    [InlineData("Ctrl+F0")]
    [InlineData("Ctrl+S+D")]
    [InlineData("Ctrl+!!")]
    [InlineData("Hotkey")]
    public void TryParse_InvalidHotkeys(string text)
    {
        Assert.False(GlobalHotkeyManager.TryParse(text, out _, out _, out string? error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ------------------------------------------------------------ 注册 / 触发

    [Fact]
    public void Register_ThenTrigger_FiresCallback()
    {
        using var manager = new GlobalHotkeyManager();
        var fired = new ManualResetEventSlim();

        Assert.True(manager.TryRegister("translate", "Ctrl+Alt+Shift+F9", () => fired.Set(), out string? error), error);

        // 直接向消息窗口投递 WM_HOTKEY，验证窗口过程 -> 回调分发链路（不注入全局键盘输入）。
        int hotkeyId = manager.GetHotkeyId("translate");
        Assert.True(hotkeyId > 0);
        Assert.True(PostMessageW(manager.Handle, WM_HOTKEY, (nuint)hotkeyId, 0));

        Assert.True(fired.Wait(TimeSpan.FromSeconds(5)), "热键回调未触发");
    }

    [Fact]
    public void Unregister_StopsFiringCallback()
    {
        using var manager = new GlobalHotkeyManager();
        int count = 0;
        Assert.True(manager.TryRegister("a", "Ctrl+Alt+Shift+F9", () => Interlocked.Increment(ref count), out string? error), error);

        int hotkeyId = manager.GetHotkeyId("a");
        manager.Unregister("a");
        Assert.Equal(-1, manager.GetHotkeyId("a"));

        Assert.True(PostMessageW(manager.Handle, WM_HOTKEY, (nuint)hotkeyId, 0));
        Thread.Sleep(300);
        Assert.Equal(0, count);

        // 注销后同一组合可以再次注册。
        Assert.True(manager.TryRegister("b", "Ctrl+Alt+Shift+F9", () => { }, out error), error);
    }

    [Fact]
    public void Register_RejectsDuplicateIdAndInvalidText()
    {
        using var manager = new GlobalHotkeyManager();
        Assert.True(manager.TryRegister("dup", "Ctrl+Alt+Shift+F9", () => { }, out string? error), error);

        Assert.False(manager.TryRegister("dup", "Ctrl+Alt+Shift+F10", () => { }, out error));
        Assert.False(string.IsNullOrEmpty(error));

        Assert.False(manager.TryRegister("bad", "Nope+Key", () => { }, out error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Register_SameHotkeyInTwoManagers_SecondFails()
    {
        using var first = new GlobalHotkeyManager();
        using var second = new GlobalHotkeyManager();

        Assert.True(first.TryRegister("x", "Ctrl+Alt+Shift+F9", () => { }, out string? error), error);
        Assert.False(second.TryRegister("y", "Ctrl+Alt+Shift+F9", () => { }, out error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var manager = new GlobalHotkeyManager();
        Assert.True(manager.TryRegister("z", "Ctrl+Alt+Shift+F9", () => { }, out string? error), error);
        manager.Dispose();
        manager.Dispose();

        Assert.False(manager.TryRegister("z2", "Ctrl+Alt+Shift+F9", () => { }, out error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    private const uint WM_HOTKEY = 0x0312;

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    // ------------------------------------------------------------ GPU

    [Fact]
    public void GpuProbeStructs_HaveExactNativeSizes()
    {
        Assert.Equal(40, Marshal.SizeOf<NvmlDxgiGpuMonitor.NvmlMemoryV2>());
        Assert.Equal(24, Marshal.SizeOf<NvmlDxgiGpuMonitor.NvmlMemoryV1>());
        Assert.Equal(32, Marshal.SizeOf<NvmlDxgiGpuMonitor.DXGI_QUERY_VIDEO_MEMORY_INFO>());
    }

    [Fact]
    public void GetGpuStatus_DoesNotThrow_AndReportsNvidiaNvmlWhenPresent()
    {
        IGpuMonitor monitor = new NvmlDxgiGpuMonitor();
        GpuStatus status = monitor.GetGpuStatus();

        Assert.NotNull(status);
        Assert.False(string.IsNullOrEmpty(status.ProviderName));

        if (status.IsAvailable)
        {
            Assert.Null(status.Error);
            Assert.True(status.TotalVramMb > 0, "有显卡时总显存应大于 0");
            Assert.InRange(status.FreeVramMb, 0, status.TotalVramMb);
            Assert.InRange(status.UtilizationPercent, 0, 100);
        }
        else
        {
            Assert.Equal("None", status.ProviderName);
            Assert.False(string.IsNullOrEmpty(status.Error));
            Assert.Equal(0, status.FreeVramMb);
            Assert.Equal(0, status.TotalVramMb);
        }

        if (File.Exists(Path.Combine(Environment.SystemDirectory, "nvml.dll")))
        {
            Assert.True(status.IsAvailable, $"存在 nvml.dll 时应探测成功，实际错误：{status.Error}");
            Assert.Equal("NVIDIA NVML", status.ProviderName);
            Assert.True(status.TotalVramMb > 1000, $"总显存异常：{status.TotalVramMb} MB");
            Assert.True(status.FreeVramMb > 0, $"空闲显存异常：{status.FreeVramMb} MB");
        }
    }

    [Fact]
    public void TryQueryDxgi_SucceedsOnHardwareMachine()
    {
        GpuStatus? dxgi = NvmlDxgiGpuMonitor.TryQueryDxgi(out string error);
        Assert.True(dxgi is not null, $"DXGI 返回 null，error={error}");
        Assert.True(dxgi!.IsAvailable, $"DXGI 探测失败：{error}");
        Assert.Equal("DXGI", dxgi.ProviderName);
        Assert.True(dxgi.TotalVramMb > 0, $"DXGI 总显存异常：{dxgi.TotalVramMb} MB");
        Assert.InRange(dxgi.FreeVramMb, 0, dxgi.TotalVramMb);
    }
}
