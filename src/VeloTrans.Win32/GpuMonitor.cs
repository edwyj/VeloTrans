using System.Runtime.InteropServices;

namespace VeloTrans.Win32;

/// <summary>一次 GPU 探测结果。</summary>
public sealed record GpuStatus(
    bool IsAvailable,
    long FreeVramMb,
    long TotalVramMb,
    int UtilizationPercent,
    string ProviderName,
    string? Error = null);

public interface IGpuMonitor
{
    /// <summary>探测当前可用的显存与利用率；任何失败都以 <see cref="GpuStatus.IsAvailable"/>=false 返回，不抛异常。</summary>
    GpuStatus GetGpuStatus();
}

/// <summary>
/// NVML 优先、DXGI 兜底的 GPU 探测。每次调用按需加载 nvml.dll，结束后 Shutdown 并卸载，常驻不占句柄。
/// </summary>
public sealed class NvmlDxgiGpuMonitor : IGpuMonitor
{
    private const int NvmlSuccess = 0;

    public GpuStatus GetGpuStatus()
    {
        try
        {
            string? nvmlError;
            var nvml = NvmlProbe.TryQuery(out nvmlError);
            if (nvml is not null) return nvml;

            var dxgi = DxgiProbe.TryQuery(out string dxgiError);
            if (dxgi is not null) return dxgi;

            string error = $"NVML: {nvmlError ?? "no device"}; DXGI: {dxgiError}";
            return new GpuStatus(false, 0, 0, 0, "None", error);
        }
        catch (Exception ex)
        {
            return new GpuStatus(false, 0, 0, 0, "None", ex.Message);
        }
    }

    // ------------------------------------------------------------------ NVML

    private static unsafe class NvmlProbe
    {
        private const uint NvmlStructVersion = 0x0200_0000 | 80u; // nvmlMemory_v2_t: version | sizeof

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct nvmlMemory_t
        {
            public uint version;
            public ulong total;
            public ulong free;
            public ulong used;
            public fixed ulong reserved[52];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct nvmlUtilization_t
        {
            public uint gpu;
            public uint memory;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlInit_t();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlShutdown_t();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetCount_t(out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetHandleByIndex_t(uint index, out nint device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetMemoryInfo_t(nint device, ref nvmlMemory_t memory);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetUtilizationRates_t(nint device, out nvmlUtilization_t utilization);

        /// <summary>返回 null 表示 NVML 不可用或无可用设备，原因写入 <paramref name="error"/>。</summary>
        public static GpuStatus? TryQuery(out string? error)
        {
            error = null;
            if (!NativeLibrary.TryLoad("nvml.dll", out nint lib) || lib == 0)
            {
                error = "nvml.dll not found";
                return null;
            }

            try
            {
                var init = Load<nvmlInit_t>(lib, "nvmlInit_v2");
                var shutdown = Load<nvmlShutdown_t>(lib, "nvmlShutdown");
                var getCount = Load<nvmlDeviceGetCount_t>(lib, "nvmlDeviceGetCount_v2");
                var getHandle = Load<nvmlDeviceGetHandleByIndex_t>(lib, "nvmlDeviceGetHandleByIndex_v2");

                // 新驱动导出 nvmlDeviceGetMemoryInfo_v2；老驱动只有 v1，传 v2 结构（前缀兼容）。
                nvmlDeviceGetMemoryInfo_t getMemory;
                try
                {
                    getMemory = Load<nvmlDeviceGetMemoryInfo_t>(lib, "nvmlDeviceGetMemoryInfo_v2");
                }
                catch (EntryPointNotFoundException)
                {
                    getMemory = Load<nvmlDeviceGetMemoryInfo_t>(lib, "nvmlDeviceGetMemoryInfo");
                }

                var getUtilization = Load<nvmlDeviceGetUtilizationRates_t>(lib, "nvmlDeviceGetUtilizationRates");

                int rc = init();
                if (rc != NvmlSuccess)
                {
                    error = $"nvmlInit_v2 returned {rc}";
                    return null;
                }

                try
                {
                    rc = getCount(out uint count);
                    if (rc != NvmlSuccess)
                    {
                        error = $"nvmlDeviceGetCount_v2 returned {rc}";
                        return null;
                    }
                    if (count == 0)
                    {
                        error = "no NVIDIA devices";
                        return null;
                    }

                    // 遍历所有显卡，取空闲显存最大的一块（NVIDIA 独显）。
                    ulong bestFree = 0, bestTotal = 0;
                    uint bestUtil = 0;
                    bool found = false;
                    for (uint i = 0; i < count; i++)
                    {
                        if (getHandle(i, out nint device) != NvmlSuccess) continue;

                        var mem = new nvmlMemory_t { version = NvmlStructVersion };
                        if (getMemory(device, ref mem) != NvmlSuccess || mem.total == 0) continue;

                        uint util = 0;
                        if (getUtilization(device, out nvmlUtilization_t u) == NvmlSuccess) util = u.gpu;

                        if (!found || mem.free > bestFree)
                        {
                            found = true;
                            bestFree = mem.free;
                            bestTotal = mem.total;
                            bestUtil = util;
                        }
                    }

                    if (!found)
                    {
                        error = "no NVIDIA device reported memory info";
                        return null;
                    }

                    return new GpuStatus(
                        IsAvailable: true,
                        FreeVramMb: ToMb(bestFree),
                        TotalVramMb: ToMb(bestTotal),
                        UtilizationPercent: (int)Math.Clamp(bestUtil, 0, 100),
                        ProviderName: "NVIDIA NVML");
                }
                finally
                {
                    shutdown();
                }
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or InvalidOperationException)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                NativeLibrary.Free(lib);
            }
        }

        private static T Load<T>(nint lib, string name) where T : Delegate
        {
            nint ptr = NativeLibrary.GetExport(lib, name);
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }
    }

    // ------------------------------------------------------------------ DXGI

    /// <summary>DXGI_QUERY_VIDEO_MEMORY_INFO</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong Reservation;
        public ulong ExternalSegmentMemoryUsage;
        public uint BudgetChangeType;
        public uint CurrentUsageChangeType;
    }

    private static unsafe class DxgiProbe
    {
        private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IID_IDXGIAdapter3 = new("645967a4-1392-4310-a798-80f3f2e0ad76");

        private const uint DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0;

        // COM vtable 槽位（IUnknown 0-2）
        private const int VtQueryInterface = 0;
        private const int VtRelease = 2;
        // IDXGIFactory1: IUnknown(0-2) IDXGIObject(3-5) EnumAdapters(6) MakeWindowAssociation(7)
        // GetWindowAssociation(8) CreateSwapChain(9) CreateSoftwareAdapter(10) EnumAdapters1(11)
        private const int VtFactoryEnumAdapters1 = 11;
        // IDXGIAdapter3: IDXGIAdapter1(3-5) IDXGIAdapter2(6-7) RegisterHardwareContentProtectionStatus(8)
        // UnregisterHardwareContentProtectionStatus(9) QueryVideoMemoryInfo(10)
        private const int VtAdapter3QueryVideoMemoryInfo = 10;

        public static GpuStatus? TryQuery(out string error)
        {
            error = string.Empty;
            nint factory = 0;
            try
            {
                Guid iidFactory = IID_IDXGIFactory1;
                int hr = NativeMethods.CreateDXGIFactory1(ref iidFactory, out factory);
                if (hr != 0 || factory == 0)
                {
                    error = $"CreateDXGIFactory1 failed: 0x{hr:X8}";
                    return null;
                }

                nint factoryVt = *(nint*)factory;
                var enumAdapters = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint*)(factoryVt + VtFactoryEnumAdapters1 * sizeof(nint)));
                var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint*)(factoryVt + VtRelease * sizeof(nint)));

