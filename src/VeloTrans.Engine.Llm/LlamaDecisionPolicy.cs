using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Win32;

namespace VeloTrans.Engine.Llm;

/// <summary>llama-server 的推理后端。</summary>
public enum ExecutionBackend
{
    /// <summary>GPU（Vulkan，<c>--n-gpu-layers 99</c>）。</summary>
    Gpu = 0,

    /// <summary>纯 CPU（<c>-dev none</c>，0 显存占用）。</summary>
    Cpu = 1,
}

/// <summary>一次后端决策结果。</summary>
/// <param name="Backend">选定的后端。</param>
/// <param name="Reason">选择原因（用于日志与排查）。</param>
public sealed record BackendDecision(ExecutionBackend Backend, string Reason);

/// <summary>启动前的 GPU / CPU 决策与 CPU 线程数计算（纯函数，便于单测）。</summary>
public static class LlamaDecisionPolicy
{
    /// <summary>
    /// 仅当 <see cref="DeviceMode.Auto"/> 且 GPU 可用、剩余显存充足、利用率低于上限时选择 GPU，其余一律 CPU。
    /// </summary>
    public static BackendDecision Decide(LlmConfig config, GpuStatus gpu)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(gpu);

        if (config.DeviceMode == DeviceMode.CpuOnly)
        {
            return new BackendDecision(ExecutionBackend.Cpu, "DeviceMode=CpuOnly，强制纯 CPU");
        }

        if (!gpu.IsAvailable)
        {
            return new BackendDecision(ExecutionBackend.Cpu, $"GPU 不可用：{gpu.Error ?? "未探测到可用显卡"}");
        }

        if (gpu.FreeVramMb < config.MinFreeVramMb)
        {
            return new BackendDecision(ExecutionBackend.Cpu, $"剩余显存不足：{gpu.FreeVramMb} MB < {config.MinFreeVramMb} MB");
        }

        if (gpu.UtilizationPercent >= config.MaxGpuUtilPercent)
        {
            return new BackendDecision(ExecutionBackend.Cpu, $"GPU 利用率过高：{gpu.UtilizationPercent}% >= {config.MaxGpuUtilPercent}%");
        }

        return new BackendDecision(ExecutionBackend.Gpu, $"剩余显存 {gpu.FreeVramMb} MB，利用率 {gpu.UtilizationPercent}%（{gpu.ProviderName}）");
    }

    /// <summary>配置值大于 0 时直接使用，否则取逻辑处理器数的一半并限制在 [2, 8]。</summary>
    public static int ResolveCpuThreads(LlmConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.CpuThreads > 0
            ? config.CpuThreads
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    }
}
