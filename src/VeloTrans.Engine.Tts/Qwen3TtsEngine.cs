using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;
using VeloTrans.Win32;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// Qwen3-TTS 0.6B CustomVoice 音色元数据。
/// </summary>
public sealed record Qwen3VoiceOption(string Id, string DisplayName, string RecommendedLanguage);

/// <summary>
/// 基于 <c>speech.cpp v0.21.0</c> 的离线 Qwen3-TTS 0.6B 流式语音合成引擎：
/// - 24 kHz 单声道 16-bit PCM 真流式输出，边合成边播；
/// - 懒启动子进程 + <see cref="JobObjectGuard"/>（KILL_ON_JOB_CLOSE，退出零残留）；
/// - 自动识别独显 <c>Vulkan*</c>（跳过慢速核显 <c>igpu</c>）与纯 <c>CPU</c>；
/// - 空闲超时回收与低显存自动礼让（空闲 0 MB 显存）。
/// </summary>
public sealed class Qwen3TtsEngine : ITtsEngine
{
    public const int OutputSampleRate = 24000;
    public const string DefaultChineseVoice = "serena";
    public const string DefaultEnglishVoice = "aiden";
    public const string DefaultJapaneseVoice = "ono_anna";

    internal const int GpuMaxSegmentChars = 220;
    internal const int CpuMaxSegmentChars = 220;
    internal static readonly TimeSpan CpuMinPrebufferDuration = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan CpuMaxPrebufferDuration = TimeSpan.FromSeconds(5);
    internal const double CpuImmediateStreamRtf = 1.05;

    private const int DefaultMaxSegmentChars = GpuMaxSegmentChars;
    private const int StreamReadBufferBytes = 4096;
    private const int HealthPollIntervalMs = 50;
    private const int StartupTimeoutSeconds = 30;
    private const int DevicesProbeTimeoutMs = 10000;
    private const int MaxStderrTailLines = 30;
    private const float AudibleThreshold = 0.004f;
    private const int AudiblePreRollSamples = OutputSampleRate * 15 / 1000; // 15 ms
    private const long MinGpuFreeVramMb = 1280;

    private static readonly TimeSpan BufferRefillThreshold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlaybackBufferDuration = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SegmentPause = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan DefaultIdleCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SegmentRequestTimeout = TimeSpan.FromSeconds(90);

    public static readonly IReadOnlyList<Qwen3VoiceOption> SupportedVoices =
    [
        new("serena", "Serena · 温柔女声（中文推荐）", "zh"),
        new("vivian", "Vivian · 明亮女声（中文）", "zh"),
        new("uncle_fu", "Uncle Fu · 沉稳男声（中文）", "zh"),
        new("dylan", "Dylan · 北京男声（中文）", "zh"),
        new("eric", "Eric · 四川男声（中文）", "zh"),
        new("aiden", "Aiden · 自然男声（英文推荐）", "en"),
        new("ryan", "Ryan · 清晰男声（英文）", "en"),
        new("ono_anna", "Ono Anna · 自然女声（日文推荐）", "ja"),
        new("sohee", "Sohee · 自然女声（多语）", "ko"),
    ];

    public static readonly IReadOnlySet<string> SupportedVoiceIds =
        new HashSet<string>(SupportedVoices.Select(v => v.Id), StringComparer.OrdinalIgnoreCase);

    private readonly AppConfig _config;
    private readonly IGpuMonitor _gpuMonitor;
    private readonly TimeSpan _idleCheckInterval;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private readonly CancellationTokenSource _idleCts = new();
    private readonly Queue<string> _logTail = new();
    private readonly object _logGate = new();

    private Process? _process;
    private JobObjectGuard? _job;
    private Uri? _baseUri;
    private string? _loadedServerPath;
    private string? _loadedModelPath;
    private string? _cachedDiscreteDevice;
    private string? _cachedDiscreteDeviceForExe;
    private bool _runningOnGpu;
    private int _activeRequests;
    private long _lastUsedTicks;
    private CancellationTokenSource? _currentSpeechCts;
    private AudioPlaybackSession? _playback;
    private Task? _idleLoop;
    private bool _disposed;

    public event Action<bool>? SpeakingChanged;

