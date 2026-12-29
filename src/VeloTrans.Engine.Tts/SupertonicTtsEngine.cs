using System.Collections;
using System.Diagnostics;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SherpaOnnx;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;

namespace VeloTrans.Engine.Tts;

/// <summary>一段合成的单声道 PCM 波形（32 位浮点，取值 -1 ~ 1）。</summary>
public sealed record TtsAudioClip(float[] Samples, int SampleRate);

/// <summary>音频播放失败（如无声卡、设备被占用）。</summary>
public sealed class TtsPlaybackException : Exception
{
    public TtsPlaybackException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Supertonic 3（sherpa-onnx 离线 TTS）引擎：纯 CPU，首次合成时懒加载，
/// 空闲超过 <see cref="TtsConfig.IdleTimeoutSeconds"/> 自动释放模型归还内存。
/// 朗读采用「逐句合成 → 管道 → 播放」流水线：第一句合成完即开始播放，不等整段合成完。
/// 每次加载与合成都读取传入 <see cref="AppConfig"/> 的当前值，因此设置窗修改后立即生效；
/// <see cref="TtsConfig.ModelDir"/> 变更后，下一次合成会先丢弃旧模型再加载新目录。
/// </summary>
public sealed class SupertonicTtsEngine : ITtsEngine
{
    /// <summary>固定 4 线程、CPU 提供方：绝不初始化 GPU。</summary>
    private const int NumThreads = 4;
    private const string Provider = "cpu";

    /// <summary>去噪步数：模型默认值，越小越快、越大越稳。</summary>
    private const int NumSteps = 5;

    /// <summary>管道里最多积压的句数（一句在播、一句已写入、一句在合成）。</summary>
    private const int PipelineCapacity = 3;

    /// <summary>播放缓冲里剩余不足该时长就读取下一句，保持衔接不断音。</summary>
    private static readonly TimeSpan BufferRefillThreshold = TimeSpan.FromMilliseconds(400);

    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(10);

    private static readonly string[] RequiredFiles =
    [
        "duration_predictor.int8.onnx",
        "text_encoder.int8.onnx",
        "vector_estimator.int8.onnx",
        "vocoder.int8.onnx",
        "tts.json",
        "unicode_indexer.bin",
        "voice.bin",
    ];

    private readonly AppConfig _config;
    private readonly TimeSpan _idleCheckInterval;

    // _gate 保护以下字段；_nativeSync 串行化对已加载模型的「合成 / 释放」，保证不会在合成途中释放模型。
    private readonly object _gate = new();
    private readonly object _nativeSync = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private OfflineTts? _tts;
    private string? _loadedModelDir;
    private CancellationTokenSource? _current;
    private PlaybackSession? _playback;
    private readonly CancellationTokenSource _idleCts = new();
    private Task? _idleLoop;
    private long _lastUsedTicks;
    private bool _disposed;

    /// <summary>朗读开始 / 结束（任意原因，包括被新的朗读打断）。可能在后台线程触发。</summary>
    public event Action<bool>? SpeakingChanged;

