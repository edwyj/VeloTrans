using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Paths;
using VeloTrans.Win32;

namespace VeloTrans.Engine.Llm;

/// <summary>一次纯 CPU 与 Vulkan GPU 微基准测速结果（按硬件指纹持久化缓存）。</summary>
public sealed record DeviceBenchmarkResult(
    string HardwareKey,
    string CpuName,
    string GpuDeviceId,
    string GpuName,
    bool GpuIsDiscrete,
    double CpuTokensPerSec,
    double GpuTokensPerSec,
    double CpuStartupSeconds,
    double GpuStartupSeconds,
    ExecutionBackend RecommendedBackend,
    string Reason,
    DateTimeOffset MeasuredAtUtc);

/// <summary>
/// 轻量硬件推理测速与判定服务：
/// 解决无独显轻薄本上不同核显性能差异大（且 AMD 核显常报泛称无法靠名字区分）的问题，
/// 用现成的 <c>llama-server.exe</c> 做一次短时微基准测速并按硬件指纹缓存。
/// </summary>
public static class DeviceBenchmarkService
{
    public const string CacheFileName = "device-bench.json";
    public const double MinGpuAdvantageRatio = 1.20;
    public const double MaxGpuStartupPenaltySeconds = 8.0;

    private const int BenchContextSize = 512;
    private const int BenchMaxTokens = 24;
    private const int HealthPollIntervalMs = 30;
    private const int ProcessExitWaitMs = 4000;
    private const string BenchPrompt = "Translate to Simplified Chinese: Hello, world! This is a quick hardware speed test.";

