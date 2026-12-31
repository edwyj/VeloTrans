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
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.ComputeResumeVramThresholdMb(null!));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.DecideForWarmGpu(null!, Gpu(1)));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.DecideForWarmGpu(new LlmConfig(), null!));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.DecideForTransition(null!, Gpu(1), ExecutionBackend.Gpu));
        Assert.Throws<ArgumentNullException>(() => LlamaDecisionPolicy.DecideForTransition(new LlmConfig(), null!, ExecutionBackend.Gpu));
    }

    [Fact]
    public void DecideForWarmGpu_FreeVramBetweenYieldAndMinStart_KeepsGpu()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048, YieldVramThresholdMb = 1024 };

        BackendDecision decision = LlamaDecisionPolicy.DecideForWarmGpu(config, Gpu(freeMb: 1750, utilization: 10));

        Assert.Equal(ExecutionBackend.Gpu, decision.Backend);
    }

    [Fact]
    public void DecideForWarmGpu_HighUtilizationSpike_KeepsGpu()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048, YieldVramThresholdMb = 1024, MaxGpuUtilPercent = 85 };

        BackendDecision decision = LlamaDecisionPolicy.DecideForWarmGpu(config, Gpu(freeMb: 1750, utilization: 98));

        Assert.Equal(ExecutionBackend.Gpu, decision.Backend);
    }

    [Fact]
    public void DecideForWarmGpu_FreeVramBelowYield_SwitchesToCpu()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048, YieldVramThresholdMb = 1024 };

        BackendDecision decision = LlamaDecisionPolicy.DecideForWarmGpu(config, Gpu(freeMb: 1023, utilization: 10));

        Assert.Equal(ExecutionBackend.Cpu, decision.Backend);
        Assert.Contains("礼让", decision.Reason);
    }

    [Fact]
    public void DecideForWarmGpu_CpuOnlyOrUnavailable_SwitchesToCpu()
    {
        LlmConfig cpuOnly = new() { DeviceMode = DeviceMode.CpuOnly };
        Assert.Equal(ExecutionBackend.Cpu, LlamaDecisionPolicy.DecideForWarmGpu(cpuOnly, Gpu(8000)).Backend);

        LlmConfig auto = new();
        Assert.Equal(ExecutionBackend.Cpu, LlamaDecisionPolicy.DecideForWarmGpu(auto, NoGpu()).Backend);
    }

    [Fact]
    public void ComputeResumeVramThresholdMb_RespectsYieldPlusFootprintPlusMarginAndMinFreeVram()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048, YieldVramThresholdMb = 1024 };

        // 1024 + 1536 + 256 = 2816 > 2048
        Assert.Equal(2816, LlamaDecisionPolicy.ComputeResumeVramThresholdMb(config));
        // 1024 + 1600 + 256 = 2880
        Assert.Equal(2880, LlamaDecisionPolicy.ComputeResumeVramThresholdMb(config, estimatedGpuFootprintMb: 1600));
        // 当 MinFreeVramMb 更大时，保留 MinFreeVramMb
        LlmConfig highMin = new() { MinFreeVramMb = 4096, YieldVramThresholdMb = 1024 };
        Assert.Equal(4096, LlamaDecisionPolicy.ComputeResumeVramThresholdMb(highMin, estimatedGpuFootprintMb: 1536));
    }

    [Fact]
    public void DecideForTransition_FullSequence_PreventsGpuCpuPingPong()
    {
        LlmConfig config = new() { MinFreeVramMb = 2048, YieldVramThresholdMb = 1024, MaxGpuUtilPercent = 85 };

        // 1. 冷启动 3341 MB -> 上 GPU
        BackendDecision cold = LlamaDecisionPolicy.DecideForTransition(config, Gpu(3341, 3), currentBackend: null);
        Assert.Equal(ExecutionBackend.Gpu, cold.Backend);

        // 2. 热态 GPU 占用后剩余 1750 MB，且刚完成推理利用率峰值 95% -> 保持 GPU
        BackendDecision warm = LlamaDecisionPolicy.DecideForTransition(config, Gpu(1750, 95), currentBackend: ExecutionBackend.Gpu);
        Assert.Equal(ExecutionBackend.Gpu, warm.Backend);

        // 3. 外部应用抢占显存降至 800 MB -> 低于礼让阈值，切 CPU
        BackendDecision yield = LlamaDecisionPolicy.DecideForTransition(config, Gpu(800, 20), currentBackend: ExecutionBackend.Gpu);
        Assert.Equal(ExecutionBackend.Cpu, yield.Backend);

        // 4. 礼让后空闲显存回到 2350 MB（>= MinFreeVramMb 2048，但 < 恢复门槛 2816）-> 保持 CPU 不反弹
        long resumeThreshold = LlamaDecisionPolicy.ComputeResumeVramThresholdMb(config);
        Assert.Equal(2816, resumeThreshold);
        BackendDecision holdCpu = LlamaDecisionPolicy.DecideForTransition(config, Gpu(2350, 5), currentBackend: ExecutionBackend.Cpu, minResumeVramMb: resumeThreshold);
        Assert.Equal(ExecutionBackend.Cpu, holdCpu.Backend);
        Assert.Contains("恢复", holdCpu.Reason);

        // 5. 外部释放显存回升至 4000 MB (>= 2816) -> 重新切回 GPU
        BackendDecision resume = LlamaDecisionPolicy.DecideForTransition(config, Gpu(4000, 5), currentBackend: ExecutionBackend.Cpu, minResumeVramMb: resumeThreshold);
        Assert.Equal(ExecutionBackend.Gpu, resume.Backend);
    }
}

