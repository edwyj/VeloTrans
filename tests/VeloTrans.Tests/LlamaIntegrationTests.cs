using System.Diagnostics;
using System.Text.RegularExpressions;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;
using VeloTrans.Engine.Llm;
using VeloTrans.Win32;
using Xunit;

namespace VeloTrans.Tests;

/// <summary>
/// 用真实 llama-server.exe + Hy-MT3 模型跑完整链路。runtime 资产缺失时整类跳过。
/// 同一个类内的测试串行执行，避免多个 llama-server 同时抢 CPU / 显存。
/// </summary>
[Collection("LlamaIntegration")]
[Trait("Category", "Integration")]
public sealed class LlamaIntegrationTests
{
    private static readonly string ServerPath = PathResolver.ResolvePath(new LlmConfig().ServerPath);
    private static readonly string ModelPath = PathResolver.ResolvePath(new LlmConfig().ModelPath);
    private static bool RuntimeAvailable => File.Exists(ServerPath) && File.Exists(ModelPath);

    private static readonly Regex Chinese = new(@"[一-鿿]");
    private static readonly Regex Latin = new(@"[A-Za-z]");
    private static readonly Regex HiraganaKatakana = new(@"[ぁ-ゖァ-ヺ]");
    /// <summary>乱码迹象：连续替换符、无法解码的私有区/非字符码位。</summary>
    private static readonly Regex Garbage = new(@"�{2,}|[-\u0000-\u0008\u000E-\u001F]");

    /// <summary>严格的译文断言：非空、含目标语种字符、无乱码、且没有把原句原样照抄回来。</summary>
    private static void AssertCleanTranslation(string result, string source, Regex expected, string direction)
    {
        Assert.False(string.IsNullOrWhiteSpace(result), $"{direction} 译文不应为空");
        Assert.True(expected.IsMatch(result), $"{direction} 译文应含目标语言字符，实际：{result}");
        Assert.False(Garbage.IsMatch(result), $"{direction} 译文含乱码，实际：{result}");
        Assert.False(
            result.Contains(source, StringComparison.Ordinal),
            $"{direction} 译文不应重复原句，实际：{result}");
    }

    [RuntimeFact]
    public async Task CpuOnly_TranslatesEnToZh_AndStaysWarmCpu()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        await using var engine = new LlamaServerManager(config);

        const string Source = "Hello, world!";
        string result = await TranslateAsync(engine, new TranslationRequest(Source, Language.English, Language.Chinese));

