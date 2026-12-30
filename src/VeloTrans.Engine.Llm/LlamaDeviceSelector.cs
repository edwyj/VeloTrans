using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VeloTrans.Engine.Llm;

/// <summary>
/// 解析并缓存 <c>llama-server.exe --list-devices</c> 的 Vulkan 设备列表，优先绑定独显（如 <c>Vulkan0</c>），
/// 避免双显卡笔记本上 llama-server 同时初始化独显与核显导致冷启动耗时翻数倍。
/// </summary>
public static partial class LlamaDeviceSelector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\s*(Vulkan\d+)\s*:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex VulkanDeviceLine();

    /// <summary>
    /// 从 <c>--list-devices</c> 输出中挑选最佳 Vulkan 设备名（如 <c>Vulkan0</c>）。
    /// 优先级：独显 &gt; 核显（均跳过软件渲染器）；同级别取序号最小者。无可用设备返回 null。
    /// </summary>
    public static string? PickBestVulkanDevice(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string? bestDiscrete = null;
        string? bestIntegrated = null;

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
                bestDiscrete ??= id;
            }
            else
            {
                bestIntegrated ??= id;
            }
        }

        return bestDiscrete ?? bestIntegrated;
    }

    /// <summary>
    /// 按规范化后的 <paramref name="serverPath"/> 缓存探测结果；瞬态失败不写入永久缓存。
    /// </summary>
    public static async Task<string?> ProbeBestVulkanDeviceAsync(string serverPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
        {
            return null;
        }

        string key = Path.GetFullPath(serverPath);
        Lazy<Task<string?>> lazy = Cache.GetOrAdd(
            key,
            static path => new Lazy<Task<string?>>(() => RunListDevicesAsync(path)));

        try
        {
            string? result = await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
            if (result is null)
            {
                // 失败或无结果时不永久锁死缓存，允许后续重试。
                Cache.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(key, lazy));
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Cache.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(key, lazy));
            return null;
        }
    }

    private static async Task<string?> RunListDevicesAsync(string serverPath)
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
            return PickBestVulkanDevice(combined);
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

    private static bool IsDiscreteGpu(string name)
    {
        if (name.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Iris", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RaptorLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AlderLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TigerLake", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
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
            || name.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc(", StringComparison.OrdinalIgnoreCase);
    }
}