    public Qwen3TtsEngine(
        AppConfig config,
        TimeSpan? idleCheckInterval = null,
        IGpuMonitor? gpuMonitor = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _gpuMonitor = gpuMonitor ?? new NvmlDxgiGpuMonitor();
        _idleCheckInterval = idleCheckInterval ?? DefaultIdleCheckInterval;
        if (_idleCheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleCheckInterval), "空闲检查间隔必须为正。");
        }

        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public bool IsLoaded
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } && _baseUri is not null;
            }
        }
    }

    public bool IsRunningOnGpu
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } && _runningOnGpu;
            }
        }
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_gate)
            {
                return _currentSpeechCts is not null;
            }
        }
    }

    public static string GetDefaultVoice(Language language) => language switch
    {
        Language.English => DefaultEnglishVoice,
        Language.Japanese => DefaultJapaneseVoice,
        _ => DefaultChineseVoice,
    };

    public static string NormalizeVoice(string? voice, Language language)
    {
        string trimmed = voice?.Trim() ?? string.Empty;
        if (trimmed.Length > 0 && SupportedVoiceIds.Contains(trimmed))
        {
            return trimmed.ToLowerInvariant();
        }

        return GetDefaultVoice(language);
    }

    public string GetConfiguredVoice(Language language) => language switch
    {
        Language.English => NormalizeVoice(_config.Tts.EnglishVoice, Language.English),
        Language.Japanese => NormalizeVoice(_config.Tts.JapaneseVoice, Language.Japanese),
        _ => NormalizeVoice(_config.Tts.ChineseVoice, Language.Chinese),
    };

    /// <summary>检查 Qwen3-TTS 运行时与模型文件是否均存在。</summary>
    public bool IsAvailable()
    {
        try
        {
            string serverPath = PathResolver.ResolvePath(_config.Tts.QwenServerPath);
            string modelPath = PathResolver.ResolvePath(_config.Tts.QwenModelPath);
            return File.Exists(serverPath) && File.Exists(modelPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 解析 <c>speech.exe devices</c> 输出，返回首个独显设备名（如 <c>Vulkan0</c>），忽略核显（<c>igpu</c>）与 <c>cpu</c>。
    /// </summary>
    internal static string? ParseDiscreteVulkanDevice(string? devicesOutput)
    {
        if (string.IsNullOrWhiteSpace(devicesOutput))
        {
            return null;
        }

        foreach (string rawLine in devicesOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[1], "gpu", StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }

        return null;
    }

    /// <summary>构建 <c>POST /v1/audio/speech</c> 请求 JSON（省略 model 与 speed）。</summary>
    internal static string BuildRequestJson(string text, Language language, string voice)
    {
        string langCode = language switch
        {
            Language.English => "en",
            Language.Japanese => "ja",
            _ => "zh",
        };

        var payload = new
        {
            input = text,
            voice = NormalizeVoice(voice, language),
            language = langCode,
            response_format = "pcm",
            stream_format = "audio",
        };

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// 将待朗读文本切分为自然段：短/中文本保持单次流式请求，避免不必要停顿；超长文本按句边界分组。
    /// </summary>
    internal static IReadOnlyList<string> SplitIntoSegments(string? text, int maxChars = DefaultMaxSegmentChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string cleaned = StripControlChars(text).Trim();
        if (cleaned.Length == 0)
        {
            return [];
        }

        int limit = Math.Max(40, maxChars);
        if (cleaned.Length <= limit)
        {
            return [cleaned];
        }

        IReadOnlyList<string> sentences = SentenceSplitter.Split(cleaned);
        if (sentences.Count <= 1)
        {
            return sentences.Count == 1 ? [sentences[0]] : [cleaned];
        }

        List<string> segments = [];
        var current = new StringBuilder();
        foreach (string sentence in sentences)
        {
            string s = sentence.Trim();
            if (s.Length == 0)
            {
                continue;
            }

            if (current.Length > 0 && current.Length + s.Length + 1 > limit)
            {
                segments.Add(current.ToString());
                current.Clear();
            }

            if (current.Length > 0)
            {
                current.Append(' ');
            }

            current.Append(s);
        }

        if (current.Length > 0)
        {
            segments.Add(current.ToString());
        }

        return segments;
    }

    /// <summary>
    /// 根据实测 RTF 平滑计算 CPU 模式的目标起步预缓冲时长（1.5 s ~ 5.0 s）。
    /// </summary>
    internal static double ComputeCpuTargetPrebufferSeconds(double observedRtf)
    {
        if (!double.IsFinite(observedRtf) || observedRtf <= CpuImmediateStreamRtf)
        {
            return CpuMinPrebufferDuration.TotalSeconds;
        }

        return Math.Clamp(
            CpuMinPrebufferDuration.TotalSeconds + (observedRtf - 1.0) * 10.0,
            CpuMinPrebufferDuration.TotalSeconds,
            CpuMaxPrebufferDuration.TotalSeconds);
    }

    /// <summary>
    /// CPU 模式平滑自适应起播判定：
    /// - 至少攒够 1.5 s（吸收帧抖动），短句结束则立刻开播；
    /// - 实测 RTF ≤ 1.05 时直接边下边播，避免 1.5 s 采样波动误判触发长静默；
    /// - 更慢的 CPU 平滑抬升预缓冲（上限 5.0 s），绝不整段扣留 10–20 s 造成中途无声。
    /// </summary>
    internal static bool ShouldStartCpuStreaming(
        int bufferedSamples,
        int sampleRate,
        TimeSpan streamingElapsed,
        bool streamEnded)
    {
        if (bufferedSamples <= 0)
        {
            return false;
        }

        if (streamEnded)
        {
            return true;
        }

        if (sampleRate <= 0)
        {
            return false;
        }

        double bufferedSeconds = bufferedSamples / (double)sampleRate;
        if (bufferedSeconds < CpuMinPrebufferDuration.TotalSeconds)
        {
            return false;
        }

        double observedRtf = streamingElapsed.TotalSeconds / bufferedSeconds;
        double targetSeconds = ComputeCpuTargetPrebufferSeconds(observedRtf);
        return bufferedSeconds >= targetSeconds;
    }

    public Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
        => SpeakWithVoiceAsync(text, language, voiceOverride: null, cancellationToken);

    /// <summary>使用指定音色（如设置页试听）进行 24 kHz 流式朗读。</summary>
    public async Task SpeakWithVoiceAsync(
        string text,
        Language language,
        string? voiceOverride,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string cleaned = StripControlChars(text ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            await StopAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        Language resolved = MultilingualTtsEngine.ResolveUtteranceLanguage(cleaned, language);
        string voice = string.IsNullOrWhiteSpace(voiceOverride)
            ? GetConfiguredVoice(resolved)
            : NormalizeVoice(voiceOverride, resolved);

        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _idleCts.Token);
        var playback = new AudioPlaybackSession(
            BufferRefillThreshold,
            volumeProvider: ReadLiveVolume,
            bufferDuration: PlaybackBufferDuration);

        CancellationTokenSource? previousCts;
        AudioPlaybackSession? previousPlayback;
        lock (_gate)
        {
            previousCts = _currentSpeechCts;
            previousPlayback = _playback;
            _currentSpeechCts = sessionCts;
            _playback = playback;
        }

        bool startedRaising = previousCts is null;
        if (startedRaising)
        {
            SpeakingChanged?.Invoke(true);
        }

        try
        {
            if (previousCts is not null)
            {
                try
                {
                    await previousCts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (previousPlayback is not null)
            {
                await previousPlayback.DisposeAsync().ConfigureAwait(false);
            }

            // 在子进程冷启动 / HTTP 请求期间并行预热 WASAPI 音频设备
            try
            {
                playback.PreWarm(OutputSampleRate);
            }
            catch (TtsPlaybackException)
            {
                throw;
            }

            CancellationToken ct = sessionCts.Token;
            Interlocked.Increment(ref _activeRequests);
            try
            {
                Uri baseUri = await EnsureServerRunningAsync(ct).ConfigureAwait(false);
                Touch();

                bool onGpu = IsRunningOnGpu;
                int maxSegmentChars = onGpu ? GpuMaxSegmentChars : CpuMaxSegmentChars;
                IReadOnlyList<string> segments = SplitIntoSegments(cleaned, maxSegmentChars);

                bool sentFirstAudible = false;
                for (int segIdx = 0; segIdx < segments.Count; segIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (segIdx > 0)
                    {
                        // 仅在段与段之间（上一条 HTTP 响应已完全排空并关闭后）做缓冲节流，避免阻塞 TCP 写端触发超时。
                        await playback.WaitUntilBelowAsync(ct).ConfigureAwait(false);
                    }

                    string segment = segments[segIdx];
                    string json = BuildRequestJson(segment, resolved, voice);

                    using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    segCts.CancelAfter(SegmentRequestTimeout);
                    CancellationToken segCt = segCts.Token;

                    using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/v1/audio/speech"))
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.ConnectionClose = true;

                    using HttpResponseMessage resp = await _http
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, segCt)
                        .ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        string body = await resp.Content.ReadAsStringAsync(segCt).ConfigureAwait(false);
                        throw new InvalidOperationException($"speech.cpp 合成失败（HTTP {(int)resp.StatusCode}）：{body}");
                    }

                    await using Stream stream = await resp.Content.ReadAsStreamAsync(segCt).ConfigureAwait(false);
                    byte[] rawBuf = new byte[StreamReadBufferBytes];
                    float[] sampleBuf = new float[StreamReadBufferBytes / 2 + 1];
                    var preRoll = new Queue<float>(AudiblePreRollSamples + 16);
                    bool segmentStreamingLive = onGpu
                        || (segIdx > 0 && playback.CurrentBufferedDuration > TimeSpan.FromMilliseconds(500));
                    List<float>? cpuPending = segmentStreamingLive ? null : new List<float>(OutputSampleRate * 2);
                    Stopwatch? streamClock = null;
                    int carry = -1;

                    while (true)
                    {
                        int read = await stream.ReadAsync(rawBuf, segCt).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        streamClock ??= Stopwatch.StartNew();
                        Touch();
                        int sampleCount = DecodePcm16Le(rawBuf.AsSpan(0, read), ref carry, sampleBuf);
                        if (sampleCount == 0)
                        {
                            continue;
                        }

                        ReadOnlySpan<float> readySamples;
                        if (!sentFirstAudible && !segmentStreamingLive)
                        {
                            int audibleIdx = FindFirstAudibleIndex(sampleBuf.AsSpan(0, sampleCount), AudibleThreshold);
                            if (audibleIdx < 0)
                            {
                                for (int i = 0; i < sampleCount; i++)
                                {
                                    preRoll.Enqueue(sampleBuf[i]);
                                    if (preRoll.Count > AudiblePreRollSamples)
                                    {
                                        preRoll.Dequeue();
                                    }
                                }

                                continue;
                            }

                            int keepFromPreRoll = Math.Max(0, AudiblePreRollSamples - audibleIdx);
                            while (preRoll.Count > keepFromPreRoll)
                            {
                                preRoll.Dequeue();
                            }

                            int skip = Math.Max(0, audibleIdx - AudiblePreRollSamples);
                            int tailLen = sampleCount - skip;
                            float[] firstChunk = new float[preRoll.Count + tailLen];
                            preRoll.CopyTo(firstChunk, 0);
                            Array.Copy(sampleBuf, skip, firstChunk, preRoll.Count, tailLen);
                            preRoll.Clear();
                            readySamples = firstChunk;
                        }
                        else if (!sentFirstAudible)
                        {
                            int audibleIdx = FindFirstAudibleIndex(sampleBuf.AsSpan(0, sampleCount), AudibleThreshold);
                            if (audibleIdx < 0)
                            {
                                for (int i = 0; i < sampleCount; i++)
                                {
                                    preRoll.Enqueue(sampleBuf[i]);
                                    if (preRoll.Count > AudiblePreRollSamples)
                                    {
                                        preRoll.Dequeue();
                                    }
                                }

                                continue;
                            }

                            int keepFromPreRoll = Math.Max(0, AudiblePreRollSamples - audibleIdx);
                            while (preRoll.Count > keepFromPreRoll)
                            {
                                preRoll.Dequeue();
                            }

                            int skip = Math.Max(0, audibleIdx - AudiblePreRollSamples);
                            int tailLen = sampleCount - skip;
                            float[] firstChunk = new float[preRoll.Count + tailLen];
                            preRoll.CopyTo(firstChunk, 0);
                            Array.Copy(sampleBuf, skip, firstChunk, preRoll.Count, tailLen);
                            preRoll.Clear();

                            playback.AddRawStreamChunk(firstChunk, OutputSampleRate, isFirstAudibleChunk: true);
                            sentFirstAudible = true;
                            continue;
                        }
                        else
                        {
                            readySamples = sampleBuf.AsSpan(0, sampleCount);
                        }

                        if (!segmentStreamingLive && cpuPending is not null)
                        {
                            cpuPending.AddRange(readySamples);
                            if (ShouldStartCpuStreaming(cpuPending.Count, OutputSampleRate, streamClock?.Elapsed ?? TimeSpan.Zero, streamEnded: false))
                            {
                                playback.AddRawStreamChunk(
                                    CollectionsMarshal.AsSpan(cpuPending),
                                    OutputSampleRate,
                                    isFirstAudibleChunk: !sentFirstAudible);
                                sentFirstAudible = true;
                                segmentStreamingLive = true;
                                cpuPending.Clear();
                            }
                        }
                        else
                        {
                            playback.AddRawStreamChunk(readySamples, OutputSampleRate);
                        }
                    }

                    if (!sentFirstAudible && preRoll.Count > 0)
                    {
                        float[] fallback = preRoll.ToArray();
                        preRoll.Clear();
                        if (cpuPending is not null)
                        {
                            cpuPending.AddRange(fallback);
                        }
                        else
                        {
                            playback.AddRawStreamChunk(fallback, OutputSampleRate, isFirstAudibleChunk: true);
                            sentFirstAudible = true;
                        }
                    }

                    if (cpuPending is { Count: > 0 }
                        && ShouldStartCpuStreaming(cpuPending.Count, OutputSampleRate, streamClock?.Elapsed ?? TimeSpan.Zero, streamEnded: true))
                    {
                        playback.AddRawStreamChunk(
                            CollectionsMarshal.AsSpan(cpuPending),
                            OutputSampleRate,
                            isFirstAudibleChunk: !sentFirstAudible);
                        sentFirstAudible = true;
                        cpuPending.Clear();
                    }

                    if (sentFirstAudible && segIdx < segments.Count - 1)
                    {
                        playback.AddTrailingSilence(SegmentPause, OutputSampleRate);
                    }
                }

                if (sentFirstAudible)
                {
                    await playback.WaitUntilDrainedAsync(ct).ConfigureAwait(false);
                }

                Touch();
            }
            finally
            {
                Interlocked.Decrement(ref _activeRequests);
            }
        }
        catch (OperationCanceledException) when (sessionCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // 被新朗读或 StopAsync 正常打断。
        }
        finally
        {
            await playback.DisposeAsync().ConfigureAwait(false);
            bool raiseStopped = false;
            lock (_gate)
            {
                if (ReferenceEquals(_currentSpeechCts, sessionCts))
                {
                    _currentSpeechCts = null;
                    _playback = null;
                    raiseStopped = true;
                }
            }

            sessionCts.Dispose();
            if (raiseStopped)
            {
                SpeakingChanged?.Invoke(false);
            }
        }
    }

    /// <summary>纯合成 24 kHz PCM 波形（不播放），供集成测试验证。</summary>
    public async Task<TtsAudioClip> SynthesizeToSamplesAsync(
        string text,
        Language language,
        string? voiceOverride = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Language resolved = MultilingualTtsEngine.ResolveUtteranceLanguage(text, language);
        IReadOnlyList<string> segments = SplitIntoSegments(text);
        if (segments.Count == 0)
        {
            return new TtsAudioClip([], OutputSampleRate);
        }

        string voice = string.IsNullOrWhiteSpace(voiceOverride)
            ? GetConfiguredVoice(resolved)
            : NormalizeVoice(voiceOverride, resolved);

        Interlocked.Increment(ref _activeRequests);
        try
        {
            Uri baseUri = await EnsureServerRunningAsync(ct).ConfigureAwait(false);
            Touch();

            var allSamples = new List<float>();
            int pauseSamples = (int)Math.Round(SegmentPause.TotalSeconds * OutputSampleRate);

            for (int i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                segCts.CancelAfter(SegmentRequestTimeout);
                CancellationToken segCt = segCts.Token;

                string json = BuildRequestJson(segments[i], resolved, voice);
                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/v1/audio/speech"))
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                req.Headers.ConnectionClose = true;

                using HttpResponseMessage resp = await _http
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, segCt)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(segCt).ConfigureAwait(false);
                    throw new InvalidOperationException($"speech.cpp 合成失败（HTTP {(int)resp.StatusCode}）：{body}");
                }

                await using Stream stream = await resp.Content.ReadAsStreamAsync(segCt).ConfigureAwait(false);
                byte[] rawBuf = new byte[StreamReadBufferBytes];
                float[] sampleBuf = new float[StreamReadBufferBytes / 2 + 1];
                int carry = -1;

                while (true)
                {
                    int read = await stream.ReadAsync(rawBuf, segCt).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    int count = DecodePcm16Le(rawBuf.AsSpan(0, read), ref carry, sampleBuf);
                    for (int s = 0; s < count; s++)
                    {
                        allSamples.Add(sampleBuf[s]);
                    }
                }

                if (i < segments.Count - 1)
                {
                    for (int p = 0; p < pauseSamples; p++)
                    {
                        allSamples.Add(0f);
                    }
                }
            }

            Touch();
            return new TtsAudioClip([.. allSamples], OutputSampleRate);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        AudioPlaybackSession? playback;
        lock (_gate)
        {
            cts = _currentSpeechCts;
            playback = _playback;
            _currentSpeechCts = null;
            _playback = null;
        }

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (playback is not null)
        {
            await playback.DisposeAsync().ConfigureAwait(false);
        }

        if (cts is not null)
        {
            SpeakingChanged?.Invoke(false);
        }
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        await _processLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            KillServerLocked();
        }
        finally
        {
            _processLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await _idleCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        await StopAsync().ConfigureAwait(false);

        Task? loop;
        lock (_gate)
        {
            loop = _idleLoop;
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await _processLock.WaitAsync().ConfigureAwait(false);
        try
        {
            KillServerLocked();
        }
        finally
        {
            _processLock.Release();
        }

        _processLock.Dispose();
        _idleCts.Dispose();
        _http.Dispose();
    }

    // ------------------------------------------------------------------ 进程生命周期

    private async Task<Uri> EnsureServerRunningAsync(CancellationToken ct)
    {
        await _processLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string serverPath = PathResolver.ResolvePath(_config.Tts.QwenServerPath);
            string modelPath = PathResolver.ResolvePath(_config.Tts.QwenModelPath);
            if (!File.Exists(serverPath))
            {
                throw new FileNotFoundException($"未找到 speech.cpp 服务端：{serverPath}", serverPath);
            }

            if (!File.Exists(modelPath))
            {
                throw new FileNotFoundException($"未找到 Qwen3-TTS 模型：{modelPath}", modelPath);
            }

            bool alive = _process is { HasExited: false } && _baseUri is not null;
            bool pathsMatch = string.Equals(_loadedServerPath, serverPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase);
            bool needRestartForCpuOnly = _runningOnGpu && _config.Llm.DeviceMode == DeviceMode.CpuOnly;

            if (alive && pathsMatch && !needRestartForCpuOnly)
            {
                return _baseUri!;
            }

            KillServerLocked();

            string deviceArg = await SelectDeviceArgAsync(serverPath, ct).ConfigureAwait(false);
            bool onGpu = deviceArg.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase);
            int port = AllocateFreeLoopbackPort();
            var baseUri = new Uri($"http://127.0.0.1:{port}");

            var psi = new ProcessStartInfo
            {
                FileName = serverPath,
                Arguments = $"serve \"{modelPath}\" --device {deviceArg} --no-warmup --host 127.0.0.1 --port {port}",
                WorkingDirectory = Path.GetDirectoryName(serverPath) ?? AppContext.BaseDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            PrependAppBaseToPath(psi);
            if (onGpu)
            {
                psi.Environment["GGML_VK_DISABLE_HOST_VISIBLE_VIDMEM"] = "1";
            }

            ClearLogTail();
            var job = new JobObjectGuard();
            Process? proc = null;
            try
            {
                proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 speech.exe 子进程。");
                job.Attach(proc);
                proc.OutputDataReceived += (_, e) => AppendLogTail(e.Data);
                proc.ErrorDataReceived += (_, e) => AppendLogTail(e.Data);
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                await WaitForHealthAsync(proc, baseUri, ct).ConfigureAwait(false);

                lock (_gate)
                {
                    _process = proc;
                    _job = job;
                    _baseUri = baseUri;
                    _loadedServerPath = serverPath;
                    _loadedModelPath = modelPath;
                    _runningOnGpu = onGpu;
                    _lastUsedTicks = Stopwatch.GetTimestamp();
                    _idleLoop ??= Task.Run(IdleLoopAsync);
                }

                Trace.WriteLine($"[VeloTrans] Qwen3-TTS 已启动：{deviceArg} @ {baseUri}");
                return baseUri;
            }
            catch
            {
                if (proc is not null)
                {
                    TryKillProcess(proc);
                    proc.Dispose();
                }

                job.Dispose();
                throw;
            }
        }
        finally
        {
            _processLock.Release();
        }
    }

    private async Task WaitForHealthAsync(Process proc, Uri baseUri, CancellationToken ct)
    {
        var healthUri = new Uri(baseUri, "/health");
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < StartupTimeoutSeconds)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                string tail = GetLogTail();
                throw new InvalidOperationException(
                    $"speech.exe 提前退出（exit={proc.ExitCode}）{(tail.Length > 0 ? $": {tail}" : string.Empty)}");
            }

            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(1));
                using HttpResponseMessage resp = await _http.GetAsync(healthUri, reqCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }

            await Task.Delay(HealthPollIntervalMs, ct).ConfigureAwait(false);
        }

        string errTail = GetLogTail();
        throw new TimeoutException(
            $"speech.exe 在 {StartupTimeoutSeconds} 秒内未就绪{(errTail.Length > 0 ? $": {errTail}" : string.Empty)}");
    }

    private async Task<string> SelectDeviceArgAsync(string serverPath, CancellationToken ct)
    {
        if (_config.Llm.DeviceMode == DeviceMode.CpuOnly)
        {
            return "CPU";
        }

        GpuStatus gpu;
        try
        {
            gpu = _gpuMonitor.GetGpuStatus();
        }
        catch
        {
            return "CPU";
        }

        long requiredFreeMb = Math.Max(MinGpuFreeVramMb, _config.Llm.YieldVramThresholdMb + 256);
        if (!gpu.IsAvailable || gpu.FreeVramMb < requiredFreeMb || gpu.UtilizationPercent >= _config.Llm.MaxGpuUtilPercent)
        {
            return "CPU";
        }

        string? discrete = await ProbeDiscreteVulkanDeviceAsync(serverPath, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(discrete) ? "CPU" : discrete;
    }

    private async Task<string?> ProbeDiscreteVulkanDeviceAsync(string serverPath, CancellationToken ct)
    {
        lock (_gate)
        {
            if (string.Equals(_cachedDiscreteDeviceForExe, serverPath, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedDiscreteDevice;
            }
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = serverPath,
                Arguments = "devices",
                WorkingDirectory = Path.GetDirectoryName(serverPath) ?? AppContext.BaseDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            PrependAppBaseToPath(psi);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(DevicesProbeTimeoutMs);
                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                string output = await stdoutTask.ConfigureAwait(false);
                _ = await stderrTask.ConfigureAwait(false);

                string? parsed = ParseDiscreteVulkanDevice(output);
                lock (_gate)
                {
                    _cachedDiscreteDeviceForExe = serverPath;
                    _cachedDiscreteDevice = parsed;
                }

                return parsed;
            }
            finally
            {
                TryKillProcess(proc);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task IdleLoopAsync()
    {
        CancellationToken ct = _idleCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_idleCheckInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (Volatile.Read(ref _activeRequests) > 0)
            {
                continue;
            }

            bool loaded;
            bool onGpu;
            long lastUsed;
            lock (_gate)
            {
                loaded = _process is { HasExited: false };
                onGpu = _runningOnGpu;
                lastUsed = _lastUsedTicks;
            }

            if (!loaded)
            {
                continue;
            }

            bool shouldUnload = false;
            int timeoutSeconds = _config.Tts.IdleTimeoutSeconds;
            if (timeoutSeconds > 0 && lastUsed != 0)
            {
                if (Stopwatch.GetElapsedTime(lastUsed).TotalSeconds >= timeoutSeconds)
                {
                    shouldUnload = true;
                }
            }

            if (!shouldUnload && onGpu)
            {
                try
                {
                    GpuStatus status = _gpuMonitor.GetGpuStatus();
                    if (status.IsAvailable && status.FreeVramMb < _config.Llm.YieldVramThresholdMb)
                    {
                        shouldUnload = true;
                        Trace.WriteLine($"[VeloTrans] Qwen3-TTS 显存不足（剩余 {status.FreeVramMb} MB），主动卸载礼让。");
                    }
                }
                catch
                {
                }
            }

            if (!shouldUnload)
            {
                continue;
            }

            if (await _processLock.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    if (Volatile.Read(ref _activeRequests) == 0)
                    {
                        KillServerLocked();
                    }
                }
                finally
                {
                    _processLock.Release();
                }
            }
        }
    }

    private void KillServerLocked()
    {
        Process? proc;
        JobObjectGuard? job;
        lock (_gate)
        {
            proc = _process;
            job = _job;
            _process = null;
            _job = null;
            _baseUri = null;
            _loadedServerPath = null;
            _loadedModelPath = null;
            _runningOnGpu = false;
        }

        if (proc is not null)
        {
            TryKillProcess(proc);
            proc.Dispose();
        }

        job?.Dispose();
    }

    // ------------------------------------------------------------------ 辅助

    private float ReadLiveVolume()
    {
        double vol = _config.Tts.Volume;
        return double.IsFinite(vol) ? (float)Math.Clamp(vol, 0.0, AudioPlaybackSession.MaxGain) : 1f;
    }

    private void Touch()
    {
        lock (_gate)
        {
            _lastUsedTicks = Stopwatch.GetTimestamp();
        }
    }

    private void ClearLogTail()
    {
        lock (_logGate)
        {
            _logTail.Clear();
        }
    }

    private void AppendLogTail(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_logGate)
        {
            _logTail.Enqueue(line.Trim());
            while (_logTail.Count > MaxStderrTailLines)
            {
                _logTail.Dequeue();
            }
        }
    }

    private string GetLogTail()
    {
        lock (_logGate)
        {
            return string.Join(" | ", _logTail);
        }
    }

    private static int DecodePcm16Le(ReadOnlySpan<byte> bytes, ref int carry, Span<float> dst)
    {
        int outIdx = 0;
        int i = 0;

        if (carry >= 0 && bytes.Length > 0)
        {
            short sample = (short)(carry | (bytes[0] << 8));
            dst[outIdx++] = sample / 32768f;
            carry = -1;
            i = 1;
        }

        while (i + 1 < bytes.Length)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i, 2));
            dst[outIdx++] = sample / 32768f;
            i += 2;
        }

        if (i < bytes.Length)
        {
            carry = bytes[i];
        }

        return outIdx;
    }

    private static int FindFirstAudibleIndex(ReadOnlySpan<float> samples, float threshold)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) > threshold)
            {
                return i;
            }
        }

        return -1;
    }

    private static string StripControlChars(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c is '\r' or '\n' or '\t' || !char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void PrependAppBaseToPath(ProcessStartInfo startInfo)
    {
        string baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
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

        if (!string.IsNullOrEmpty(existing))
        {
            int sep = existing.IndexOf(';');
            string first = Path.TrimEndingDirectorySeparator((sep >= 0 ? existing[..sep] : existing).Trim());
            if (string.Equals(first, baseDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        startInfo.Environment[pathKey] = string.IsNullOrEmpty(existing) ? baseDir : $"{baseDir};{existing}";
    }

    private static void TryKillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
        }
    }
}
