using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Llm;
using VeloTrans.Win32;
using Xunit;

namespace VeloTrans.Tests;

public class LlamaDecisionPolicyTests
{
    private static GpuStatus Gpu(long freeMb, int utilization = 10) =>
        new(true, freeMb, 8192, utilization, "Mock");

    private static GpuStatus NoGpu() =>
        new(false, 0, 0, 0, "None", "nvml.dll not found");

    [Fact]
    public void Auto_AllConditionsMet_PicksGpu()
    {
        LlmConfig config = new();

        BackendDecision decision = LlamaDecisionPolicy.Decide(config, Gpu(freeMb: 4096, utilization: 20));

        Assert.Equal(ExecutionBackend.Gpu, decision.Backend);
        Assert.False(string.IsNullOrEmpty(decision.Reason));
    }

    [Fact]
    public void Auto_FreeVramBelowMinimum_PicksCpu()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048 };

        BackendDecision decision = LlamaDecisionPolicy.Decide(config, Gpu(freeMb: 2047));

        Assert.Equal(ExecutionBackend.Cpu, decision.Backend);
        Assert.Contains("显存", decision.Reason);
    }

    [Fact]
    public void Auto_FreeVramExactlyAtMinimum_PicksGpu()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048 };

        Assert.Equal(ExecutionBackend.Gpu, LlamaDecisionPolicy.Decide(config, Gpu(2048)).Backend);
    }

    [Theory]
    [InlineData(85)]
    [InlineData(100)]
    public void Auto_UtilizationAtOrAboveLimit_PicksCpu(int utilization)
    {
        LlmConfig config = new() { MaxGpuUtilPercent = 85 };

        BackendDecision decision = LlamaDecisionPolicy.Decide(config, Gpu(4096, utilization));

        Assert.Equal(ExecutionBackend.Cpu, decision.Backend);
        Assert.Contains("利用率", decision.Reason);
    }

    [Fact]
    public void Auto_UtilizationJustBelowLimit_PicksGpu()
    {
        LlmConfig config = new() { MaxGpuUtilPercent = 85 };

        Assert.Equal(ExecutionBackend.Gpu, LlamaDecisionPolicy.Decide(config, Gpu(4096, 84)).Backend);
    }

    [Fact]
    public void Auto_GpuUnavailable_PicksCpu_RegardlessOfThresholds()
    {
        // 即使阈值为 0（数值上“满足”），GPU 不可用也必须走 CPU。
        LlmConfig config = new() { MinFreeVramMb = 0, MaxGpuUtilPercent = 100 };

        BackendDecision decision = LlamaDecisionPolicy.Decide(config, NoGpu());

        Assert.Equal(ExecutionBackend.Cpu, decision.Backend);
        Assert.Contains("nvml.dll not found", decision.Reason);
    }

    [Fact]
    public void CpuOnly_AlwaysPicksCpu_EvenWithPlentyOfVram()
    {
        LlmConfig config = new() { DeviceMode = DeviceMode.CpuOnly };

        BackendDecision decision = LlamaDecisionPolicy.Decide(config, Gpu(12000, 0));

        Assert.Equal(ExecutionBackend.Cpu, decision.Backend);
        Assert.Contains("CpuOnly", decision.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(64)]
    public void ResolveCpuThreads_ExplicitValueIsUsedAsIs(int threads)
    {
        Assert.Equal(threads, LlamaDecisionPolicy.ResolveCpuThreads(new LlmConfig { CpuThreads = threads }));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void ResolveCpuThreads_AutoIsClampedToTwoAndEight(int auto)
    {
        int resolved = LlamaDecisionPolicy.ResolveCpuThreads(new LlmConfig { CpuThreads = auto });

        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), resolved);
        Assert.InRange(resolved, 2, 8);
    }

    [Fact]
    public void ResolveCpuThreads_AutoNeverExceedsProcessorCount()
    {
        int resolved = LlamaDecisionPolicy.ResolveCpuThreads(new LlmConfig());
        Assert.InRange(resolved, 2, 8);
        Assert.True(resolved <= Math.Max(2, Environment.ProcessorCount));
        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), resolved);
    }

    [Fact]
    public void Decide_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.Decide(null!, Gpu(1)));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.Decide(new LlmConfig(), null!));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.ResolveCpuThreads(null!));
    }
}
