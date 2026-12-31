using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;
using VeloTrans.Core.Prompts;
using VeloTrans.Win32;

namespace VeloTrans.Engine.Llm;

/// <summary>llama-server 启动失败（可执行文件无法运行、进程提前退出、健康检查超时）。</summary>
public sealed class LlamaStartupException : Exception
{
    public LlamaStartupException(string message) : base(message)
    {
    }

    public LlamaStartupException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// 受托管的 llama-server 子进程（只读句柄，便于上层与测试核对进程是否已退出）。
/// </summary>
/// <param name="ProcessId">子进程 PID。</param>
/// <param name="Port">子进程监听的 127.0.0.1 端口。</param>
/// <param name="Backend">实际运行的后端。</param>
public sealed record LlamaServerInfo(int ProcessId, int Port, ExecutionBackend Backend);

/// <summary>
/// 翻译引擎：按需拉起 <c>llama-server.exe</c> 子进程（绑定 JobObject），GPU / CPU 自动决策与降级，
/// 空闲回收与主动显存礼让。主进程内不初始化任何 GPU 上下文。
/// </summary>
public sealed class LlamaServerManager : ILlmEngine
{
    /// <summary>GPU 启动失败或首个 token 前失败后，暂不再尝试 GPU 的时间（避免每个请求都白等一次启动超时）。</summary>
    public static readonly TimeSpan GpuFailureBackoff = TimeSpan.FromMinutes(5);

    /// <summary>因显存不足主动礼让后，暂不切回 GPU 的默认冷却时间（避免刚释放又立即抢回）。</summary>
    public static readonly TimeSpan DefaultGpuYieldCooldown = TimeSpan.FromSeconds(60);

    private const int LogCapacity = 100;
    private const int StderrTailLines = 20;
    private const int HealthPollIntervalMs = 30;
    private const int ProcessExitWaitMs = 5000;
    private const int MaxRequestSeconds = 600;

    private readonly AppConfig _config;
    private readonly IGpuMonitor _gpuMonitor;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly LlamaSseClient _sseClient;

    /// <summary>只保护“确保热态进程就绪”和“启停切换”，不在持有期间等待流式推理结束。</summary>
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<string> _logs = new();

    private EngineState _state;
    private string? _activeProvider;
    private long? _freeVramMb;
    private string? _lastError;
    private volatile EngineStatusSnapshot _snapshot = EngineStatusSnapshot.Initial;

    private Session? _session;
    private int _activeRequests;
    private GpuStatus? _lastGpuStatus;

    /// <summary>最近一次尝试启动的后端，用于判断启动失败是否应降级 CPU。</summary>
    private ExecutionBackend? _lastStartBackend;
    private int _disposeCalled;
    private Task _disposeTask = Task.CompletedTask;

    // 以下时间戳均为 UTC Ticks；0 表示“尚未发生”。
    private long _lastActivityTicks;
    private long _lastGpuProbeTicks;
    private long _gpuSuspendedUntilTicks;
    private long _gpuYieldCooldownUntilTicks;
    private long _minResumeVramMb;
    private long _observedGpuVramFootprintMb = LlamaDecisionPolicy.DefaultEstimatedGpuVramMb;

    private volatile VulkanDeviceInfo? _detectedVulkanDevice;
    private volatile DeviceBenchmarkResult? _integratedGpuBenchResult;
    private CancellationTokenSource? _autoBenchmarkCts;
    private int _autoBenchmarkRunning;

    private CancellationTokenSource? _lifetimeCts;
    private Task _monitorTask = Task.CompletedTask;
    private bool _disposed;

    public LlamaServerManager(AppConfig config, IGpuMonitor? gpuMonitor = null, HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _gpuMonitor = gpuMonitor ?? new NvmlDxgiGpuMonitor();

        if (httpClient is null)
        {
            _httpClient = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, // 仅访问 127.0.0.1，绝不走系统代理
                ConnectTimeout = TimeSpan.FromSeconds(5),
            })
            {
                Timeout = Timeout.InfiniteTimeSpan, // 流式响应由 CancellationToken 控制，不用整体超时
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
        }

        _sseClient = new LlamaSseClient(_httpClient);

        // 后台预探测最佳 Vulkan 设备信息（独显直通，纯核显机后续按实测择优），避免首次翻译等待 --list-devices。
        if (_config.Llm.DeviceMode != DeviceMode.CpuOnly)
        {
            string serverPath = PathResolver.ResolvePath(_config.Llm.ServerPath);
            if (File.Exists(serverPath))
            {
                _ = Task.Run(async () =>
                {
                    VulkanDeviceInfo? info = await LlamaDeviceSelector.ProbeBestVulkanDeviceInfoAsync(serverPath).ConfigureAwait(false);
                    if (info is not null)
                    {
                        _detectedVulkanDevice = info;
                    }
                });
            }
        }
    }

