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

    /// <summary>nvmlMemory_v2_t：version(4) + pad(4) + total(8) + reserved(8) + free(8) + used(8) = 40 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NvmlMemoryV2
    {
        public uint version;
        public ulong total;
        public ulong reserved;
        public ulong free;
        public ulong used;
    }

    /// <summary>nvmlMemory_t（v1）：total(8) + free(8) + used(8) = 24 字节，无 version 字段。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NvmlMemoryV1
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    /// <summary>DXGI_QUERY_VIDEO_MEMORY_INFO：4 × ulong = 32 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    /// <summary>DXGI_ADAPTER_DESC1（用于跳过 WARP 软件适配器并区分独显与核显）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal unsafe struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    public GpuStatus GetGpuStatus()
    {
        try
        {
            GpuStatus? nvml = NvmlProbe.TryQuery(out string? nvmlError);
            if (nvml is not null)
            {
                return nvml;
            }

            GpuStatus? dxgi = TryQueryDxgi(out string dxgiError);
            if (dxgi is not null)
            {
                return dxgi;
            }

            string error = $"NVML: {nvmlError ?? "no device"}; DXGI: {dxgiError}";
            return new GpuStatus(false, 0, 0, 0, "None", error);
        }
        catch (Exception ex)
        {
            return new GpuStatus(false, 0, 0, 0, "None", ex.Message);
        }
    }

    /// <summary>直接调用 DXGI 探测（供单测与 NVML 不可用时兜底）。</summary>
    internal static GpuStatus? TryQueryDxgi(out string error) => DxgiProbe.TryQuery(out error);

    /// <summary>判断专用显存容量是否足以视为独立显卡（>= 2 GB，排除核显 128–512 MB 预留）。</summary>
    internal static bool IsDiscreteDedicatedVram(ulong dedicatedVideoMemoryBytes)
        => dedicatedVideoMemoryBytes >= 2UL * 1024 * 1024 * 1024;

    /// <summary>快速探测本机是否存在独立显卡（NVML 可用或 DXGI 存在 ≥ 2 GB 专用显存适配器）。</summary>
    public static bool HasDiscreteGpu()
    {
        try
        {
            if (NvmlProbe.TryQuery(out _) is not null)
            {
                return true;
            }

            return DxgiProbe.HasDiscreteAdapter();
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ NVML

    private static class NvmlProbe
    {
        // nvml_api_version: (2 << 24) | sizeof(nvmlMemory_v2_t) = 0x0200_0028
        private static readonly uint NvmlMemoryV2Version = 0x0200_0000u | (uint)Marshal.SizeOf<NvmlMemoryV2>();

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
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetMemoryInfoV2_t(nint device, ref NvmlMemoryV2 memory);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int nvmlDeviceGetMemoryInfoV1_t(nint device, ref NvmlMemoryV1 memory);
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
                var getMemoryV2 = TryLoad<nvmlDeviceGetMemoryInfoV2_t>(lib, "nvmlDeviceGetMemoryInfo_v2");
                var getMemoryV1 = TryLoad<nvmlDeviceGetMemoryInfoV1_t>(lib, "nvmlDeviceGetMemoryInfo");
                var getUtilization = TryLoad<nvmlDeviceGetUtilizationRates_t>(lib, "nvmlDeviceGetUtilizationRates");

                if (getMemoryV2 is null && getMemoryV1 is null)
                {
                    error = "nvmlDeviceGetMemoryInfo exports missing";
                    return null;
                }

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

                    // 遍历所有 NVIDIA 显卡，取空闲显存最大的一块。
                    ulong bestFree = 0, bestTotal = 0;
                    uint bestUtil = 0;
                    bool found = false;
                    int lastMemRc = 0;

                    for (uint i = 0; i < count; i++)
                    {
                        if (getHandle(i, out nint device) != NvmlSuccess)
                        {
                            continue;
                        }

                        ulong total = 0, free = 0;
                        bool ok = false;

                        if (getMemoryV2 is not null)
                        {
                            var mem2 = new NvmlMemoryV2 { version = NvmlMemoryV2Version };
                            lastMemRc = getMemoryV2(device, ref mem2);
                            if (lastMemRc == NvmlSuccess && mem2.total > 0)
                            {
                                total = mem2.total;
                                free = mem2.free;
                                ok = true;
                            }
                        }

                        if (!ok && getMemoryV1 is not null)
                        {
                            var mem1 = new NvmlMemoryV1();
                            lastMemRc = getMemoryV1(device, ref mem1);
                            if (lastMemRc == NvmlSuccess && mem1.total > 0)
                            {
                                total = mem1.total;
                                free = mem1.free;
                                ok = true;
                            }
                        }

                        if (!ok)
                        {
                            continue;
                        }

                        uint util = 0;
                        if (getUtilization is not null && getUtilization(device, out nvmlUtilization_t u) == NvmlSuccess)
                        {
                            util = u.gpu;
                        }

                        if (!found || free > bestFree)
                        {
                            found = true;
                            bestFree = free;
                            bestTotal = total;
                            bestUtil = util;
                        }
                    }

                    if (!found)
                    {
                        error = $"no NVIDIA device reported memory info (last rc={lastMemRc})";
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

        private static T? TryLoad<T>(nint lib, string name) where T : Delegate
            => NativeLibrary.TryGetExport(lib, name, out nint ptr) && ptr != 0
                ? Marshal.GetDelegateForFunctionPointer<T>(ptr)
                : null;
    }

    // ------------------------------------------------------------------ DXGI

    private static unsafe class DxgiProbe
    {
        private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IID_IDXGIAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

        private const uint DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0;
        private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

        // COM vtable 槽位（x64）：
        // IUnknown: QueryInterface(0) AddRef(1) Release(2)
        // IDXGIObject: SetPrivateData(3) SetPrivateDataInterface(4) GetPrivateData(5) GetParent(6)
        // IDXGIFactory: EnumAdapters(7) MakeWindowAssociation(8) GetWindowAssociation(9) CreateSwapChain(10) CreateSoftwareAdapter(11)
        // IDXGIFactory1: EnumAdapters1(12)
        private const int VtQueryInterface = 0;
        private const int VtRelease = 2;
        private const int VtFactoryEnumAdapters1 = 12;

        // IDXGIAdapter: EnumOutputs(7) GetDesc(8) CheckInterfaceSupport(9)
        // IDXGIAdapter1: GetDesc1(10)
        // IDXGIAdapter2: GetDesc2(11)
        // IDXGIAdapter3: RegisterHardwareContentProtectionTeardownStatusEvent(12) Unregister...(13) QueryVideoMemoryInfo(14)
        private const int VtAdapter1GetDesc1 = 10;
        private const int VtAdapter3QueryVideoMemoryInfo = 14;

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
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint*)(factoryVt + VtFactoryEnumAdapters1 * sizeof(nint)));

                bool found = false;
                bool bestIsDiscrete = false;
                ulong bestBudget = 0, bestUsage = 0;

                for (uint i = 0; ; i++)
                {
                    int r = enumAdapters1(factory, i, out nint adapter);
                    if (r != 0 || adapter == 0)
                    {
                        break; // DXGI_ERROR_NOT_FOUND: 枚举结束
                    }

                    try
                    {
                        nint adapterVt = *(nint*)adapter;
                        var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DXGI_ADAPTER_DESC1*, int>)(*(nint*)(adapterVt + VtAdapter1GetDesc1 * sizeof(nint)));
                        var desc = new DXGI_ADAPTER_DESC1();
                        if (getDesc1(adapter, &desc) != 0)
                        {
                            continue;
                        }

                        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                        {
                            continue; // 跳过 Microsoft Basic Render Driver 等软件适配器
                        }

                        bool isDiscrete = desc.DedicatedVideoMemory > 0;

                        var queryInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, out nint, int>)(*(nint*)(adapterVt + VtQueryInterface * sizeof(nint)));
                        Guid iidAdapter3 = IID_IDXGIAdapter3;
                        if (queryInterface(adapter, &iidAdapter3, out nint adapter3) == 0 && adapter3 != 0)
                        {
                            try
                            {
                                nint adapter3Vt = *(nint*)adapter3;
                                var queryVideoMemory = (delegate* unmanaged[Stdcall]<nint, uint, uint, out DXGI_QUERY_VIDEO_MEMORY_INFO, int>)(*(nint*)(adapter3Vt + VtAdapter3QueryVideoMemoryInfo * sizeof(nint)));
                                if (queryVideoMemory(adapter3, 0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, out DXGI_QUERY_VIDEO_MEMORY_INFO info) == 0
                                    && info.Budget > 0)
                                {
                                    bool better = !found
                                        || (isDiscrete && !bestIsDiscrete)
                                        || (isDiscrete == bestIsDiscrete && info.Budget > bestBudget);
                                    if (better)
                                    {
                                        found = true;
                                        bestIsDiscrete = isDiscrete;
                                        bestBudget = info.Budget;
                                        bestUsage = info.CurrentUsage;
                                    }
                                }
                            }
                            finally
                            {
                                ReleaseCom(adapter3);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(adapter);
                    }
                }

                if (!found)
                {
                    error = "no hardware DXGI adapter with video memory info";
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
                    ReleaseCom(factory);
                }
            }
        }

        public static bool HasDiscreteAdapter()
        {
            nint factory = 0;
            try
            {
                Guid iidFactory = IID_IDXGIFactory1;
                int hr = NativeMethods.CreateDXGIFactory1(ref iidFactory, out factory);
                if (hr != 0 || factory == 0)
                {
                    return false;
                }

                nint factoryVt = *(nint*)factory;
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint*)(factoryVt + VtFactoryEnumAdapters1 * sizeof(nint)));

                for (uint i = 0; ; i++)
                {
                    int r = enumAdapters1(factory, i, out nint adapter);
                    if (r != 0 || adapter == 0)
                    {
                        break;
                    }

                    try
                    {
                        nint adapterVt = *(nint*)adapter;
                        var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DXGI_ADAPTER_DESC1*, int>)(*(nint*)(adapterVt + VtAdapter1GetDesc1 * sizeof(nint)));
                        var desc = new DXGI_ADAPTER_DESC1();
                        if (getDesc1(adapter, &desc) != 0)
                        {
                            continue;
                        }

                        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                        {
                            continue;
                        }

                        if (IsDiscreteDedicatedVram(desc.DedicatedVideoMemory))
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        ReleaseCom(adapter);
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (factory != 0)
                {
                    ReleaseCom(factory);
                }
            }
        }

        private static void ReleaseCom(nint comPtr)
        {
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint*)(*(nint*)comPtr + VtRelease * sizeof(nint)));
            release(comPtr);
        }
    }

    private static long ToMb(ulong bytes) => (long)(bytes / (1024 * 1024));
}
