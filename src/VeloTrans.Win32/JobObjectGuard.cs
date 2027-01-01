using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VeloTrans.Win32;

/// <summary>
/// 承载 Windows JobObject 的安全句柄；句柄关闭（或进程崩溃）时由内核回收 Job。
/// </summary>
internal sealed class JobObjectSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>接管 <see cref="NativeMethods.CreateJobObjectW"/> 返回的裸句柄。</summary>
    public JobObjectSafeHandle(nint rawHandle)
        : base(ownsHandle: true)
    {
        SetHandle(rawHandle);
    }

    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}

/// <summary>
/// JOBOBJECT_BASIC_LIMIT_INFORMATION（x64: 64 字节）。必须与 winnt.h 逐字段一致。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
{
    public long PerProcessUserTimeLimit;
    public long PerJobUserTimeLimit;
    public uint LimitFlags;
    public nuint MinimumWorkingSetSize;
    public nuint MaximumWorkingSetSize;
    public uint ActiveProcessLimit;
    public nuint Affinity;
    public uint PriorityClass;
    public uint SchedulingClass;
}

/// <summary>IO_COUNTERS（48 字节）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct IO_COUNTERS
{
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
}

/// <summary>
/// JOBOBJECT_EXTENDED_LIMIT_INFORMATION（x64: 必须严格为 144 字节）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
{
    public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
    public IO_COUNTERS IoInfo;
    public nuint ProcessMemoryLimit;
    public nuint JobMemoryLimit;
    public nuint PeakProcessMemoryUsed;
    public nuint PeakJobMemoryUsed;
}

/// <summary>
/// 把托管子进程绑定到带 KILL_ON_JOB_CLOSE 的 JobObject：
/// 本进程崩溃或句柄关闭时，内核负责结束所有子进程，保证不留僵尸进程。
/// </summary>
public sealed class JobObjectGuard : IDisposable
{
    /// <summary>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</summary>
    private const uint JobObjectLimitKillOnJobClose = 0x0000_2000;
    private const int JobObjectExtendedLimitInformation = 9;

    private JobObjectSafeHandle? _job;

    /// <summary>创建带 KILL_ON_JOB_CLOSE 的 JobObject；失败时抛出 <see cref="Win32Exception"/>。</summary>
    public JobObjectGuard()
    {
        nint raw = NativeMethods.CreateJobObjectW(nint.Zero, null);
        if (raw == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW 失败");

        var job = new JobObjectSafeHandle(raw);
        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            if (IntPtr.Size != 8 || Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() != 144)
                throw new InvalidOperationException("JOBOBJECT_EXTENDED_LIMIT_INFORMATION 必须在 x64 下为 144 字节");

            if (!NativeMethods.SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, 144))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject 失败");

            _job = job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>JobObject 句柄是否已释放。</summary>
    public bool IsDisposed => _job is null;

    /// <summary>把进程加入 Job；失败抛出 <see cref="Win32Exception"/>，不会静默放过。</summary>
    public void Attach(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var job = _job ?? throw new ObjectDisposedException(nameof(JobObjectGuard));

        if (process.HasExited) return; // 已退出：交给内核的正常回收，无需绑定
        if (!NativeMethods.AssignProcessToJobObject(job, process.Handle))
        {
            int error = Marshal.GetLastWin32Error();
            if (process.HasExited) return; // 绑定期间恰好退出，与提前退出语义一致
            throw new Win32Exception(error, $"AssignProcessToJobObject 失败 (pid={process.Id})");
        }
    }

    /// <summary>关闭 JobObject 句柄；KILL_ON_JOB_CLOSE 使内核结束 Job 内全部进程。</summary>
    public void Dispose()
    {
        var job = Interlocked.Exchange(ref _job, null);
        job?.Dispose();
    }
}