public class LlamaDeviceSelectorTests
{
    [Fact]
    public void PickBestVulkanDevice_NvidiaAndIntel_SelectsNvidia()
    {
        const string output = """
            Available devices:
              Vulkan0: NVIDIA GeForce RTX 5060 Laptop GPU (7899 MiB, 7131 MiB free)
              Vulkan1: Intel(R) RaptorLake-S Mobile Graphics Controller (16182 MiB, 15414 MiB free)
            """;

        Assert.Equal("Vulkan0", LlamaDeviceSelector.PickBestVulkanDevice(output));
    }

    [Fact]
    public void PickBestVulkanDevice_IntelFirstNvidiaSecond_SelectsNvidia()
    {
        const string output = """
            Available devices:
              Vulkan0: Intel(R) UHD Graphics 770 (16000 MiB, 15000 MiB free)
              Vulkan1: NVIDIA GeForce RTX 4070 (12288 MiB, 11000 MiB free)
            """;

        Assert.Equal("Vulkan1", LlamaDeviceSelector.PickBestVulkanDevice(output));
    }

    [Fact]
    public void PickBestVulkanDevice_AmdIntegratedAndDiscrete_SelectsDiscrete()
    {
        const string output = """
            Available devices:
              Vulkan0: AMD Radeon(TM) Graphics (8192 MiB, 7000 MiB free)
              Vulkan1: AMD Radeon RX 7800 XT (16384 MiB, 15500 MiB free)
            """;

        Assert.Equal("Vulkan1", LlamaDeviceSelector.PickBestVulkanDevice(output));
    }

    [Fact]
    public void PickBestVulkanDevice_SingleIntegratedGpu_SelectsIt()
    {
        const string output = """
            Available devices:
              Vulkan0: Intel(R) Iris Xe Graphics (16000 MiB, 12000 MiB free)
            """;

        Assert.Equal("Vulkan0", LlamaDeviceSelector.PickBestVulkanDevice(output));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("Available devices:\n  Vulkan0: Microsoft Basic Render Driver (1024 MiB, 1024 MiB free)")]
    public void PickBestVulkanDevice_NoHardwareGpu_ReturnsNull(string? output)
    {
        Assert.Null(LlamaDeviceSelector.PickBestVulkanDevice(output));
    }
}

public class LlamaProcessEnvironmentTests
{
    [Fact]
    public void PrependAppBaseToPath_PrependsBeforeExistingPath()
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo();
        startInfo.Environment["PATH"] = @"C:\Windows\System32;C:\Tools";

        LlamaProcessEnvironment.PrependAppBaseToPath(startInfo, @"C:\Apps\VeloTrans\");

        Assert.Equal(@"C:\Apps\VeloTrans;C:\Windows\System32;C:\Tools", startInfo.Environment["PATH"]);
    }

    [Fact]
    public void PrependAppBaseToPath_RespectsCaseInsensitivePathKey()
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo();
        startInfo.Environment.Clear();
        startInfo.Environment["Path"] = @"C:\Windows\System32";

        LlamaProcessEnvironment.PrependAppBaseToPath(startInfo, @"C:\Apps\VeloTrans");

        Assert.Single(startInfo.Environment.Keys, k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\Apps\VeloTrans;C:\Windows\System32", startInfo.Environment["Path"]);
    }

    [Fact]
    public void PrependAppBaseToPath_DoesNotDuplicateWhenAlreadyFirst()
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo();
        startInfo.Environment["PATH"] = @"C:\Apps\VeloTrans\;C:\Windows\System32";

        LlamaProcessEnvironment.PrependAppBaseToPath(startInfo, @"c:\apps\velotrans");

        Assert.Equal(@"C:\Apps\VeloTrans\;C:\Windows\System32", startInfo.Environment["PATH"]);
    }

    [Fact]
    public void ConfigureVulkanGpuEnvironment_DisablesHostVisibleVidmem()
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo();

        LlamaProcessEnvironment.ConfigureVulkanGpuEnvironment(startInfo);

        Assert.Equal("1", startInfo.Environment["GGML_VK_DISABLE_HOST_VISIBLE_VIDMEM"]);
    }
}
