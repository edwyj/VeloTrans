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
/// Kokoro v1.1（sherpa-onnx 离线 TTS，优先 FP32 <c>model.onnx</c>，兼容 <c>model.int8.onnx</c>）引擎：
/// 纯 CPU 8 线程（x86 实测 FP32 RTF ≈ 0.34~0.39，比 int8 快 2.3~3 倍且无量化底噪），
/// 原生支持中 / 英（103 音色，24 kHz）。懒加载 + 空闲释放 + 首句短切流水线播放。
/// </summary>
public sealed class KokoroTtsEngine : ITtsEngine
{
    private const string Provider = "cpu";
    private const int PipelineCapacity = 4;
    private static readonly TimeSpan BufferRefillThreshold = TimeSpan.FromMilliseconds(3000);

    internal static int ResolveNumThreads() => Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    // Kokoro v1.1-zh 官方音色索引：0 = af_maple（美式女声），3 = zf_001（中文女声）。
    internal const int DefaultEnglishSpeakerId = 0;
    internal const int DefaultChineseSpeakerId = 3;

    private static readonly string[] RequiredFiles =
    [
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
    private EnglishOovPreprocessor? _oovPreprocessor;
    private int _loadedSampleRate;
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

    /// <summary>检查当前配置的 Kokoro 模型文件是否完备（优先 FP32 model.onnx，兼容 int8）。</summary>
    public bool IsAvailable()
    {
        try
        {
            string resolved = PathResolver.ResolvePath(ResolveEffectiveModelDir(_config));
            return FindModelFile(resolved) is not null
                && RequiredFiles.All(f => File.Exists(Path.Combine(resolved, f)));
        }
        catch
        {
            return false;
        }
    }

    private static string? FindModelFile(string resolvedDir)
    {
        string fp32 = Path.Combine(resolvedDir, "model.onnx");
        if (File.Exists(fp32))
        {
            return fp32;
        }

        string int8 = Path.Combine(resolvedDir, "model.int8.onnx");
        return File.Exists(int8) ? int8 : null;
    }

    /// <summary>后台预热加载模型（纯 CPU，0 显存），避免首次点击朗读等待冷加载。</summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = await GetOrCreateAsync(ct).ConfigureAwait(false);
        Touch();
    }

