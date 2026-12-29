using System.Diagnostics;
using System.Threading.Channels;
using SherpaOnnx;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// Kokoro v1.1（sherpa-onnx 离线 TTS，int8 量化）引擎：纯 CPU，原生支持中 / 英（103 音色，24 kHz）。
/// 懒加载 + 空闲释放；采用「逐句合成 → 管道 → WASAPI 播放」流水线。
/// </summary>
public sealed class KokoroTtsEngine : ITtsEngine
{
    private const int NumThreads = 4;
    private const string Provider = "cpu";
    private const int PipelineCapacity = 3;
    private static readonly TimeSpan BufferRefillThreshold = TimeSpan.FromMilliseconds(400);

    // Kokoro v1.1-zh 官方音色索引：0 = af_maple（美式女声），3 = zf_001（中文女声）。
    internal const int DefaultEnglishSpeakerId = 0;
    internal const int DefaultChineseSpeakerId = 3;

    private static readonly string[] RequiredFiles =
    [
        "model.int8.onnx",
        "voices.bin",
        "tokens.txt",
        "lexicon-us-en.txt",
        "lexicon-zh.txt",
    ];

    private readonly AppConfig _config;
    private readonly Func<string> _modelDirSelector;
    private readonly TimeSpan _idleCheckInterval;

    private readonly object _gate = new();
    private readonly object _nativeSync = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private readonly CancellationTokenSource _idleCts = new();

    private OfflineTts? _tts;
    private string? _loadedModelDir;
    private CancellationTokenSource? _current;
    private AudioPlaybackSession? _playback;
    private Task? _idleLoop;
    private long _lastUsedTicks;
    private bool _disposed;

    public event Action<bool>? SpeakingChanged;

