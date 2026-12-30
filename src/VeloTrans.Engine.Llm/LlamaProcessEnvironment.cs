using System.Diagnostics;

namespace VeloTrans.Engine.Llm;

/// <summary>
/// 辅助配置 <c>llama-server.exe</c> 子进程环境，确保优先搜索应用目录中的本地 VC++ 运行库 DLL。
/// </summary>
public static class LlamaProcessEnvironment
{
    /// <summary>
    /// 将应用基目录（默认 <see cref="AppContext.BaseDirectory"/>）前置到子进程的 <c>PATH</c> 环境变量中。
    /// 若已位于首位则不重复插入。
    /// </summary>
    public static void PrependAppBaseToPath(ProcessStartInfo startInfo, string? appBaseDir = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        string baseDir = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir));

        string pathKey = "PATH";
        string existing = string.Empty;
        foreach (string key in startInfo.Environment.Keys)
        {
            if (string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase))
            {
                pathKey = key;
                existing = startInfo.Environment[key] ?? string.Empty;
                break;
            }
        }

        if (StartsWithDirectory(existing, baseDir))
        {
            return;
        }

        startInfo.Environment[pathKey] = string.IsNullOrEmpty(existing)
            ? baseDir
            : $"{baseDir};{existing}";
    }

    /// <summary>
    /// 禁用 ggml-vulkan 的 Host-Visible VRAM（ReBAR）直映分配，改用标准 Device-Local 显存 + Staging，
    /// 避免 Windows WDDM 在桌面显存半满时将 ReBAR 权重页换出到系统内存导致推理速度暴跌 10 倍以上。
    /// </summary>
    public static void ConfigureVulkanGpuEnvironment(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        startInfo.Environment["GGML_VK_DISABLE_HOST_VISIBLE_VIDMEM"] = "1";
    }

    private static bool StartsWithDirectory(string pathValue, string normalizedDir)
    {
        if (string.IsNullOrEmpty(pathValue))
        {
            return false;
        }

        int sepIndex = pathValue.IndexOf(';');
        string firstSegment = sepIndex >= 0 ? pathValue[..sepIndex] : pathValue;
        string trimmedFirst = Path.TrimEndingDirectorySeparator(firstSegment.Trim());
        return string.Equals(trimmedFirst, normalizedDir, StringComparison.OrdinalIgnoreCase);
    }
}