    public LlamaServerManager(ConfigService configService, IGpuMonitor? gpuMonitor = null, HttpClient? httpClient = null)
        : this((configService ?? throw new ArgumentNullException(nameof(configService))).Config, gpuMonitor, httpClient)
    {
    }

    /// <summary>空闲回收 / 显存礼让的后台检查周期，默认 5 秒。</summary>
    public TimeSpan MonitorInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>等待 llama-server 通过 /health 的最长时间，默认 30 秒。</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>因显存低于礼让阈值而释放 GPU 后的冷却时间，默认 60 秒。</summary>
    public TimeSpan GpuYieldCooldown { get; init; } = DefaultGpuYieldCooldown;

    /// <summary>是否在纯核显机器上允许后台一次性静默测速择优，默认 true。</summary>
    public bool EnableIntegratedGpuAutoBenchmark { get; init; } = true;

    /// <summary>最近探测到的硬件 Vulkan 设备信息（未完成探测或无硬件设备时为 null）。</summary>
    public VulkanDeviceInfo? DetectedVulkanDevice => _detectedVulkanDevice;

    /// <summary>读取当前硬件对应的设备测速缓存（不存在或不匹配时返回 null）。</summary>
    public DeviceBenchmarkResult? GetCachedBenchmark(string? dataDir = null)
    {
        if (_integratedGpuBenchResult is { } memoryCached && dataDir is null)
        {
            return memoryCached;
        }

        if (_detectedVulkanDevice is { } dev)
        {
            string key = BuildCurrentHardwareKey(dev);
            return DeviceBenchmarkService.LoadValidCache(key, dataDir);
        }

        return DeviceBenchmarkService.LoadCache(dataDir);
    }

    /// <summary>
    /// 手动运行纯 CPU 与硬件 Vulkan GPU 的短时微基准测速并持久化结果（用于设置窗「检测最佳设备 / 重新测速」）。
    /// </summary>
    public async Task<DeviceBenchmarkResult> RunDeviceBenchmarkAsync(CancellationToken ct = default, string? dataDir = null)
    {
        ThrowIfDisposed();
        CancelAutoBenchmark();

        string serverPath = PathResolver.ResolvePath(_config.Llm.ServerPath);
        VulkanDeviceInfo? dev = _detectedVulkanDevice;
        if (dev is null && File.Exists(serverPath))
        {
            dev = await LlamaDeviceSelector.ProbeBestVulkanDeviceInfoAsync(serverPath, ct).ConfigureAwait(false);
            if (dev is not null)
            {
                _detectedVulkanDevice = dev;
            }
        }

        if (dev is null)
        {
            throw new InvalidOperationException("未检测到可用的硬件 GPU（Vulkan），当前自动使用纯 CPU 推理。");
        }

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_activeRequests > 0)
            {
                throw new InvalidOperationException("正在翻译中，请等待当前翻译完成后再测速。");
            }

            await StopCoreAsync().ConfigureAwait(false);
            DeviceBenchmarkResult result = await DeviceBenchmarkService
                .RunAsync(_config, dev, ct, dataDir)
                .ConfigureAwait(false);
            _integratedGpuBenchResult = result;
            _gpuYieldCooldownUntilTicks = 0;
            _minResumeVramMb = 0;
            AppendLog($"[VeloTrans] 硬件测速完成：{result.Reason}");
            return result;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public EngineStatusSnapshot CurrentStatus => _snapshot;

    public event EventHandler<EngineStatusSnapshot>? StatusChanged;

    /// <summary>当前子进程信息；未运行时为 null。</summary>
    public LlamaServerInfo? Server => _session is { } s ? new LlamaServerInfo(s.Process.Id, s.Port, s.Backend) : null;

    /// <summary>子进程 stdout/stderr 的最近 100 行日志（含引擎自身的调度记录）。</summary>
    public IReadOnlyList<string> RecentLogs => _logs.ToArray();

    /// <summary>
    /// 流式翻译。需要时拉起子进程；GPU 模式下若启动失败或在产出首个 token 前失败，自动降级 CPU 并重试一次。
    /// </summary>
    /// <exception cref="FileNotFoundException">llama-server.exe 或模型文件缺失。</exception>
    /// <exception cref="LlamaStartupException">子进程启动失败或健康检查超时。</exception>
    /// <exception cref="LlamaServerException">推理失败。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 被取消。</exception>
    public async IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        string prompt = PromptBuilder.BuildPrompt(request);
        int maxTokens = PromptBuilder.EstimateMaxTokens(request.SourceText);