    /// <summary>
    /// 兼容旧 config.json：若 ModelDir 仍指向 kokoro-int8 / matcha / supertonic 目录且同级存在
    /// kokoro-multi-lang-v1_1/model.onnx，则自动切到 Kokoro v1.1 FP32 目录。
    /// </summary>
    internal static string ResolveEffectiveModelDir(AppConfig config)
    {
        string configured = config.Tts.ModelDir?.Trim() ?? string.Empty;
        if (configured.Length == 0)
        {
            return "runtime/models/tts/kokoro-multi-lang-v1_1";
        }

        string resolved = PathResolver.ResolvePath(configured);
        if (File.Exists(Path.Combine(resolved, "model.onnx")))
        {
            return configured;
        }

        DirectoryInfo? parent = Directory.GetParent(resolved);
        if (parent is not null
            && (configured.Contains("kokoro-int8", StringComparison.OrdinalIgnoreCase)
                || configured.Contains("matcha", StringComparison.OrdinalIgnoreCase)
                || configured.Contains("supertonic", StringComparison.OrdinalIgnoreCase)))
        {
            string fp32Sibling = Path.Combine(parent.FullName, "kokoro-multi-lang-v1_1");
            if (File.Exists(Path.Combine(fp32Sibling, "model.onnx")))
            {
                return fp32Sibling;
            }
        }

        if (File.Exists(Path.Combine(resolved, "model.int8.onnx")))
        {
            return configured;
        }

        if (parent is not null
            && (configured.Contains("matcha", StringComparison.OrdinalIgnoreCase)
                || configured.Contains("supertonic", StringComparison.OrdinalIgnoreCase)))
        {
            string int8Sibling = Path.Combine(parent.FullName, "kokoro-int8-multi-lang-v1_1");
            if (File.Exists(Path.Combine(int8Sibling, "model.int8.onnx")))
            {
                return int8Sibling;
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

        Language resolved = MultilingualTtsEngine.ResolveUtteranceLanguage(content, language);
        (OfflineTts Tts, EnglishOovPreprocessor Preprocessor, object NativeSync) session =
            await GetOrCreateAsync(ct).ConfigureAwait(false);
        try
        {
            if (resolved == Language.Chinese)
            {
                content = ChineseTextNormalizer.Normalize(content);
            }

            string normalized = session.Preprocessor.Normalize(content, resolved);
            int speakerId = ResolveSpeakerId(_config.Tts.SpeakerId, resolved);
            float speed = (float)Math.Clamp(_config.Tts.Speed, 0.1, 4.0);
            return await Task.Run(() => Generate(session.Tts, session.NativeSync, normalized, speakerId, speed), ct)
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
            var generation = new OfflineTtsGenerationConfig
            {
                Sid = speakerId,
                Speed = speed,
                SilenceScale = 0.4f,
            };
            OfflineTtsGeneratedAudio audio = tts.GenerateWithConfig(text, generation, callback: null);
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

        Language resolvedLanguage = MultilingualTtsEngine.ResolveUtteranceLanguage(text, language);
        IReadOnlyList<string> sentences = SentenceSplitter.SplitForStreaming(text);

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
                await RunPipelineAsync(sentences, resolvedLanguage, cts).ConfigureAwait(false);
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
        Channel<(TtsAudioClip Clip, TimeSpan TrailingPause)> channel =
            Channel.CreateBounded<(TtsAudioClip Clip, TimeSpan TrailingPause)>(new BoundedChannelOptions(PipelineCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        AudioPlaybackSession session = new(
            BufferRefillThreshold,
            volumeProvider: () => (float)Math.Clamp(_config.Tts.Volume, 0.0, AudioPlaybackSession.MaxGain));
        int prewarmSampleRate;
        bool abandoned;
        lock (_gate)
        {
            abandoned = !ReferenceEquals(_current, cts);
            prewarmSampleRate = _loadedSampleRate;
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
            if (prewarmSampleRate > 0)
            {
                session.PreWarm(prewarmSampleRate);
            }

            await foreach ((TtsAudioClip clip, TimeSpan trailingPause) in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (clip.Samples.Length == 0)
                {
                    continue;
                }

                session.Add(clip, trailingPause);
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
        ChannelWriter<(TtsAudioClip Clip, TimeSpan TrailingPause)> writer,
        CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < sentences.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string sentence = sentences[i];
                TtsAudioClip clip = await SynthesizeToSamplesAsync(sentence, language, ct).ConfigureAwait(false);
                TimeSpan pause = i + 1 < sentences.Count
                    ? SentenceSplitter.RecommendedPauseAfter(sentence)
                    : TimeSpan.Zero;
                await writer.WriteAsync((clip, pause), ct).ConfigureAwait(false);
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
            _oovPreprocessor = null;
            _loadedSampleRate = 0;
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
            _oovPreprocessor = null;
            _loadedSampleRate = 0;
            _loadedModelDir = null;
        }

        if (tts is not null)
        {
            await Task.Run(() => DisposeNative(tts)).ConfigureAwait(false);
        }

        _idleCts.Dispose();
    }

    private void Touch() => Volatile.Write(ref _lastUsedTicks, Environment.TickCount64);

    private async Task<(OfflineTts Tts, EnglishOovPreprocessor Preprocessor, object NativeSync)> GetOrCreateAsync(CancellationToken ct)
    {
        string modelDir = _modelDirSelector()?.Trim() ?? string.Empty;
        if (modelDir.Length == 0)
        {
            throw new InvalidOperationException("未配置 Kokoro TTS 模型目录（tts.ModelDir）。");
        }

        string resolved = PathResolver.ResolvePath(modelDir);
        string? modelFile = FindModelFile(resolved);
        string[] missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(resolved, f))).ToArray();
        if (modelFile is null || missing.Length > 0)
        {
            string desc = modelFile is null ? "model.onnx / model.int8.onnx" : string.Empty;
            if (missing.Length > 0)
            {
                desc = desc.Length > 0 ? $"{desc}、{string.Join("、", missing)}" : string.Join("、", missing);
            }

            throw new FileNotFoundException($"Kokoro TTS 模型文件缺失：{desc}（目录：{resolved}）");
        }

        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            OfflineTts? stale = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_tts is not null
                    && _oovPreprocessor is not null
                    && string.Equals(_loadedModelDir, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    Touch();
                    return (_tts, _oovPreprocessor, _nativeSync);
                }

                stale = _tts;
                _tts = null;
                _oovPreprocessor = null;
                _loadedSampleRate = 0;
                _loadedModelDir = null;
                Touch();
                _idleLoop ??= Task.Run(IdleLoopAsync);
            }

            if (stale is not null)
            {
                await Task.Run(() => DisposeNative(stale), ct).ConfigureAwait(false);
            }

            (OfflineTts created, EnglishOovPreprocessor preprocessor) =
                await Task.Run(() => CreateNative(resolved), ct).ConfigureAwait(false);
            int sampleRate = created.SampleRate;
            lock (_gate)
            {
                if (!_disposed)
                {
                    _tts = created;
                    _oovPreprocessor = preprocessor;
                    _loadedSampleRate = sampleRate;
                    _loadedModelDir = resolved;
                    Touch();
                    return (created, preprocessor, _nativeSync);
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

    private static (OfflineTts Tts, EnglishOovPreprocessor Preprocessor) CreateNative(string modelDir)
    {
        string P(string name) => Path.Combine(modelDir, name);

        string modelFile = FindModelFile(modelDir)
            ?? throw new FileNotFoundException($"Kokoro TTS 模型文件缺失：model.onnx（目录：{modelDir}）");
        string dictDir = P("dict");
        string ruleFsts = string.Join(",",
            new[] { "phone-zh.fst", "date-zh.fst", "number-zh.fst" }
                .Select(P)
                .Where(File.Exists));

        string enLex = P("lexicon-us-en.txt");
        string zhLex = P("lexicon-zh.txt");
        string? techLex = EnglishOovPreprocessor.FindBundledTechLexiconPath();
        string? syllableLex = EnglishOovPreprocessor.FindBundledSyllableLexiconPath();

        var lexiconFiles = new List<string> { enLex };
        var englishLexicons = new List<string> { enLex };
        if (techLex is not null)
        {
            lexiconFiles.Add(techLex);
            englishLexicons.Add(techLex);
        }

        if (syllableLex is not null)
        {
            lexiconFiles.Add(syllableLex);
        }

        lexiconFiles.Add(zhLex);
        string lexicon = string.Join(",", lexiconFiles);
        EnglishOovPreprocessor preprocessor = EnglishOovPreprocessor.LoadFromFiles(englishLexicons, syllableLex);

        var config = new OfflineTtsConfig
        {
            Model = new OfflineTtsModelConfig
            {
                NumThreads = ResolveNumThreads(),
                Provider = Provider,
                Debug = 0,
                Kokoro = new OfflineTtsKokoroModelConfig
                {
                    Model = modelFile,
                    Voices = P("voices.bin"),
                    Tokens = P("tokens.txt"),
                    DictDir = Directory.Exists(dictDir) ? dictDir : string.Empty,
                    Lexicon = lexicon,
                    LengthScale = 1.0f,
                },
            },
            RuleFsts = ruleFsts,
            SilenceScale = 0.4f,
        };

        return (new OfflineTts(config), preprocessor);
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
            _oovPreprocessor = null;
            _loadedSampleRate = 0;
            _loadedModelDir = null;
            return tts;
        }
    }
}
