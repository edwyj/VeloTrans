using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VeloTrans.Engine.Llm;

/// <summary>从 <c>llama-server.exe --list-devices</c> 识别出的硬件 Vulkan 设备。</summary>
/// <param name="DeviceId">Vulkan 设备编号（如 <c>Vulkan0</c>）。</param>
/// <param name="Name">设备名称。</param>
/// <param name="IsDiscrete">是否为独立显卡（核显为 false，Auto 模式下会先实测再决定是否启用）。</param>
public sealed record VulkanDeviceInfo(string DeviceId, string Name, bool IsDiscrete);

/// <summary>
/// 解析并缓存 <c>llama-server.exe --list-devices</c> 的 Vulkan 设备列表，优先绑定独显（如 <c>Vulkan0</c>），
/// 避免笔记本上 llama-server 同时初始化独显与核显导致冷启动耗时翻数倍；对核显提供结构化标记以便按实测择优。
/// </summary>
public static partial class LlamaDeviceSelector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly ConcurrentDictionary<string, Lazy<Task<VulkanDeviceInfo?>>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\s*(Vulkan\d+)\s*:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex VulkanDeviceLine();

    /// <summary>
    /// 从 <c>--list-devices</c> 输出中挑选最佳硬件 Vulkan 设备信息。
    /// 优先级：独显 &gt; 核显（均跳过软件渲染器）；同级别取序号最小者。无可用设备返回 null。
    /// </summary>
    public static VulkanDeviceInfo? PickBestVulkanDeviceInfo(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        VulkanDeviceInfo? bestDiscrete = null;
        VulkanDeviceInfo? bestIntegrated = null;

        foreach (Match match in VulkanDeviceLine().Matches(output))
        {
            string id = match.Groups[1].Value;
            string name = match.Groups[2].Value;

            if (IsSoftwareRenderer(name))
            {
                continue;
            }

            if (IsDiscreteGpu(name))
            {
                bestDiscrete ??= new VulkanDeviceInfo(id, name, IsDiscrete: true);
            }
            else
            {
                bestIntegrated ??= new VulkanDeviceInfo(id, name, IsDiscrete: false);
            }
        }

        return bestDiscrete ?? bestIntegrated;
    }

    /// <summary>
    /// 从 <c>--list-devices</c> 输出中挑选最佳 Vulkan 设备名（如 <c>Vulkan0</c>）。
    /// </summary>
    public static string? PickBestVulkanDevice(string? output)
        => PickBestVulkanDeviceInfo(output)?.DeviceId;

    /// <summary>
    /// 按规范化后的 <paramref name="serverPath"/> 缓存探测结果；瞬态失败不写入永久缓存。
    /// </summary>
    public static async Task<VulkanDeviceInfo?> ProbeBestVulkanDeviceInfoAsync(string serverPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
        {
            return null;
        }

        string key = Path.GetFullPath(serverPath);
        Lazy<Task<VulkanDeviceInfo?>> lazy = Cache.GetOrAdd(
            key,
            static path => new Lazy<Task<VulkanDeviceInfo?>>(() => RunListDevicesAsync(path)));

        try
        {
            VulkanDeviceInfo? result = await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
            if (result is null)
            {
                // 失败或无结果时不永久锁死缓存，允许后续重试。
                Cache.TryRemove(new KeyValuePair<string, Lazy<Task<VulkanDeviceInfo?>>>(key, lazy));
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Cache.TryRemove(new KeyValuePair<string, Lazy<Task<VulkanDeviceInfo?>>>(key, lazy));
            return null;
        }
    }

    /// <summary>
    /// 按规范化后的 <paramref name="serverPath"/> 探测并缓存最佳 Vulkan 设备名。
    /// </summary>
    public static async Task<string?> ProbeBestVulkanDeviceAsync(string serverPath, CancellationToken ct = default)
        => (await ProbeBestVulkanDeviceInfoAsync(serverPath, ct).ConfigureAwait(false))?.DeviceId;

    private static async Task<VulkanDeviceInfo?> RunListDevicesAsync(string serverPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = serverPath,
                WorkingDirectory = Path.GetDirectoryName(serverPath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            LlamaProcessEnvironment.PrependAppBaseToPath(startInfo);
            startInfo.ArgumentList.Add("--list-devices");

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(ProbeTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            string combined = await stdoutTask.ConfigureAwait(false)
                + Environment.NewLine
                + await stderrTask.ConfigureAwait(false);
            return PickBestVulkanDeviceInfo(combined);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 探测 Vulkan 设备失败（忽略）：{ex.Message}");
            return null;
        }
    }

    private static bool IsSoftwareRenderer(string name)
        => name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
            || name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDiscreteGpu(string name)
    {
        if (name.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Iris", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RaptorLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AlderLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TigerLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("MeteorLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LunarLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ArrowLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(TM) Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(TM) 130V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(TM) 140V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon 680M", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon 780M", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon 880M", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon 890M", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon 8060S", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Vega", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RTX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GTX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Tesla", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon PRO", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc A", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc B", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(TM) A", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(TM) B", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc Pro", StringComparison.OrdinalIgnoreCase);
    }
}