                ulong bestBudget = 0, bestUsage = 0;
                bool found = false;

                for (uint i = 0; ; i++)
                {
                    int r = enumAdapters(factory, i, out nint adapter);
                    if (r != 0 || adapter == 0) break; // DXGI_ERROR_NOT_FOUND: 枚举结束

                    try
                    {
                        nint adapterVt = *(nint*)adapter;
                        var queryInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, out nint, int>)(*(nint*)(adapterVt + VtQueryInterface * sizeof(nint)));
                        var adapterRelease = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint*)(adapterVt + VtRelease * sizeof(nint)));

                        Guid iidAdapter3 = IID_IDXGIAdapter3;
                        if (queryInterface(adapter, &iidAdapter3, out nint adapter3) == 0 && adapter3 != 0)
                        {
                            try
                            {
                                var queryVideoMemory = (delegate* unmanaged[Stdcall]<nint, uint, uint, out DXGI_QUERY_VIDEO_MEMORY_INFO, int>)(*(nint*)(*(nint*)adapter3 + VtAdapter3QueryVideoMemoryInfo * sizeof(nint)));
                                if (queryVideoMemory(adapter3, 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, out DXGI_QUERY_VIDEO_MEMORY_INFO info) == 0
                                    && info.Budget > 0)
                                {
                                    if (!found || info.Budget > bestBudget)
                                    {
                                        found = true;
                                        bestBudget = info.Budget;
                                        bestUsage = info.CurrentUsage;
                                    }
                                }
                            }
                            finally
                            {
                                adapterRelease(adapter3);
                            }
                        }
                    }
                    finally
                    {
                        release(adapter);
                    }
                }

                if (!found)
                {
                    error = "no DXGI adapter with video memory info";
                    return null;
                }

                return new GpuStatus(
                    IsAvailable: true,
                    FreeVramMb: ToMb(bestBudget >= bestUsage ? bestBudget - bestUsage : 0),
                    TotalVramMb: ToMb(bestBudget),
                    UtilizationPercent: 0, // DXGI 不提供利用率
                    ProviderName: "DXGI");
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                if (factory != 0)
                {
                    var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint*)(*(nint*)factory + VtRelease * sizeof(nint)));
                    release(factory);
                }
            }
        }
    }

    private static long ToMb(ulong bytes) => (long)(bytes / (1024 * 1024));
}
