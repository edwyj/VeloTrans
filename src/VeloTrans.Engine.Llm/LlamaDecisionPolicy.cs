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
    /// <summary>显存礼让后重新启用 GPU 的额外滞回余量（MB），防止刚好卡在临界值附近反复抖动。</summary>
    public const int ResumeVramHysteresisMarginMb = 256;

    /// <summary>尚未实测 GPU 进程自身显存占用时的默认估算值（MB）。</summary>
    public const int DefaultEstimatedGpuVramMb = 1536;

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

    /// <summary>
    /// 计算显存礼让后重新切回 GPU 所需的最小剩余显存（MB）。
    /// 取 <see cref="LlmConfig.MinFreeVramMb"/> 与 <c>YieldVramThresholdMb + estimatedGpuFootprintMb + ResumeVramHysteresisMarginMb</c> 的较大值。
    /// </summary>
    public static long ComputeResumeVramThresholdMb(LlmConfig config, long estimatedGpuFootprintMb = DefaultEstimatedGpuVramMb)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Math.Max(
            config.MinFreeVramMb,
            (long)config.YieldVramThresholdMb + Math.Max(0, estimatedGpuFootprintMb) + ResumeVramHysteresisMarginMb);
    }

    /// <summary>
    /// 针对已经处于热态 GPU 的会话进行续用决策：
    /// 不再用冷启动门槛 <see cref="LlmConfig.MinFreeVramMb"/>（因为当前进程自身已占用约 1.5 GB 显存），
    /// 也不因单次 NVML 滑窗利用率峰值强行杀掉热态 GPU；仅在强制 CPU、GPU 不可用或剩余显存低于 <see cref="LlmConfig.YieldVramThresholdMb"/> 时切回 CPU。
    /// </summary>
    public static BackendDecision DecideForWarmGpu(LlmConfig config, GpuStatus gpu)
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

        if (gpu.FreeVramMb < config.YieldVramThresholdMb)
        {
            return new BackendDecision(ExecutionBackend.Cpu, $"剩余显存低于礼让阈值：{gpu.FreeVramMb} MB < {config.YieldVramThresholdMb} MB");
        }

        return new BackendDecision(ExecutionBackend.Gpu, $"热态 GPU 续用（剩余显存 {gpu.FreeVramMb} MB，利用率 {gpu.UtilizationPercent}%，{gpu.ProviderName}）");
    }

    /// <summary>
    /// 带当前后端上下文的切换决策：热态 GPU 使用 <see cref="DecideForWarmGpu"/>，
    /// 未在 GPU 运行时使用冷启动决策 <see cref="Decide"/>，并在礼让后要求显存恢复到 <paramref name="minResumeVramMb"/> 以上。
    /// </summary>
    public static BackendDecision DecideForTransition(
        LlmConfig config,
        GpuStatus gpu,
        ExecutionBackend? currentBackend,
        long minResumeVramMb = 0)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(gpu);

        if (currentBackend == ExecutionBackend.Gpu)
        {
            return DecideForWarmGpu(config, gpu);
        }

        BackendDecision decision = Decide(config, gpu);
        if (decision.Backend == ExecutionBackend.Gpu && minResumeVramMb > 0 && gpu.FreeVramMb < minResumeVramMb)
        {
            return new BackendDecision(
                ExecutionBackend.Cpu,
                $"显存礼让后尚未充分恢复：{gpu.FreeVramMb} MB < 恢复门槛 {minResumeVramMb} MB");
        }

        return decision;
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