        AssertCleanTranslation(result, Source, Chinese, "EN→ZH");
        Assert.True(
            result.Contains("你好", StringComparison.Ordinal) || result.Contains("世界", StringComparison.Ordinal),
            $"EN→ZH 译文应为真实中文翻译（如“你好，世界！”），实际：{result}");
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);
        Assert.Equal("CPU", engine.CurrentStatus.ActiveProvider);
        Assert.Equal(ExecutionBackend.Cpu, engine.Server!.Backend);
    }

    [RuntimeFact]
    public async Task CpuOnly_TranslatesZhToEn_StreamsMultipleChunks()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        await using var engine = new LlamaServerManager(config);

        const string Source = "今天天气真好";
        var chunks = new List<string>();
        await foreach (string chunk in engine.TranslateStreamAsync(new TranslationRequest(Source, Language.Chinese, Language.English)))
        {
            chunks.Add(chunk);
        }

        string result = string.Concat(chunks);
        AssertCleanTranslation(result, Source, Latin, "ZH→EN");
        Assert.False(Chinese.IsMatch(result), $"ZH→EN 译文不应残留中文，实际：{result}");
        Assert.True(
            Latin.Matches(result).Count >= result.Count(char.IsLetter) * 0.9,
            $"ZH→EN 译文应以英文为主，实际：{result}");
        Assert.True(chunks.Count >= 2, $"应逐增量流式产出，实际 {chunks.Count} 个片段");
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);
    }

    [RuntimeFact]
    public async Task CpuOnly_SecondRequestReusesWarmProcess_ThenReleaseStopsIt()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        await using var engine = new LlamaServerManager(config);

        await TranslateAsync(engine, new TranslationRequest("Hello, world!", Language.English, Language.Chinese));
        int pid = engine.Server!.ProcessId;
        int port = engine.Server.Port;

        // 第二次请求应复用同一热态进程，而不是重新加载模型。
        await TranslateAsync(engine, new TranslationRequest("谢谢", Language.Chinese, Language.English));
        Assert.Equal(pid, engine.Server!.ProcessId);
        Assert.Equal(port, engine.Server.Port);
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);

        await engine.ReleaseAsync();

        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
        Assert.Null(engine.CurrentStatus.ActiveProvider);
        Assert.Null(engine.Server);
        AssertProcessExited(pid);
    }

    [RuntimeFact]
    public async Task Auto_JaToZh_ThenDisposeKillsServer()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.Auto;
        GpuStatus liveGpu = new NvmlDxgiGpuMonitor().GetGpuStatus();
        await using var engine = new LlamaServerManager(config);

        string result = await TranslateAsync(engine, new TranslationRequest("今日はいい天気ですね。", Language.Japanese, Language.Chinese));

        Assert.True(Chinese.IsMatch(result), $"JA→ZH 译文应含中文，实际：{result}");
        Assert.False(
            HiraganaKatakana.IsMatch(result),
            $"JA→ZH 译文不应照抄日文假名，实际：{result}");
        Assert.False(Garbage.IsMatch(result), $"JA→ZH 译文含乱码，实际：{result}");

        if (liveGpu.IsAvailable && liveGpu.FreeVramMb >= config.Llm.MinFreeVramMb && liveGpu.UtilizationPercent < config.Llm.MaxGpuUtilPercent)
        {
            Assert.Equal(EngineState.WarmGpu, engine.CurrentStatus.State);
            Assert.Equal(ExecutionBackend.Gpu, engine.Server!.Backend);
        }
        else
        {
            Assert.Contains(engine.CurrentStatus.State, new[] { EngineState.WarmGpu, EngineState.WarmCpu });
        }

        LlamaServerInfo server = engine.Server!;
        AssertProcessAlive(server.ProcessId);

        await engine.DisposeAsync();
        await engine.DisposeAsync(); // 重复释放应安全

        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
        Assert.Null(engine.Server);
        AssertProcessExited(server.ProcessId);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.TranslateStreamAsync(new TranslationRequest("x", Language.English, Language.Chinese)).GetAsyncEnumerator().MoveNextAsync().AsTask());
    }

    [RuntimeFact]
    public async Task Auto_StatusChanged_FiresStartingThenWarm()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.Auto;
        await using var engine = new LlamaServerManager(config);
        var states = new List<EngineState>();
        engine.StatusChanged += (_, snapshot) => states.Add(snapshot.State);

        await TranslateAsync(engine, new TranslationRequest("こんにちは", Language.Japanese, Language.Chinese));

        Assert.Equal(EngineState.Starting, states.FirstOrDefault());
        Assert.Contains(engine.CurrentStatus.State, new[] { EngineState.WarmGpu, EngineState.WarmCpu });
        Assert.Contains(engine.CurrentStatus.State, states);
    }

    [RuntimeFact]
    public async Task CpuOnly_IdleTimeout_ReclaimsServerProcess()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        config.Llm.IdleTimeoutSeconds = 1;
        await using var engine = new LlamaServerManager(config) { MonitorInterval = TimeSpan.FromMilliseconds(250) };

        await TranslateAsync(engine, new TranslationRequest("Hello", Language.English, Language.Chinese));
        int pid = engine.Server!.ProcessId;

        var deadline = Stopwatch.StartNew();
        while (engine.CurrentStatus.State != EngineState.Stopped && deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(100);
        }

        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
        Assert.Null(engine.Server);
        AssertProcessExited(pid);

        // 回收后的下一次请求应重新拉起进程并照常翻译。
        string result = await TranslateAsync(engine, new TranslationRequest("Good morning", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(result), $"回收后重启的翻译应含中文，实际：{result}");
    }

    [RuntimeFact]
    public async Task MissingServerFile_ThrowsFileNotFound_AndRecordsLastError()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        config.Llm.ServerPath = Path.Combine(Path.GetTempPath(), "velotrans-missing", "llama-server.exe");
        config.Llm.ModelPath = ModelPath;
        await using var engine = new LlamaServerManager(config);

        FileNotFoundException ex = await Assert.ThrowsAsync<FileNotFoundException>(
            () => CollectAsync(engine, new TranslationRequest("Hello", Language.English, Language.Chinese)));

        Assert.Contains("llama-server.exe", ex.Message);
        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
        Assert.False(string.IsNullOrEmpty(engine.CurrentStatus.LastError));
        Assert.Null(engine.Server);
    }

    [RuntimeFact]
    public async Task MissingModelFile_ThrowsFileNotFound_AndRecordsLastError()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        config.Llm.ModelPath = Path.Combine(Path.GetTempPath(), "velotrans-missing", "model.gguf");
        await using var engine = new LlamaServerManager(config);

        FileNotFoundException ex = await Assert.ThrowsAsync<FileNotFoundException>(
            () => CollectAsync(engine, new TranslationRequest("Hello", Language.English, Language.Chinese)));

        Assert.Contains("model.gguf", ex.Message);
        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
        Assert.False(string.IsNullOrEmpty(engine.CurrentStatus.LastError));
    }

    [RuntimeFact]
    public async Task ServerExitsBeforeReady_ThrowsStartupExceptionWithLogTail_AndLeavesNoProcess()
    {
        // 用真实的 llama-server.exe 配合损坏的空模型文件：启动后立即失败退出（非 0 退出码），不会挂起等待标准输入。
        string badModel = Path.Combine(Path.GetTempPath(), $"velotrans-bad-model-{Guid.NewGuid():N}.gguf");
        await File.WriteAllTextAsync(badModel, "invalid-gguf");
        try
        {
            AppConfig config = CreateConfig();
            config.Llm.DeviceMode = DeviceMode.CpuOnly;
            config.Llm.ModelPath = badModel;
            await using var engine = new LlamaServerManager(config);

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(
                () => CollectAsync(engine, new TranslationRequest("Hello", Language.English, Language.Chinese)));

            Assert.IsNotType<OperationCanceledException>(ex);
            Assert.Contains("退出", ex.Message);
            Assert.Contains("exit=", ex.Message);
            Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);
            Assert.False(string.IsNullOrEmpty(engine.CurrentStatus.LastError));
            Assert.Null(engine.Server);
        }
        finally
        {
            try { File.Delete(badModel); } catch { }
        }
    }

    [RuntimeFact]
    public async Task CancelMidStream_StopsEnumerationAndKeepsServerWarm()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.CpuOnly;
        await using var engine = new LlamaServerManager(config);
        using var cts = new CancellationTokenSource();
        int seen = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (string _ in engine.TranslateStreamAsync(new TranslationRequest("Hello, world! This is a longer sentence.", Language.English, Language.Chinese), cts.Token))
            {
                if (++seen == 1)
                {
                    cts.Cancel();
                }
            }
        });

        Assert.Equal(1, seen);
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);
        Assert.NotNull(engine.Server);

        // 取消后引擎仍可用。
        string result = await TranslateAsync(engine, new TranslationRequest("Thank you", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(result), result);
    }

    [RuntimeFact]
    public async Task Auto_GpuUnavailableByMock_FallsBackToCpu()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.Auto;
        await using var engine = new LlamaServerManager(config, new FixedGpuMonitor(new GpuStatus(false, 0, 0, 0, "Mock", "mock: no GPU")));

        string result = await TranslateAsync(engine, new TranslationRequest("Hello, world!", Language.English, Language.Chinese));

        Assert.True(Chinese.IsMatch(result), result);
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);
        Assert.Equal(ExecutionBackend.Cpu, engine.Server!.Backend);
    }

    [RuntimeFact]
    public async Task SetDeviceMode_SwitchesRunningBackendWithoutKillingActiveRequest()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.Auto;
        await using var engine = new LlamaServerManager(config, new FixedGpuMonitor(new GpuStatus(true, 8192, 12288, 0, "Mock")));

        await TranslateAsync(engine, new TranslationRequest("Hello, world!", Language.English, Language.Chinese));
        Assert.Equal(ExecutionBackend.Gpu, engine.Server!.Backend);
        Assert.Equal(EngineState.WarmGpu, engine.CurrentStatus.State);

        // 切到强制 CPU：当前空闲，立即停掉 GPU 进程，下次请求以 CPU 拉起。
        await engine.SetDeviceModeAsync(DeviceMode.CpuOnly);

        Assert.Equal(DeviceMode.CpuOnly, config.Llm.DeviceMode);
        Assert.Equal(EngineState.Stopped, engine.CurrentStatus.State);

        string result = await TranslateAsync(engine, new TranslationRequest("Goodbye", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(result), result);
        Assert.Equal(ExecutionBackend.Cpu, engine.Server!.Backend);
        Assert.Equal(EngineState.WarmCpu, engine.CurrentStatus.State);
    }

    [RuntimeFact]
    public async Task Auto_WarmGpu_ConsecutiveRequestsDoNotOscillateToCpu()
    {
        AppConfig config = CreateConfig();
        config.Llm.DeviceMode = DeviceMode.Auto;
        config.Llm.MinFreeVramMb = 2048;
        config.Llm.YieldVramThresholdMb = 1024;
        config.Llm.MaxGpuUtilPercent = 85;

        var monitor = new SequenceGpuMonitor(
            new GpuStatus(true, 3341, 8192, 3, "Mock"),   // 第 1 次冷启动探针 -> GPU
            new GpuStatus(true, 1750, 8192, 95, "Mock"),  // GPU 启动后实测显存占用（delta=1591）
            new GpuStatus(true, 1750, 8192, 95, "Mock"),  // 第 2 次请求：余额 < 2048 且利用率峰值 95% -> 仍保持 GPU
            new GpuStatus(true, 1700, 8192, 98, "Mock")); // 第 3 次请求：余额 < 2048 且利用率峰值 98% -> 仍保持 GPU

        await using var engine = new LlamaServerManager(config, monitor);

        string r1 = await TranslateAsync(engine, new TranslationRequest("Hello, world!", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(r1), r1);
        Assert.Equal(EngineState.WarmGpu, engine.CurrentStatus.State);
        int pid = engine.Server!.ProcessId;

        string r2 = await TranslateAsync(engine, new TranslationRequest("Good morning!", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(r2), r2);
        Assert.Equal(EngineState.WarmGpu, engine.CurrentStatus.State);
        Assert.Equal(ExecutionBackend.Gpu, engine.Server!.Backend);
        Assert.Equal(pid, engine.Server.ProcessId);

        string r3 = await TranslateAsync(engine, new TranslationRequest("See you later!", Language.English, Language.Chinese));
        Assert.True(Chinese.IsMatch(r3), r3);
        Assert.Equal(EngineState.WarmGpu, engine.CurrentStatus.State);
        Assert.Equal(ExecutionBackend.Gpu, engine.Server!.Backend);
        Assert.Equal(pid, engine.Server.ProcessId);
    }

    [RuntimeFact]
    public async Task DeviceBenchmarkService_RunsRealCpuAndVulkanBenchmark_ReturnsPositiveSpeeds()
    {
        VulkanDeviceInfo? gpu = await LlamaDeviceSelector.ProbeBestVulkanDeviceInfoAsync(ServerPath);
        Assert.NotNull(gpu);

        AppConfig config = CreateConfig();
        string tempDir = Path.Combine(Path.GetTempPath(), $"velotrans-real-bench-{Guid.NewGuid():N}");
        try
        {
            DeviceBenchmarkResult result = await DeviceBenchmarkService.RunAsync(config, gpu!, dataDir: tempDir);

            Assert.True(result.CpuTokensPerSec > 5, $"CPU tok/s 异常：{result.CpuTokensPerSec}");
            Assert.True(result.GpuTokensPerSec > 20, $"GPU tok/s 异常：{result.GpuTokensPerSec} ({result.Reason})");
            Assert.Equal(ExecutionBackend.Gpu, result.RecommendedBackend);
            Assert.NotNull(DeviceBenchmarkService.LoadValidCache(result.HardwareKey, tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------ 辅助

    private static AppConfig CreateConfig()
    {
        AppConfig config = AppConfig.CreateDefault();
        config.Llm.ServerPath = ServerPath;
        config.Llm.ModelPath = ModelPath;
        return config;
    }

    private static async Task<string> TranslateAsync(ILlmEngine engine, TranslationRequest request)
    {
        if (engine is LlamaServerManager manager && Environment.GetEnvironmentVariable("VELOTRANS_DEBUG") == "1")
        {
            try
            {
                return string.Concat(await CollectAsync(engine, request));
            }
            catch
            {
                foreach (string line in manager.RecentLogs)
                {
                    Console.WriteLine("[ls] " + line);
                }

                Console.WriteLine($"[ls] status={manager.CurrentStatus} server={manager.Server}");
                throw;
            }
        }

        return string.Concat(await CollectAsync(engine, request));
    }

    private static async Task<List<string>> CollectAsync(ILlmEngine engine, TranslationRequest request, CancellationToken ct = default)
    {
        var chunks = new List<string>();
        await foreach (string chunk in engine.TranslateStreamAsync(request, ct).WithCancellation(ct))
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    private static void AssertProcessAlive(int pid)
    {
        using Process process = Process.GetProcessById(pid);
        Assert.False(process.HasExited, $"pid={pid} 应仍在运行");
    }

    private static void AssertProcessExited(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            Assert.True(process.HasExited, $"pid={pid} 应已彻底退出");
        }
        catch (ArgumentException)
        {
            // 进程已不存在：通过
        }
    }

    private sealed class FixedGpuMonitor(GpuStatus status) : IGpuMonitor
    {
        public GpuStatus GetGpuStatus() => status;
    }

    private sealed class SequenceGpuMonitor(params GpuStatus[] statuses) : IGpuMonitor
    {
        private int _index;

        public GpuStatus GetGpuStatus()
        {
            int idx = Interlocked.Increment(ref _index) - 1;
            return statuses[Math.Min(idx, statuses.Length - 1)];
        }
    }

    /// <summary>runtime 资产（llama-server.exe 与模型）齐备时才真正执行，否则显示为跳过。</summary>
    private sealed class RuntimeFactAttribute : FactAttribute
    {
        public RuntimeFactAttribute()
        {
            if (!RuntimeAvailable)
            {
                Skip = "runtime/llama/llama-server.exe 或 runtime/models/llm/Hy-MT3-1.8B-Q4_K_M.gguf 不存在，跳过真实模型集成测试。";
            }
        }
    }
}

[CollectionDefinition("LlamaIntegration", DisableParallelization = true)]
public sealed class LlamaIntegrationCollection
{
}
