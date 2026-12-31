using VeloTrans.Engine.Llm;
using Xunit;

namespace VeloTrans.Tests;

public class DeviceBenchmarkServiceTests
{
    [Theory]
    [InlineData("Vulkan0: NVIDIA GeForce RTX 5060 Laptop GPU (7899 MiB, 7131 MiB free)", "Vulkan0", true)]
    [InlineData("Vulkan0: AMD Radeon RX 7800 XT (16384 MiB, 15500 MiB free)", "Vulkan0", true)]
    [InlineData("Vulkan0: Intel(R) Arc(TM) A770 Graphics (16384 MiB, 15000 MiB free)", "Vulkan0", true)]
    [InlineData("Vulkan0: Intel(R) Arc(TM) B580 Graphics (12288 MiB, 11000 MiB free)", "Vulkan0", true)]
    [InlineData("Vulkan0: Intel(R) UHD Graphics 770 (16000 MiB, 15000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: Intel(R) Iris Xe Graphics (16000 MiB, 12000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: Intel(R) RaptorLake-S Mobile Graphics Controller (16182 MiB, 15414 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: Intel(R) Arc(TM) 140V GPU (16000 MiB, 15000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: Intel(R) Arc(TM) Graphics (16000 MiB, 15000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: AMD Radeon(TM) Graphics (8192 MiB, 7000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: AMD Radeon 780M Graphics (8192 MiB, 7000 MiB free)", "Vulkan0", false)]
    [InlineData("Vulkan0: AMD Radeon 890M Graphics (8192 MiB, 7000 MiB free)", "Vulkan0", false)]
    public void PickBestVulkanDeviceInfo_ClassifiesDiscreteAndIntegratedCorrectly(
        string line,
        string expectedId,
        bool expectedIsDiscrete)
    {
        string output = $"Available devices:\n  {line}\n";

        VulkanDeviceInfo? info = LlamaDeviceSelector.PickBestVulkanDeviceInfo(output);

        Assert.NotNull(info);
        Assert.Equal(expectedId, info!.DeviceId);
        Assert.Equal(expectedIsDiscrete, info.IsDiscrete);
    }

    [Fact]
    public void Evaluate_RequiresClearAdvantageAndFastStartupForGpu()
    {
        // 核显达到 1.25x 且启动快 -> 选用 GPU
        (ExecutionBackend b1, string r1) = DeviceBenchmarkService.Evaluate(20.0, 25.0, 2.5);
        Assert.Equal(ExecutionBackend.Gpu, b1);
        Assert.Contains("1.25×", r1);

        // 刚好达到 1.20x -> 选用 GPU
        (ExecutionBackend b2, _) = DeviceBenchmarkService.Evaluate(20.0, 24.0, 2.5);
        Assert.Equal(ExecutionBackend.Gpu, b2);

        // 仅 1.12x（未跨过 1.20x 安全余量）-> 保持 CPU
        (ExecutionBackend b3, string r3) = DeviceBenchmarkService.Evaluate(20.0, 22.4, 2.5);
        Assert.Equal(ExecutionBackend.Cpu, b3);
        Assert.Contains("未明显快于", r3);

        // 弱核显慢于 CPU -> 保持 CPU
        (ExecutionBackend b4, _) = DeviceBenchmarkService.Evaluate(24.0, 11.5, 3.0);
        Assert.Equal(ExecutionBackend.Cpu, b4);

        // 启动过慢（> 8s）-> 保持 CPU
        (ExecutionBackend b5, string r5) = DeviceBenchmarkService.Evaluate(20.0, 40.0, 9.2);
        Assert.Equal(ExecutionBackend.Cpu, b5);
        Assert.Contains("启动耗时", r5);

        // 测速报错 -> 保持 CPU
        (ExecutionBackend b6, string r6) = DeviceBenchmarkService.Evaluate(20.0, 0, 0, "exit=-1");
        Assert.Equal(ExecutionBackend.Cpu, b6);
        Assert.Contains("exit=-1", r6);
    }

    [Fact]
    public void TryParseTokensPerSecond_PrefersTimingsAndFallsBackToUsage()
    {
        const string withTimings = """
            {
              "timings": { "predicted_per_second": 123.45 },
              "usage": { "completion_tokens": 20 }
            }
            """;
        Assert.Equal(123.45, DeviceBenchmarkService.TryParseTokensPerSecond(withTimings, elapsedSeconds: 2.0), 2);

        const string usageOnly = """
            {
              "usage": { "completion_tokens": 24 }
            }
            """;
        Assert.Equal(12.0, DeviceBenchmarkService.TryParseTokensPerSecond(usageOnly, elapsedSeconds: 2.0), 2);

        Assert.Equal(0, DeviceBenchmarkService.TryParseTokensPerSecond("invalid", 1.0));
        Assert.Equal(0, DeviceBenchmarkService.TryParseTokensPerSecond("{}", 1.0));
    }

    [Fact]
    public void Cache_RoundTripsValidatesHardwareKeyAndClears()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"velotrans-bench-cache-{Guid.NewGuid():N}");
        try
        {
            string key = DeviceBenchmarkService.BuildHardwareKey("i7-14650HX", "AMD Radeon(TM) Graphics", "Hy-MT3-1.8B-Q4_K_M.gguf");
            var result = new DeviceBenchmarkResult(
                key,
                "i7-14650HX",
                "Vulkan0",
                "AMD Radeon(TM) Graphics",
                GpuIsDiscrete: false,
                CpuTokensPerSec: 25.0,
                GpuTokensPerSec: 12.0,
                CpuStartupSeconds: 0.9,
                GpuStartupSeconds: 2.3,
                ExecutionBackend.Cpu,
                "GPU 未明显快于 CPU",
                new DateTimeOffset(2026, 12, 31, 2, 0, 0, TimeSpan.Zero));

            Assert.Null(DeviceBenchmarkService.LoadValidCache(key, tempDir));

            DeviceBenchmarkService.SaveCache(result, tempDir);
            DeviceBenchmarkResult? loaded = DeviceBenchmarkService.LoadValidCache(key, tempDir);
            Assert.NotNull(loaded);
            Assert.Equal(ExecutionBackend.Cpu, loaded!.RecommendedBackend);
            Assert.Equal(25.0, loaded.CpuTokensPerSec);
            Assert.Equal(12.0, loaded.GpuTokensPerSec);

            // 硬件指纹变更 -> 缓存自动失效
            string otherKey = DeviceBenchmarkService.BuildHardwareKey("i7-14650HX", "AMD Radeon 780M", "Hy-MT3-1.8B-Q4_K_M.gguf");
            Assert.Null(DeviceBenchmarkService.LoadValidCache(otherKey, tempDir));

            DeviceBenchmarkService.ClearCache(tempDir);
            Assert.Null(DeviceBenchmarkService.LoadCache(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