    public SupertonicTtsEngine(AppConfig config, TimeSpan? idleCheckInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _idleCheckInterval = idleCheckInterval ?? TimeSpan.FromSeconds(1);
        if (_idleCheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleCheckInterval), "空闲检查间隔必须为正。");
        }
    }

    /// <summary>模型当前是否已加载到内存。</summary>
    public bool IsLoaded
    {
        get
        {
            lock (_gate)
            {
                return _tts is not null;
            }
        }
    }

    /// <summary>当前朗读是否进行中。</summary>
    public bool IsSpeaking
    {
        get
        {
            lock (_gate)
            {
                return _current is not null;
            }
        }
    }

    // ------------------------------------------------------------------ 语种

    /// <summary>Supertonic 语言码。</summary>
    internal static string ToLangCode(Language language) => language switch
    {
        Language.Chinese => "zh",
        Language.English => "en",
        Language.Japanese => "ja",
        _ => "na",
    };

    /// <summary>
    /// 依次尝试的语言码：先按规范映射；若模型对该语言码不产出波形（sherpa-onnx 2.0.4 的 Supertonic
    /// 白名单里没有 "zh"），再退回模型自带的语种无关标签 "na"（由文本自行推断）。
    /// </summary>
    internal static IReadOnlyList<string> LangCandidates(Language language)
        => language == Language.Chinese ? ["zh", "na"] : [ToLangCode(language)];

    // ------------------------------------------------------------------ 纯合成

    /// <summary>
    /// 合成文本为 PCM 样本，不播放（供测试与无声卡场景）。
    /// <see cref="Language.Auto"/> 时先用本地规则检测语种。
    /// 原生合成不可抢占：取消后最多再等当前这次调用返回。
    /// </summary>
    public async Task<TtsAudioClip> SynthesizeToSamplesAsync(string text, Language language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ct.ThrowIfCancellationRequested();

        string content = text.Trim();
        if (content.Length == 0)
        {
            throw new ArgumentException("没有可合成的文本。", nameof(text));
        }

        Language resolved = language == Language.Auto ? LanguageDetector.Detect(content) : language;
        (OfflineTts Tts, object NativeSync) session = await GetOrCreateAsync(ct).ConfigureAwait(false);
        try
        {
            int speakerId = Math.Max(0, _config.Tts.SpeakerId);
            float speed = (float)Math.Clamp(_config.Tts.Speed, 0.1, 4.0);
            IReadOnlyList<string> candidates = LangCandidates(resolved);
            return await Task.Run(() => Generate(session.Tts, session.NativeSync, content, speakerId, speed, candidates), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Touch();
        }
    }

    /// <summary>逐个语言码尝试，取第一段非空波形；都为空则返回空波形（采样率仍有效）。</summary>
    private static TtsAudioClip Generate(
        OfflineTts tts, object nativeSync, string text, int speakerId, float speed, IReadOnlyList<string> langCodes)
    {
        lock (nativeSync)
        {
            foreach (string lang in langCodes)
            {
                var generation = new OfflineTtsGenerationConfig
                {
                    Sid = speakerId,
                    Speed = speed,
                    NumSteps = NumSteps,
                    SilenceScale = 1.0f,
                    Extra = new Hashtable { ["lang"] = lang },
                };

                OfflineTtsGeneratedAudio audio = tts.GenerateWithConfig(text, generation, callback: null);
                try
                {
                    if (audio is null || audio.NumSamples <= 0)
                    {
                        continue;
                    }

                    float[] samples = audio.Samples;
                    int sampleRate = audio.SampleRate > 0 ? audio.SampleRate : tts.SampleRate;
                    if (samples.Length == 0 || sampleRate <= 0)
                    {
                        continue;
                    }

                    return new TtsAudioClip(samples, sampleRate);
                }
                finally
                {
                    // 样本数组已由托管侧持有（属性返回拷贝），原生波形缓冲立即归还。
                    audio?.Dispose();
                }
            }

            return new TtsAudioClip([], Math.Max(1, tts.SampleRate));
        }
    }

    // ------------------------------------------------------------------ 朗读

    /// <summary>
    /// 逐句合成并流式播放；再次调用、<see cref="StopAsync"/> 或 <paramref name="cancellationToken"/> 取消都会立即打断。
    /// 被新的朗读或 <see cref="StopAsync"/> 打断时正常返回；被 <paramref name="cancellationToken"/> 取消时抛出
    /// <see cref="OperationCanceledException"/>。播放失败抛出 <see cref="TtsPlaybackException"/>。
    /// </summary>
    public async Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> sentences = SentenceSplitter.Split(text);

        // 1. 取消上一次朗读的合成，并摘下它的播放会话。
        CancellationTokenSource cts = new();
        PlaybackSession? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _current?.Cancel();
            previous = _playback;
            _playback = null;
            _current = cts;
        }

        CancellationTokenRegistration callerRegistration = cancellationToken.Register(
            static state =>
            {
                var (engine, target) = ((SupertonicTtsEngine, CancellationTokenSource))state!;
                engine.InterruptPlaybackOnly(target);
            },
            (this, cts));
        try
        {
            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            if (sentences.Count > 0)
            {
                RaiseSpeakingChanged(true);
                await RunPipelineAsync(sentences, language, cts).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 被新的朗读或 StopAsync 打断：正常返回。
        }
        finally
        {
            await callerRegistration.DisposeAsync().ConfigureAwait(false);
            await FinishAsync(cts).ConfigureAwait(false);
        }
    }

    /// <summary>流水线：生产者逐句合成写入有界管道，消费者收到第一句即开始播放。</summary>
    private async Task RunPipelineAsync(IReadOnlyList<string> sentences, Language language, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        Channel<TtsAudioClip> channel = Channel.CreateBounded<TtsAudioClip>(new BoundedChannelOptions(PipelineCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        PlaybackSession session = new(BufferRefillThreshold);
        bool abandoned;
        lock (_gate)
        {
            // 期间可能已被 StopAsync / 新朗读取消：放弃本次，交给对方清理。
            abandoned = !ReferenceEquals(_current, cts);
            if (!abandoned)
            {
                _playback = session;
            }
        }

        if (abandoned)
        {
            return;
        }

        Task producer = ProduceAsync(sentences, language, channel.Writer, ct);
        try
        {
            await foreach (TtsAudioClip clip in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (clip.Samples.Length == 0)
                {
                    continue;
                }

                session.EnsureDevice(clip.SampleRate);
                session.Add(clip);
                await session.WaitUntilBelowAsync(ct).ConfigureAwait(false);
            }

            await producer.ConfigureAwait(false); // 把合成异常传给调用方
            await session.WaitUntilDrainedAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // 播放失败或被打断：让生产者尽快停下，不再合成剩余句子。
            cts.Cancel();
            ObserveFault(producer);
            throw;
        }
    }

    private async Task ProduceAsync(
        IReadOnlyList<string> sentences,
        Language language,
        ChannelWriter<TtsAudioClip> writer,
        CancellationToken ct)
    {
        try
        {
            foreach (string sentence in sentences)
            {
                ct.ThrowIfCancellationRequested();
                TtsAudioClip clip = await SynthesizeToSamplesAsync(sentence, language, ct).ConfigureAwait(false);
                await writer.WriteAsync(clip, ct).ConfigureAwait(false);
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            throw;
        }
    }

    private static void ObserveFault(Task task)
        => _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    /// <summary>仅停止播放并取消合成（调用方的 cancellationToken 触发时用）。</summary>
    private void InterruptPlaybackOnly(CancellationTokenSource target)
    {
        PlaybackSession? playback;
        lock (_gate)
        {
            if (!ReferenceEquals(_current, target))
            {
                return;
            }

            _current.Cancel();
            playback = _playback;
            _playback = null;
        }

        if (playback is not null)
        {
            _ = playback.DisposeAsync().AsTask();
        }
    }

    /// <summary>朗读收尾：本次仍是当前朗读时清理状态、停止播放设备，并通知朗读结束。</summary>
    private async Task FinishAsync(CancellationTokenSource cts)
    {
        PlaybackSession? playback;
        bool stillSpeaking;
        lock (_gate)
        {
            stillSpeaking = !ReferenceEquals(_current, cts) && _current is not null;
            if (!stillSpeaking)
            {
                playback = _playback;
                _playback = null;
                _current = null;
                Touch();
            }
            else
            {
                playback = null;
            }
        }

        try
        {
            if (playback is not null)
            {
                await playback.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            cts.Dispose();
            if (!stillSpeaking)
            {
                RaiseSpeakingChanged(false);
            }
        }
    }

    private void RaiseSpeakingChanged(bool speaking)
    {
        var handlers = SpeakingChanged;
        if (handlers is null)
        {
            return;
        }

        try
        {
            handlers.Invoke(speaking);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] SpeakingChanged 处理器异常：{ex.Message}");
        }
    }

    /// <summary>毫秒级停止当前播放，并取消尚未合成的句子。</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? current;
        PlaybackSession? playback;
        lock (_gate)
        {
            current = _current;
            playback = _playback;
            _current = null;
            _playback = null;
            current?.Cancel();
        }

        try
        {
            if (playback is not null)
            {
                await playback.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (current is not null)
            {
                RaiseSpeakingChanged(false);
            }
        }
    }

    /// <summary>停止朗读并释放底层 ONNX 模型；之后再次合成会重新懒加载。</summary>
    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);

        OfflineTts? tts;
        lock (_gate)
        {
            tts = _tts;
            _tts = null;
            _loadedModelDir = null;
        }

        if (tts is not null)
        {
            await Task.Run(() => DisposeNative(tts), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _current?.Cancel();
            _idleCts.Cancel();
            loop = _idleLoop;
            _idleLoop = null;
            SpeakingChanged = null;
        }

        await StopAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] TTS 空闲回收循环异常（忽略）：{ex.Message}");
            }
        }

        OfflineTts? tts;
        lock (_gate)
        {
            tts = _tts;
            _tts = null;
            _loadedModelDir = null;
        }

        if (tts is not null)
        {
            await Task.Run(() => DisposeNative(tts)).ConfigureAwait(false);
        }

        _idleCts.Dispose();
    }

    // ------------------------------------------------------------------ 懒加载与空闲回收

    private void Touch() => Volatile.Write(ref _lastUsedTicks, Environment.TickCount64);

    /// <summary>
    /// 取已加载的模型；未加载、或配置里的模型目录已变更时重新创建。并发调用只加载一次。
    /// 返回模型与串行化它用的锁对象。
    /// </summary>
    private async Task<(OfflineTts Tts, object NativeSync)> GetOrCreateAsync(CancellationToken ct)
    {
        string modelDir = _config.Tts.ModelDir?.Trim() ?? string.Empty;
        if (modelDir.Length == 0)
        {
            throw new InvalidOperationException("未配置 TTS 模型目录（tts.ModelDir）。");
        }

        string resolved = PathResolver.ResolvePath(modelDir);
        string[] missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(resolved, f))).ToArray();
        if (missing.Length > 0)
        {
            // 原生库遇到缺失 / 损坏的模型文件会直接 exit(-1) 拉掉整个进程，必须在托管侧先拦住。
            throw new FileNotFoundException($"TTS 模型文件缺失：{string.Join("、", missing)}（目录：{resolved}）");
        }

        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            OfflineTts? stale = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_tts is not null && string.Equals(_loadedModelDir, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    return (_tts, _nativeSync);
                }

                stale = _tts;
                _tts = null;
                _loadedModelDir = null;
                _idleLoop ??= Task.Run(IdleLoopAsync);
            }

            if (stale is not null)
            {
                await Task.Run(() => DisposeNative(stale), ct).ConfigureAwait(false);
            }

            OfflineTts created = await Task.Run(() => CreateNative(resolved), ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed)
                {
                    // 加载期间被释放：不登记，交给下方释放。
                }
                else
                {
                    _tts = created;
                    _loadedModelDir = resolved;
                    return (created, _nativeSync);
                }
            }

            await Task.Run(() => DisposeNative(created)).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(SupertonicTtsEngine));
        }
        finally
        {
            _loading.Release();
        }
    }

    private static OfflineTts CreateNative(string modelDir)
    {
        string P(string name) => Path.Combine(modelDir, name);

        var config = new OfflineTtsConfig
        {
            Model = new OfflineTtsModelConfig
            {
                NumThreads = NumThreads,
                Provider = Provider,
                Debug = 0,
                Supertonic = new OfflineTtsSupertonicModelConfig
                {
                    DurationPredictor = P("duration_predictor.int8.onnx"),
                    TextEncoder = P("text_encoder.int8.onnx"),
                    VectorEstimator = P("vector_estimator.int8.onnx"),
                    Vocoder = P("vocoder.int8.onnx"),
                    TtsJson = P("tts.json"),
                    UnicodeIndexer = P("unicode_indexer.bin"),
                    VoiceStyle = P("voice.bin"),
                },
            },
            SilenceScale = 1.0f,
        };

        return new OfflineTts(config);
    }

    private void DisposeNative(OfflineTts tts)
    {
        lock (_nativeSync)
        {
            tts.Dispose();
        }
    }

    private async Task IdleLoopAsync()
    {
        using PeriodicTimer timer = new(_idleCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_idleCts.Token).ConfigureAwait(false))
            {
                OfflineTts? tts = TakeIfIdle();
                if (tts is not null)
                {
                    await Task.Run(() => DisposeNative(tts)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // PeriodicTimer 被释放后的正常退出路径。
        }
    }

    /// <summary>空闲超过配置时长且没有朗读在进行时取出模型（交给调用方释放）；否则返回 null。</summary>
    private OfflineTts? TakeIfIdle()
    {
        lock (_gate)
        {
            if (_disposed || _tts is null || _current is not null)
            {
                return null;
            }

            double timeoutSeconds = Math.Max(0, _config.Tts.IdleTimeoutSeconds);
            if (timeoutSeconds <= 0
                || Environment.TickCount64 - Volatile.Read(ref _lastUsedTicks) < timeoutSeconds * 1000)
            {
                return null;
            }

            OfflineTts tts = _tts;
            _tts = null;
            _loadedModelDir = null;
            return tts;
        }
    }

    // ------------------------------------------------------------------ 播放会话

    /// <summary>
    /// 一段朗读专用的播放会话：WASAPI 共享模式 + 内存缓冲。所有成员线程安全；
    /// 停止之后 <see cref="Add"/> 变为空操作，保证打断后不会再出声。
    /// </summary>
    private sealed class PlaybackSession : IAsyncDisposable
    {
        private readonly TimeSpan _refillThreshold;
        private readonly object _sync = new();
        private WasapiOut? _out;
        private BufferedWaveProvider? _buffer;
        private bool _stopped;

        public PlaybackSession(TimeSpan refillThreshold) => _refillThreshold = refillThreshold;

        /// <summary>首次收到音频时才打开设备；之后的采样率必须一致（同一模型）。</summary>
        public void EnsureDevice(int sampleRate)
        {
            lock (_sync)
            {
                if (_stopped || _buffer is not null)
                {
                    return;
                }

                var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
                var buffer = new BufferedWaveProvider(format)
                {
                    BufferDuration = TimeSpan.FromSeconds(30),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true, // 缓冲见底时输出静音而不是让渲染线程退出，后续句子可无缝续上
                };

                WasapiOut? device = null;
                try
                {
                    device = new WasapiOut(AudioClientShareMode.Shared, true, 30);
                    device.Init(buffer);
                    device.Play();
                }
                catch (Exception ex)
                {
                    device?.Dispose();
                    throw new TtsPlaybackException($"无法打开音频设备：{ex.Message}", ex);
                }

                _buffer = buffer;
                _out = device;
            }
        }

        public void Add(TtsAudioClip clip)
        {
            lock (_sync)
            {
                if (_stopped || _buffer is null)
                {
                    return;
                }

                byte[] bytes = new byte[clip.Samples.Length * sizeof(float)];
                Buffer.BlockCopy(clip.Samples, 0, bytes, 0, bytes.Length);
                _buffer.AddSamples(bytes, 0, bytes.Length);
            }
        }

        /// <summary>等待缓冲里的余量低于补充阈值（下一句可以写入了）。</summary>
        public async Task WaitUntilBelowAsync(CancellationToken ct)
        {
            while (BufferedDuration() > _refillThreshold)
            {
                await Task.Delay(DrainPollInterval, ct).ConfigureAwait(false);
            }
        }

        /// <summary>等待全部样本播放完。</summary>
        public async Task WaitUntilDrainedAsync(CancellationToken ct)
        {
            while (BufferedDuration() > TimeSpan.Zero)
            {
                await Task.Delay(DrainPollInterval, ct).ConfigureAwait(false);
            }
        }

        private TimeSpan BufferedDuration()
        {
            lock (_sync)
            {
                if (_stopped)
                {
                    return TimeSpan.Zero;
                }

                return _buffer?.BufferedDuration ?? TimeSpan.Zero;
            }
        }

        public async ValueTask DisposeAsync()
        {
            WasapiOut? device;
            lock (_sync)
            {
                if (_stopped)
                {
                    return;
                }

                _stopped = true;
                device = _out;
                _out = null;
                _buffer?.ClearBuffer();
                _buffer = null;
            }

            if (device is not null)
            {
                // Stop 会等待渲染线程退出，放到线程池，避免在调用方线程上同步阻塞。
                await Task.Run(() => DisposeDevice(device)).ConfigureAwait(false);
            }
        }

        private static void DisposeDevice(WasapiOut device)
        {
            try
            {
                device.Stop();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 停止音频播放异常（忽略）：{ex.Message}");
            }

            try
            {
                device.Dispose();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 释放音频设备异常（忽略）：{ex.Message}");
            }
        }
    }
}