    public KokoroTtsEngine(AppConfig config, TimeSpan? idleCheckInterval = null, Func<string>? modelDirSelector = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _modelDirSelector = modelDirSelector ?? (() => ResolveEffectiveModelDir(_config));
        _idleCheckInterval = idleCheckInterval ?? TimeSpan.FromSeconds(1);
        if (_idleCheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleCheckInterval), "空闲检查间隔必须为正。");
        }
    }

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

    /// <summary>
    /// 兼容旧 config.json：若 ModelDir 仍指向旧的 supertonic-3-tts-int8 目录且同级存在
    /// kokoro-int8-multi-lang-v1_1，则自动使用 Kokoro 目录，避免中文再次被念成日语。
    /// </summary>
    internal static string ResolveEffectiveModelDir(AppConfig config)
    {
        string configured = config.Tts.ModelDir?.Trim() ?? string.Empty;
        if (configured.Length == 0)
        {
            return "runtime/models/tts/kokoro-int8-multi-lang-v1_1";
        }

        string resolved = PathResolver.ResolvePath(configured);
        if (File.Exists(Path.Combine(resolved, "model.int8.onnx")))
        {
            return configured;
        }

        if (configured.Contains("supertonic", StringComparison.OrdinalIgnoreCase))
        {
            DirectoryInfo? parent = Directory.GetParent(resolved);
            if (parent is not null)
            {
                string sibling = Path.Combine(parent.FullName, "kokoro-int8-multi-lang-v1_1");
                if (File.Exists(Path.Combine(sibling, "model.int8.onnx")))
                {
                    return sibling;
                }
            }
        }

        return configured;
    }

    internal static int ResolveSpeakerId(int configuredSpeakerId, Language resolvedLanguage)
    {
        if (configuredSpeakerId > 0)
        {
            return configuredSpeakerId;
        }

        return resolvedLanguage == Language.Chinese ? DefaultChineseSpeakerId : DefaultEnglishSpeakerId;
    }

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
            int speakerId = ResolveSpeakerId(_config.Tts.SpeakerId, resolved);
            float speed = (float)Math.Clamp(_config.Tts.Speed, 0.1, 4.0);
            return await Task.Run(() => Generate(session.Tts, session.NativeSync, content, speakerId, speed), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Touch();
        }
    }

    private static TtsAudioClip Generate(OfflineTts tts, object nativeSync, string text, int speakerId, float speed)
    {
        lock (nativeSync)
        {
            OfflineTtsGeneratedAudio audio = tts.Generate(text, speed, speakerId);
            try
            {
                if (audio is null || audio.NumSamples <= 0)
                {
                    return new TtsAudioClip([], Math.Max(1, tts.SampleRate));
                }

                float[] samples = audio.Samples;
                int sampleRate = audio.SampleRate > 0 ? audio.SampleRate : tts.SampleRate;
                return samples.Length == 0 || sampleRate <= 0
                    ? new TtsAudioClip([], Math.Max(1, tts.SampleRate))
                    : new TtsAudioClip(samples, sampleRate);
            }
            finally
            {
                audio?.Dispose();
            }
        }
    }

    public async Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> sentences = SentenceSplitter.Split(text);

        CancellationTokenSource cts = new();
        AudioPlaybackSession? previous;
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
                var (engine, target) = ((KokoroTtsEngine, CancellationTokenSource))state!;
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
        }
        finally
        {
            await callerRegistration.DisposeAsync().ConfigureAwait(false);
            await FinishAsync(cts).ConfigureAwait(false);
        }
    }

    private async Task RunPipelineAsync(IReadOnlyList<string> sentences, Language language, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        Channel<TtsAudioClip> channel = Channel.CreateBounded<TtsAudioClip>(new BoundedChannelOptions(PipelineCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        AudioPlaybackSession session = new(BufferRefillThreshold);
        bool abandoned;
        lock (_gate)
        {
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

            await producer.ConfigureAwait(false);
            await session.WaitUntilDrainedAsync(ct).ConfigureAwait(false);
        }
        catch
        {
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

    private void InterruptPlaybackOnly(CancellationTokenSource target)
    {
        AudioPlaybackSession? playback;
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

    private async Task FinishAsync(CancellationTokenSource cts)
    {
        AudioPlaybackSession? playback;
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
            Trace.WriteLine($"[VeloTrans] Kokoro SpeakingChanged 处理器异常：{ex.Message}");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? current;
        AudioPlaybackSession? playback;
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
                Trace.WriteLine($"[VeloTrans] Kokoro 空闲回收循环异常（忽略）：{ex.Message}");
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

    private void Touch() => Volatile.Write(ref _lastUsedTicks, Environment.TickCount64);

    private async Task<(OfflineTts Tts, object NativeSync)> GetOrCreateAsync(CancellationToken ct)
    {
        string modelDir = _modelDirSelector()?.Trim() ?? string.Empty;
        if (modelDir.Length == 0)
        {
            throw new InvalidOperationException("未配置 Kokoro TTS 模型目录（tts.ModelDir）。");
        }

        string resolved = PathResolver.ResolvePath(modelDir);
        string[] missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(resolved, f))).ToArray();
        if (missing.Length > 0)
        {
            throw new FileNotFoundException($"Kokoro TTS 模型文件缺失：{string.Join("、", missing)}（目录：{resolved}）");
        }

        if (!Directory.Exists(Path.Combine(resolved, "espeak-ng-data")))
        {
            throw new FileNotFoundException($"Kokoro TTS 缺少 espeak-ng-data 目录（目录：{resolved}）");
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
                    Touch();
                    return (_tts, _nativeSync);
                }

                stale = _tts;
                _tts = null;
                _loadedModelDir = null;
                Touch();
                _idleLoop ??= Task.Run(IdleLoopAsync);
            }

            if (stale is not null)
            {
                await Task.Run(() => DisposeNative(stale), ct).ConfigureAwait(false);
            }

            OfflineTts created = await Task.Run(() => CreateNative(resolved), ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_disposed)
                {
                    _tts = created;
                    _loadedModelDir = resolved;
                    Touch();
                    return (created, _nativeSync);
                }
            }

            await Task.Run(() => DisposeNative(created)).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(KokoroTtsEngine));
        }
        finally
        {
            _loading.Release();
        }
    }

    private static OfflineTts CreateNative(string modelDir)
    {
        string P(string name) => Path.Combine(modelDir, name);

        string dictDir = P("dict");
        string ruleFsts = string.Join(",",
            new[] { "phone-zh.fst", "date-zh.fst", "number-zh.fst" }
                .Select(P)
                .Where(File.Exists));

        var config = new OfflineTtsConfig
        {
            Model = new OfflineTtsModelConfig
            {
                NumThreads = NumThreads,
                Provider = Provider,
                Debug = 0,
                Kokoro = new OfflineTtsKokoroModelConfig
                {
                    Model = P("model.int8.onnx"),
                    Voices = P("voices.bin"),
                    Tokens = P("tokens.txt"),
                    DataDir = P("espeak-ng-data"),
                    DictDir = Directory.Exists(dictDir) ? dictDir : string.Empty,
                    Lexicon = $"{P("lexicon-us-en.txt")},{P("lexicon-zh.txt")}",
                    LengthScale = 1.0f,
                },
            },
            RuleFsts = ruleFsts,
            SilenceScale = 0.2f,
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
        }
    }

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
}