        // 生命周期锁内：确保进程就绪 + 登记活跃请求，之后立刻放锁，推理期间不持锁。
        Session session;
        try
        {
            session = await EnsureWarmAsync(allowGpu: true, reserveRequest: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                    && ex is not FileNotFoundException
                                    && _lastStartBackend == ExecutionBackend.Gpu)
        {
            // GPU 模式启动失败（典型为 Vulkan 初始化 / 显存不足）：切 CPU 重启，当前请求照常执行。
            AppendLog($"[VeloTrans] GPU 启动失败，降级 CPU：{ex.Message}");
            try
            {
                session = await FallbackToCpuAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception cpuEx) when (cpuEx is not OperationCanceledException)
            {
                throw new AggregateException("GPU 启动失败且 CPU 降级启动也失败。", ex, cpuEx);
            }
        }

        try
        {
            await foreach (string chunk in RunRequestAsync(session, prompt, maxTokens, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        finally
        {
            await ReleaseRequestSlotAsync().ConfigureAwait(false);
        }
    }

    /// <summary>停止子进程并归还全部显存。推理进行中调用会中断该次推理。</summary>
    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _gpuYieldCooldownUntilTicks = 0;
            _minResumeVramMb = 0;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>切换设备策略；若当前热态后端与新策略不符，则停止子进程，下次请求按新策略重新拉起。</summary>
    public async Task SetDeviceModeAsync(DeviceMode mode, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _config.Llm.DeviceMode = mode;
            _gpuSuspendedUntilTicks = 0;
            _gpuYieldCooldownUntilTicks = 0;
            _minResumeVramMb = 0;

            if (_session is { IsAlive: true } session && _activeRequests == 0)
            {
                BackendDecision desired = DecideBackend(
                    allowGpu: true,
                    probeGpu: mode == DeviceMode.Auto && session.Backend == ExecutionBackend.Cpu,
                    currentBackend: session.Backend);
                if (desired.Backend != session.Backend)
                {
                    await StopCoreAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>停表、结束子进程并释放 JobObject。可重复调用，并发调用等待同一次释放完成。</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeCalled, 1) != 0)
        {
            return new ValueTask(_disposeTask);
        }

        _disposeTask = DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        CancelAutoBenchmark();
        Interlocked.Exchange(ref _lifetimeCts, null)?.Cancel();

        try
        {
            await _monitorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                _disposed = true;
                await StopCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        _lifecycleGate.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    // ------------------------------------------------------------------ 请求执行（不持生命周期锁）

    private async IAsyncEnumerable<string> RunRequestAsync(
        Session session,
        string prompt,
        int maxTokens,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // 兜底超时：防止调用方不取消时无限挂起。
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 注意：int 重载的单位是毫秒，必须显式用 TimeSpan表达“秒”。
        cap.CancelAfter(TimeSpan.FromSeconds(MaxRequestSeconds));

        if (session.Backend != ExecutionBackend.Gpu)
        {
            await foreach (string chunk in PumpAsync(session, prompt, maxTokens, onEmit: null, ct: cap.Token).ConfigureAwait(false))
            {
                yield return chunk;
            }

            yield break;
        }

        bool emitted = false;
        Exception? failure = null;

        await foreach (string chunk in CatchUntil(
                           PumpAsync(session, prompt, maxTokens, onEmit: () => emitted = true, ct: cap.Token),
                           canCapture: () => !emitted,
                           onError: ex => failure = ex,
                           ct: cap.Token).ConfigureAwait(false))
        {
            yield return chunk;
        }

        if (failure is null)
        {
            yield break; // 正常结束，或异常已原样抛出
        }

        // GPU 启动后推理在首个 token 前失败（典型为 Vulkan OOM）：降级 CPU 重启并重试一次。
        AppendLog($"[VeloTrans] GPU 推理失败，降级 CPU 重试：{failure.Message}");
        Session cpuSession = await FallbackToCpuAsync(cap.Token).ConfigureAwait(false);

        await foreach (string chunk in PumpAsync(cpuSession, prompt, maxTokens, onEmit: null, ct: cap.Token).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>把 SSE 增量逐个转出；统一把“取消期间抛出的任意异常”规范为 <see cref="OperationCanceledException"/>。</summary>
    private async IAsyncEnumerable<string> PumpAsync(
        Session session,
        string prompt,
        int maxTokens,
        Action? onEmit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        IAsyncEnumerable<string> source = _sseClient.StreamCompletionAsync(
            session.BaseUri, prompt, maxTokens, _config.Llm, ct);

        await using IAsyncEnumerator<string> enumerator = source.GetAsyncEnumerator(ct);
        while (true)
        {
            bool moved;
            try
            {
                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                // 流被中止时底层可能抛 IOException / ObjectDisposedException 等，这里统一成取消。
                throw new OperationCanceledException("翻译请求已取消。", ex, ct);
            }

            if (!moved)
            {
                yield break;
            }

            onEmit?.Invoke();
            yield return enumerator.Current;
        }
    }

    /// <summary>
    /// 当 <paramref name="canCapture"/> 为 true 时吞掉源流的异常并交给 <paramref name="onError"/>；
    /// 否则异常原样向上传播。
    /// </summary>
    private static async IAsyncEnumerable<string> CatchUntil(
        IAsyncEnumerable<string> source,
        Func<bool> canCapture,
        Action<Exception> onError,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using IAsyncEnumerator<string> enumerator = source.GetAsyncEnumerator(ct);
        while (true)
        {
            bool moved;
            try
            {
                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw; // 取消不是“失败”，不触发降级重试
            }
            catch (Exception ex) when (canCapture())
            {
                onError(ex);
                yield break;
            }

            if (!moved)
            {
                yield break;
            }

            yield return enumerator.Current;
        }
    }

    // ------------------------------------------------------------------ 生命周期（持生命周期锁）

    private async Task<Session> EnsureWarmAsync(bool allowGpu, bool reserveRequest, CancellationToken ct)
    {
        // 用户发起翻译时立刻抢占后台静默测速，绝不拖慢本次翻译。
        CancelAutoBenchmark();

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            Session? current = _session is { IsAlive: true } s ? s : null;
            BackendDecision decision = DecideBackend(allowGpu, probeGpu: true, currentBackend: current?.Backend);

            if (current is not null && current.Backend == decision.Backend)
            {
                if (current.Backend == ExecutionBackend.Gpu)
                {
                    _lastGpuProbeTicks = DateTime.UtcNow.Ticks;
                }

                if (reserveRequest)
                {
                    _activeRequests++;
                }

                return current;
            }

            if (current is { Backend: ExecutionBackend.Gpu }
                && decision.Backend == ExecutionBackend.Cpu
                && _config.Llm.DeviceMode == DeviceMode.Auto
                && _lastGpuStatus is { IsAvailable: true } lastGpu
                && lastGpu.FreeVramMb < _config.Llm.YieldVramThresholdMb)
            {
                RecordVramYield();
                AppendLog($"[VeloTrans] 剩余显存 {lastGpu.FreeVramMb} MB 低于礼让阈值 {_config.Llm.YieldVramThresholdMb} MB，归还显存（恢复门槛 {_minResumeVramMb} MB）");
            }

            long? freeVramBeforeGpuStart = decision.Backend == ExecutionBackend.Gpu && _lastGpuStatus is { IsAvailable: true } preGpu
                ? preGpu.FreeVramMb
                : null;

            await StopCoreAsync().ConfigureAwait(false);
            Session session = await StartCoreAsync(decision, ct).ConfigureAwait(false);
            _session = session;
            _lastActivityTicks = DateTime.UtcNow.Ticks;
            _lastGpuProbeTicks = _lastActivityTicks;

            if (session.Backend == ExecutionBackend.Gpu)
            {
                _gpuYieldCooldownUntilTicks = 0;
                _minResumeVramMb = 0;
                ObserveGpuVramFootprint(freeVramBeforeGpuStart);
            }

            if (reserveRequest)
            {
                _activeRequests++;
            }

            SetState(
                session.Backend == ExecutionBackend.Gpu ? EngineState.WarmGpu : EngineState.WarmCpu,
                ProviderName(session.Backend),
                error: null);
            EnsureMonitorRunning();
            return session;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>GPU 失败后的降级：暂停 GPU 若干时间，重启为纯 CPU。活跃请求计数沿用调用方已登记的名额。</summary>
    private async Task<Session> FallbackToCpuAsync(CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            _gpuSuspendedUntilTicks = DateTime.UtcNow.Add(GpuFailureBackoff).Ticks;
            SetState(EngineState.Starting, null, _lastError);
            await StopCoreAsync(raiseState: false).ConfigureAwait(false);

            BackendDecision cpu = new(ExecutionBackend.Cpu, "GPU 推理失败后的降级");
            Session session = await StartCoreAsync(cpu, ct).ConfigureAwait(false);
            _session = session;
            _lastActivityTicks = DateTime.UtcNow.Ticks;
            SetState(EngineState.WarmCpu, ProviderName(ExecutionBackend.Cpu), error: null);
            return session;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task ReleaseRequestSlotAsync()
    {
        try
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _activeRequests = Math.Max(0, _activeRequests - 1);
                _lastActivityTicks = DateTime.UtcNow.Ticks;
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // 引擎已释放，无需再维护计数
        }
    }

    private BackendDecision DecideBackend(bool allowGpu, bool probeGpu, ExecutionBackend? currentBackend)
    {
        if (!allowGpu || _config.Llm.DeviceMode == DeviceMode.CpuOnly)
        {
            return new BackendDecision(ExecutionBackend.Cpu, _config.Llm.DeviceMode == DeviceMode.CpuOnly
                ? "DeviceMode=CpuOnly，强制纯 CPU"
                : "GPU 不可用");
        }

        if (currentBackend != ExecutionBackend.Gpu)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (nowTicks < _gpuSuspendedUntilTicks)
            {
                return new BackendDecision(ExecutionBackend.Cpu, $"GPU 近期失败，退避至 {new DateTime(_gpuSuspendedUntilTicks, DateTimeKind.Utc).ToLocalTime():HH:mm:ss}");
            }

            if (nowTicks < _gpuYieldCooldownUntilTicks)
            {
                return new BackendDecision(ExecutionBackend.Cpu, $"显存礼让冷却中，暂用 CPU 至 {new DateTime(_gpuYieldCooldownUntilTicks, DateTimeKind.Utc).ToLocalTime():HH:mm:ss}");
            }
        }

        // 纯核显机器：光靠设备名无法分辨强弱，先用纯 CPU 保底并在空闲时一次性静默实测择优。
        if (_config.Llm.DeviceMode == DeviceMode.Auto && _detectedVulkanDevice is { IsDiscrete: false } igpu)
        {
            DeviceBenchmarkResult? bench = GetMatchingIntegratedBenchmark(igpu);
            if (bench is null)
            {
                if (EnableIntegratedGpuAutoBenchmark)
                {
                    ScheduleIntegratedGpuAutoBenchmark(igpu);
                }

                return new BackendDecision(ExecutionBackend.Cpu, $"检测到核显（{igpu.Name}），先用纯 CPU 并在空闲时自动实测择优");
            }

            if (bench.RecommendedBackend == ExecutionBackend.Cpu)
            {
                return new BackendDecision(ExecutionBackend.Cpu, $"核显实测结论：{bench.Reason}");
            }
        }

        GpuStatus gpu = probeGpu ? _gpuMonitor.GetGpuStatus() : _lastGpuStatus ?? new GpuStatus(false, 0, 0, 0, "None", "未探测");
        BackendDecision decision = LlamaDecisionPolicy.DecideForTransition(_config.Llm, gpu, currentBackend, _minResumeVramMb);
        if (probeGpu)
        {
            _lastGpuStatus = gpu;
            _freeVramMb = gpu.IsAvailable ? gpu.FreeVramMb : null;
        }

        return decision;
    }

    private void ObserveGpuVramFootprint(long? freeVramBeforeGpuStart)
    {
        GpuStatus after = _gpuMonitor.GetGpuStatus();
        _lastGpuStatus = after;
        _freeVramMb = after.IsAvailable ? after.FreeVramMb : null;

        if (freeVramBeforeGpuStart is long before && after.IsAvailable)
        {
            long delta = before - after.FreeVramMb;
            if (delta >= 256)
            {
                _observedGpuVramFootprintMb = Math.Clamp(delta, 512, 8192);
                AppendLog($"[VeloTrans] 实测 GPU 显存占用约 {_observedGpuVramFootprintMb} MB（启动前 {before} MB → 启动后 {after.FreeVramMb} MB）");
            }
        }
    }

    private void RecordVramYield()
    {
        _minResumeVramMb = LlamaDecisionPolicy.ComputeResumeVramThresholdMb(_config.Llm, _observedGpuVramFootprintMb);
        _gpuYieldCooldownUntilTicks = GpuYieldCooldown > TimeSpan.Zero
            ? DateTime.UtcNow.Add(GpuYieldCooldown).Ticks
            : 0;
    }

    private async Task<Session> StartCoreAsync(BackendDecision decision, CancellationToken ct)
    {
        SetState(EngineState.Starting, null, _lastError);
        _lastStartBackend = decision.Backend;

        Session? session = null;
        try
        {
            LlmConfig llm = _config.Llm;
            string serverPath = PathResolver.ResolvePath(llm.ServerPath);
            if (!File.Exists(serverPath))
            {
                throw new FileNotFoundException($"找不到 llama-server.exe：{serverPath}", serverPath);
            }

            string modelPath = PathResolver.ResolvePath(llm.ModelPath);
            if (!File.Exists(modelPath))
            {
                throw new FileNotFoundException($"找不到模型文件：{modelPath}", modelPath);
            }

            int port = AllocatePort();
            var startInfo = new ProcessStartInfo
            {
                FileName = serverPath,
                WorkingDirectory = Path.GetDirectoryName(serverPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            LlamaProcessEnvironment.PrependAppBaseToPath(startInfo);

            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add(modelPath);
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(llm.ContextSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-np");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("--no-webui");
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));

            string? selectedVulkanDevice = null;
            if (decision.Backend == ExecutionBackend.Gpu)
            {
                LlamaProcessEnvironment.ConfigureVulkanGpuEnvironment(startInfo);

                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    VulkanDeviceInfo? probed = await LlamaDeviceSelector.ProbeBestVulkanDeviceInfoAsync(serverPath, probeCts.Token).ConfigureAwait(false);
                    if (probed is not null)
                    {
                        _detectedVulkanDevice = probed;
                    }

                    selectedVulkanDevice = probed?.DeviceId;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    selectedVulkanDevice = null;
                }

                if (!string.IsNullOrEmpty(selectedVulkanDevice))
                {
                    startInfo.ArgumentList.Add("-dev");
                    startInfo.ArgumentList.Add(selectedVulkanDevice);
                }

                startInfo.ArgumentList.Add("--n-gpu-layers");
                startInfo.ArgumentList.Add("99");
                startInfo.ArgumentList.Add("--no-warmup");
            }
            else
            {
                string threads = LlamaDecisionPolicy.ResolveCpuThreads(llm).ToString(System.Globalization.CultureInfo.InvariantCulture);
                startInfo.ArgumentList.Add("-dev");
                startInfo.ArgumentList.Add("none"); // 纯 CPU 必须 -dev none，确保 0 显存占用
                startInfo.ArgumentList.Add("-t");
                startInfo.ArgumentList.Add(threads);
                startInfo.ArgumentList.Add("-tb");
                startInfo.ArgumentList.Add(threads);
            }

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                throw new LlamaStartupException("Process.Start 返回 false。");
            }

            session = new Session(process, port, decision.Backend);

            // 先接管日志，再绑定 JobObject（绑定失败则立即结束进程，绝不留孤儿进程）。
            process.OutputDataReceived += (_, e) => AppendLog(e.Data);
            process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var job = new JobObjectGuard();
            session.Job = job;
            try
            {
                job.Attach(process);
            }
            catch
            {
                session.Dispose();
                throw;
            }

            string devNote = selectedVulkanDevice is null ? string.Empty : $", dev={selectedVulkanDevice}";
            AppendLog($"[VeloTrans] 启动 {decision.Backend}（pid={process.Id}, port={port}{devNote}）：{decision.Reason}");
            await WaitForHealthyAsync(session, ct).ConfigureAwait(false);
            return session;
        }
        catch (OperationCanceledException)
        {
            session?.Dispose();
            SetState(EngineState.Stopped, null, _lastError);
            throw;
        }
        catch (Exception ex)
        {
            session?.Dispose();
            Fail($"llama-server 启动失败：{ex.Message}");
            throw;
        }
    }

    private async Task WaitForHealthyAsync(Session session, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StartupTimeout);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (session.HasExited)
            {
                int code = session.ExitCode;
                string tail = string.Join(Environment.NewLine, _logs.TakeLast(StderrTailLines));
                throw new LlamaStartupException(
                    $"llama-server 在就绪前退出（exit={code}，{ProviderName(session.Backend)}）。最近日志：" + Environment.NewLine + tail);
            }

            if (deadline.IsCancellationRequested)
            {
                throw new LlamaStartupException($"llama-server 在 {StartupTimeout.TotalSeconds:F0}s 内未通过 /health。最近日志：" + Environment.NewLine
                                                 + string.Join(Environment.NewLine, _logs.TakeLast(StderrTailLines)));
            }

            try
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(session.HealthUri, deadline.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or SocketException or OperationCanceledException)
            {
                // 尚未开始监听 / 连接被拒：继续轮询
            }

            try
            {
                await Task.Delay(HealthPollIntervalMs, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 触到截止时间，回到循环顶部统一抛超时
            }
        }
    }

    /// <summary>结束子进程并等待其彻底退出。调用方必须持有生命周期锁。</summary>
    private async Task StopCoreAsync(bool raiseState = true)
    {
        Session? session = _session;
        _session = null;
        if (session is null)
        {
            if (raiseState && _state != EngineState.Stopped)
            {
                SetState(EngineState.Stopped, null, _lastError);
            }

            return;
        }

        try
        {
            await session.TerminateAsync().ConfigureAwait(false);
            AppendLog($"[VeloTrans] 已停止 {ProviderName(session.Backend)} 子进程（pid={session.ProcessId}）");
        }
        finally
        {
            session.Dispose();
        }

        if (raiseState)
        {
            SetState(EngineState.Stopped, null, _lastError);
        }
    }

    private void Fail(string message)
    {
        AppendLog("[VeloTrans] " + message);
        SetState(EngineState.Stopped, null, message);
    }

    // ------------------------------------------------------------------ 空闲回收与显存礼让

    private void EnsureMonitorRunning()
    {
        if (!_monitorTask.IsCompleted)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _lifetimeCts = cts;
        _monitorTask = Task.Run(() => MonitorLoopAsync(cts.Token));
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(MonitorInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // 正在启动 / 切换时跳过本轮，不与生命周期操作争抢。
                if (!await _lifecycleGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    continue;
                }

                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (_session is not { } session)
        {
            return;
        }

        if (!session.IsAlive)
        {
            // 进程自行退出（崩溃 / 被外部结束）：清理状态，下次请求重新拉起。
            await StopCoreAsync().ConfigureAwait(false);
            return;
        }

        if (_activeRequests > 0)
        {
            return;
        }

        long now = DateTime.UtcNow.Ticks;

        int idleSeconds = _config.Llm.IdleTimeoutSeconds;
        if (idleSeconds > 0 && TimeSpan.FromTicks(now - _lastActivityTicks) >= TimeSpan.FromSeconds(idleSeconds))
        {
            AppendLog($"[VeloTrans] 空闲超过 {idleSeconds}s，回收 llama-server");
            await StopCoreAsync().ConfigureAwait(false);
            return;
        }

        if (session.Backend != ExecutionBackend.Gpu
            || TimeSpan.FromTicks(now - _lastGpuProbeTicks) < TimeSpan.FromSeconds(10))
        {
            return;
        }

        _lastGpuProbeTicks = now;
        GpuStatus gpu = _gpuMonitor.GetGpuStatus();
        _lastGpuStatus = gpu;
        _freeVramMb = gpu.IsAvailable ? gpu.FreeVramMb : null;
        if (gpu.IsAvailable && gpu.FreeVramMb < _config.Llm.YieldVramThresholdMb)
        {
            RecordVramYield();
            AppendLog($"[VeloTrans] 剩余显存 {gpu.FreeVramMb} MB 低于礼让阈值 {_config.Llm.YieldVramThresholdMb} MB，归还显存（恢复门槛 {_minResumeVramMb} MB）");
            await StopCoreAsync().ConfigureAwait(false);
            return;
        }

        SetState(EngineState.WarmGpu, ProviderName(ExecutionBackend.Gpu), _lastError); // 刷新 FreeVramMb
    }

    // ------------------------------------------------------------------ 状态与工具

    private void SetState(EngineState state, string? provider, string? error)
    {
        EngineStatusSnapshot snapshot;
        lock (_stateLock)
        {
            _state = state;
            _activeProvider = provider;
            _lastError = error;
            snapshot = new EngineStatusSnapshot(state, provider, _freeVramMb, error);
        }

        _snapshot = snapshot;

        var handlers = StatusChanged;
        if (handlers is null)
        {
            return;
        }

        try
        {
            handlers.Invoke(this, snapshot);
        }
        catch (Exception ex)
        {
            AppendLog($"[VeloTrans] StatusChanged 处理器抛出异常：{ex.Message}");
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(LlamaServerManager));
        }
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        _logs.Enqueue(line);
        while (_logs.Count > LogCapacity && _logs.TryDequeue(out _))
        {
        }
    }

    private string BuildCurrentHardwareKey(VulkanDeviceInfo dev)
    {
        string modelName = Path.GetFileName(PathResolver.ResolvePath(_config.Llm.ModelPath));
        return DeviceBenchmarkService.BuildHardwareKey(DeviceBenchmarkService.GetCpuName(), dev.Name, modelName);
    }

    private DeviceBenchmarkResult? GetMatchingIntegratedBenchmark(VulkanDeviceInfo igpu)
    {
        string key = BuildCurrentHardwareKey(igpu);
        if (_integratedGpuBenchResult is { } cached
            && string.Equals(cached.HardwareKey, key, StringComparison.OrdinalIgnoreCase))
        {
            return cached;
        }

        DeviceBenchmarkResult? loaded = DeviceBenchmarkService.LoadValidCache(key);
        if (loaded is not null)
        {
            _integratedGpuBenchResult = loaded;
        }

        return loaded;
    }

    private void CancelAutoBenchmark()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _autoBenchmarkCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    private void ScheduleIntegratedGpuAutoBenchmark(VulkanDeviceInfo igpu)
    {
        if (_disposed || Interlocked.CompareExchange(ref _autoBenchmarkRunning, 1, 0) != 0)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _autoBenchmarkCts, cts)?.Cancel();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
                if (_disposed || cts.IsCancellationRequested || _config.Llm.DeviceMode != DeviceMode.Auto)
                {
                    return;
                }

                // 仅在空闲时执行，不与用户翻译抢资源。
                if (!await _lifecycleGate.WaitAsync(0, cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    if (_disposed || _activeRequests > 0 || GetMatchingIntegratedBenchmark(igpu) is not null)
                    {
                        return;
                    }

                    AppendLog($"[VeloTrans] 后台静默实测核显与纯 CPU 推理速度（{igpu.Name}）…");
                    await StopCoreAsync().ConfigureAwait(false);
                    DeviceBenchmarkResult result = await DeviceBenchmarkService
                        .RunAsync(_config, igpu, cts.Token)
                        .ConfigureAwait(false);
                    _integratedGpuBenchResult = result;
                    AppendLog($"[VeloTrans] 核显自动测速完成：{result.Reason}");
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // 被用户翻译或退出抢占：下次空闲会重新触发。
            }
            catch (Exception ex)
            {
                AppendLog($"[VeloTrans] 核显自动测速跳过：{ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(Volatile.Read(ref _autoBenchmarkCts), cts))
                {
                    Interlocked.CompareExchange(ref _autoBenchmarkCts, null, cts);
                }

                cts.Dispose();
                Interlocked.Exchange(ref _autoBenchmarkRunning, 0);
            }
        });
    }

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

    private static string ProviderName(ExecutionBackend backend) => backend == ExecutionBackend.Gpu ? "GPU" : "CPU";

    /// <summary>一次 llama-server 运行会话：进程句柄、端口、后端与专属 JobObject。</summary>
    private sealed class Session : IDisposable
    {
        private JobObjectGuard? _job;
        private bool _terminated;

        public Session(Process process, int port, ExecutionBackend backend)
        {
            Process = process;
            Port = port;
            Backend = backend;
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            HealthUri = new Uri(BaseUri, "health");
        }

        public Process Process { get; }
        public int Port { get; }
        public ExecutionBackend Backend { get; }
        public Uri BaseUri { get; }
        public Uri HealthUri { get; }

        /// <summary>进程启动后立刻赋值的 JobObject 守卫（绑定失败时为 null）。</summary>
        public JobObjectGuard? Job { get => _job; set => _job = value; }

        public int ProcessId => SafeId();

        public bool IsAlive
        {
            get
            {
                try
                {
                    return !Process.HasExited;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    return false;
                }
            }
        }

        public bool HasExited => !IsAlive;

        /// <summary>进程已退出时的退出码；仍在运行或无法读取时为 -1。</summary>
        public int ExitCode
        {
            get
            {
                try
                {
                    return Process.HasExited ? Process.ExitCode : -1;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    return -1;
                }
            }
        }

        /// <summary>结束进程、等待彻底退出并释放 JobObject（重复调用安全）。</summary>
        public Task TerminateAsync() => TerminateCoreAsync();

        public void Dispose()
        {
            if (_terminated)
            {
                Process.Dispose();
                return;
            }

            TerminateCoreAsync().GetAwaiter().GetResult();
            Process.Dispose();
        }

        private async Task TerminateCoreAsync()
        {
            if (_terminated)
            {
                return;
            }

            _terminated = true;
            try
            {
                if (IsAlive)
                {
                    Process.Kill(entireProcessTree: true);
                }

                // 兜底：进程拒绝退出（或已失去句柄）时关闭 Job 句柄，由内核结束 Job 内全部进程。
                using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(ProcessExitWaitMs));
                await Process.WaitForExitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or OperationCanceledException)
            {
                // 已退出 / 句柄失效 / 等待超时：下面统一关闭 JobObject
            }
            finally
            {
                _job?.Dispose();
                _job = null;
            }
        }

        private int SafeId()
        {
            try
            {
                return Process.Id;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }

    // ------------------------------------------------------------------ 子进程会话
}