    private static readonly TimeSpan SinglePassTimeout = TimeSpan.FromSeconds(25);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
    };

    /// <summary>生成硬件指纹键（CPU 型号 + GPU 名称 + 模型文件名）。</summary>
    public static string BuildHardwareKey(string cpuName, string gpuName, string modelFileName)
        => $"{cpuName.Trim()}|{gpuName.Trim()}|{modelFileName.Trim()}";

    /// <summary>读取当前机器的 CPU 型号名（失败时回退逻辑线程数标签）。</summary>
    public static string GetCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? value = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        catch
        {
        }

        return $"CPU-{Environment.ProcessorCount}T";
    }

    /// <summary>根据 CPU 与 GPU 实测速率及启动耗时给出推荐后端。</summary>
    public static (ExecutionBackend Backend, string Reason) Evaluate(
        double cpuTokensPerSec,
        double gpuTokensPerSec,
        double gpuStartupSeconds,
        string? gpuError = null)
    {
        if (!string.IsNullOrWhiteSpace(gpuError))
        {
            return (ExecutionBackend.Cpu, $"GPU 测速失败（{gpuError}），自动使用纯 CPU");
        }

        if (gpuTokensPerSec <= 0 || !double.IsFinite(gpuTokensPerSec))
        {
            return (ExecutionBackend.Cpu, "未测得有效 GPU 速率，自动使用纯 CPU");
        }

        if (cpuTokensPerSec <= 0 || !double.IsFinite(cpuTokensPerSec))
        {
            return (ExecutionBackend.Gpu, $"GPU 实测 {gpuTokensPerSec:F1} tok/s，自动使用 GPU");
        }

        if (gpuStartupSeconds > MaxGpuStartupPenaltySeconds)
        {
            return (
                ExecutionBackend.Cpu,
                $"GPU 启动耗时 {gpuStartupSeconds:F1}s 偏慢（> {MaxGpuStartupPenaltySeconds:F0}s），自动使用纯 CPU");
        }

        double threshold = cpuTokensPerSec * MinGpuAdvantageRatio;
        if (gpuTokensPerSec >= threshold)
        {
            double ratio = gpuTokensPerSec / cpuTokensPerSec;
            return (
                ExecutionBackend.Gpu,
                $"GPU {gpuTokensPerSec:F1} tok/s 为 CPU（{cpuTokensPerSec:F1} tok/s）的 {ratio:F2}×，自动使用 GPU");
        }

        return (
            ExecutionBackend.Cpu,
            $"GPU {gpuTokensPerSec:F1} tok/s 未明显快于 CPU（{cpuTokensPerSec:F1} tok/s），自动使用纯 CPU");
    }

    /// <summary>从 <c>/v1/chat/completions</c> 非流式 JSON 中解析生成速率（tok/s）。</summary>
    public static double TryParseTokensPerSecond(string completionJson, double elapsedSeconds)
    {
        if (string.IsNullOrWhiteSpace(completionJson))
        {
            return 0;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(completionJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            if (root.TryGetProperty("timings", out JsonElement timings)
                && timings.ValueKind == JsonValueKind.Object
                && timings.TryGetProperty("predicted_per_second", out JsonElement ppsEl)
                && ppsEl.TryGetDouble(out double pps)
                && double.IsFinite(pps)
                && pps > 0)
            {
                return pps;
            }

            if (elapsedSeconds > 0
                && root.TryGetProperty("usage", out JsonElement usage)
                && usage.ValueKind == JsonValueKind.Object
                && usage.TryGetProperty("completion_tokens", out JsonElement compEl)
                && compEl.TryGetDouble(out double tokens)
                && double.IsFinite(tokens)
                && tokens > 0)
            {
                return tokens / elapsedSeconds;
            }
        }
        catch (JsonException)
        {
        }

        return 0;
    }

    /// <summary>读取本地测速缓存（不存在或损坏返回 null）。</summary>
    public static DeviceBenchmarkResult? LoadCache(string? dataDir = null)
    {
        try
        {
            string path = GetCachePath(dataDir);
            if (!File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DeviceBenchmarkResult>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 读取设备测速缓存失败（忽略）：{ex.Message}");
            return null;
        }
    }

    /// <summary>读取与当前硬件指纹匹配的缓存；不匹配返回 null。</summary>
    public static DeviceBenchmarkResult? LoadValidCache(string expectedHardwareKey, string? dataDir = null)
    {
        DeviceBenchmarkResult? cached = LoadCache(dataDir);
        if (cached is null)
        {
            return null;
        }

        return string.Equals(cached.HardwareKey, expectedHardwareKey, StringComparison.OrdinalIgnoreCase)
            ? cached
            : null;
    }

    /// <summary>原子保存测速结果到本地缓存。</summary>
    public static void SaveCache(DeviceBenchmarkResult result, string? dataDir = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        try
        {
            string path = GetCachePath(dataDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tempPath = path + ".tmp";
            string json = JsonSerializer.Serialize(result, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 写入设备测速缓存失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>删除测速缓存文件。</summary>
    public static void ClearCache(string? dataDir = null)
    {
        try
        {
            string path = GetCachePath(dataDir);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 清理设备测速缓存失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>
    /// 串行运行纯 CPU 与指定 Vulkan 设备的微基准测速，并将结果写入缓存。
    /// </summary>
    public static async Task<DeviceBenchmarkResult> RunAsync(
        AppConfig config,
        VulkanDeviceInfo gpuDevice,
        CancellationToken ct = default,
        string? dataDir = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(gpuDevice);

        string serverPath = PathResolver.ResolvePath(config.Llm.ServerPath);
        if (!File.Exists(serverPath))
        {
            throw new FileNotFoundException($"找不到 llama-server.exe：{serverPath}", serverPath);
        }

        string modelPath = PathResolver.ResolvePath(config.Llm.ModelPath);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException($"找不到模型文件：{modelPath}", modelPath);
        }

        using var httpClient = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        (double cpuTok, double cpuStartup, string? cpuErr) = await RunSinglePassAsync(
            httpClient, serverPath, modelPath, config.Llm, gpuDeviceId: null, ct).ConfigureAwait(false);
        if (cpuErr is not null)
        {
            Trace.WriteLine($"[VeloTrans] CPU 基准测速警告：{cpuErr}");
        }

        (double gpuTok, double gpuStartup, string? gpuErr) = await RunSinglePassAsync(
            httpClient, serverPath, modelPath, config.Llm, gpuDevice.DeviceId, ct).ConfigureAwait(false);

        (ExecutionBackend recommended, string reason) = Evaluate(cpuTok, gpuTok, gpuStartup, gpuErr);
        string cpuName = GetCpuName();
        string modelFileName = Path.GetFileName(modelPath);
        string hardwareKey = BuildHardwareKey(cpuName, gpuDevice.Name, modelFileName);

        var result = new DeviceBenchmarkResult(
            hardwareKey,
            cpuName,
            gpuDevice.DeviceId,
            gpuDevice.Name,
            gpuDevice.IsDiscrete,
            cpuTok,
            gpuTok,
            cpuStartup,
            gpuStartup,
            recommended,
            reason,
            DateTimeOffset.UtcNow);

        SaveCache(result, dataDir);
        return result;
    }

    private static async Task<(double TokensPerSec, double StartupSeconds, string? Error)> RunSinglePassAsync(
        HttpClient httpClient,
        string serverPath,
        string modelPath,
        LlmConfig llm,
        string? gpuDeviceId,
        CancellationToken ct)
    {
        using var passCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        passCts.CancelAfter(SinglePassTimeout);

        Process? process = null;
        JobObjectGuard? job = null;
        try
        {
            int port = AllocatePort();
            var startInfo = new ProcessStartInfo
            {
                FileName = serverPath,
                WorkingDirectory = Path.GetDirectoryName(serverPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            LlamaProcessEnvironment.PrependAppBaseToPath(startInfo);

            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add(modelPath);
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(BenchContextSize.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-np");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("--no-webui");
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));

            if (gpuDeviceId is not null)
            {
                LlamaProcessEnvironment.ConfigureVulkanGpuEnvironment(startInfo);
                startInfo.ArgumentList.Add("-dev");
                startInfo.ArgumentList.Add(gpuDeviceId);
                startInfo.ArgumentList.Add("--n-gpu-layers");
                startInfo.ArgumentList.Add("99");
                startInfo.ArgumentList.Add("--no-warmup");
            }
            else
            {
                string threads = LlamaDecisionPolicy.ResolveCpuThreads(llm).ToString(CultureInfo.InvariantCulture);
                startInfo.ArgumentList.Add("-dev");
                startInfo.ArgumentList.Add("none");
                startInfo.ArgumentList.Add("-t");
                startInfo.ArgumentList.Add(threads);
                startInfo.ArgumentList.Add("-tb");
                startInfo.ArgumentList.Add(threads);
            }

            var startupWatch = Stopwatch.StartNew();
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start 返回 null。");
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            job = new JobObjectGuard();
            job.Attach(process);

            var baseUri = new Uri($"http://127.0.0.1:{port}/");
            var healthUri = new Uri(baseUri, "health");
            await WaitForHealthyAsync(httpClient, process, healthUri, passCts.Token).ConfigureAwait(false);
            double startupSeconds = startupWatch.Elapsed.TotalSeconds;

            string payload = JsonSerializer.Serialize(new
            {
                messages = new[] { new { role = "user", content = BenchPrompt } },
                stream = false,
                max_tokens = BenchMaxTokens,
                temperature = 0.0,
                cache_prompt = false,
            });

            var inferWatch = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "v1/chat/completions"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using HttpResponseMessage response = await httpClient.SendAsync(request, passCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (0, startupSeconds, $"HTTP {(int)response.StatusCode}");
            }

            string body = await response.Content.ReadAsStringAsync(passCts.Token).ConfigureAwait(false);
            double elapsedSeconds = inferWatch.Elapsed.TotalSeconds;
            double tokPerSec = TryParseTokensPerSecond(body, elapsedSeconds);
            return tokPerSec > 0
                ? (tokPerSec, startupSeconds, null)
                : (0, startupSeconds, "响应缺少速率信息");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (0, SinglePassTimeout.TotalSeconds, $"测速超时（>{SinglePassTimeout.TotalSeconds:0}s）");
        }
        catch (Exception ex)
        {
            return (0, 0, ex.Message);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(ProcessExitWaitMs));
                    await process.WaitForExitAsync(budget.Token).ConfigureAwait(false);
                }
                catch
                {
                }
                finally
                {
                    job?.Dispose();
                    process.Dispose();
                }
            }
            else
            {
                job?.Dispose();
            }
        }
    }

    private static async Task WaitForHealthyAsync(HttpClient httpClient, Process process, Uri healthUri, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException($"llama-server 提前退出（exit={process.ExitCode}）");
            }

            try
            {
                using HttpResponseMessage response = await httpClient.GetAsync(healthUri, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or SocketException)
            {
            }

            await Task.Delay(HealthPollIntervalMs, ct).ConfigureAwait(false);
        }
    }

    private static string GetCachePath(string? dataDir)
        => Path.Combine(dataDir ?? PathResolver.GetDataDirectory(), CacheFileName);

    private static int AllocatePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
