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
/// Matcha-Icefall 中英双语离线 TTS 引擎（<c>model-steps-3.onnx</c> + <c>vocos-16khz-univ.onnx</c>，16 kHz，纯 CPU）：
/// 搭配 Misaki <c>lexicon-us-en.txt</c>（178,401 英文词，音素 100% 兼容）实现零 OOV 中/英/混读。
/// 实测 x86 CPU RTF ≈ 0.03（短句 50~97 ms，比 Kokoro int8 快 24~40 倍）。
/// </summary>
public sealed class MatchaTtsEngine : ITtsEngine
{
    private const int NumThreads = 4;
    private const string Provider = "cpu";
    private const int PipelineCapacity = 4;
    private static readonly TimeSpan BufferRefillThreshold = TimeSpan.FromMilliseconds(3000);

    private static readonly string[] RequiredFiles =
    [
        "model-steps-3.onnx",
        "vocos-16khz-univ.onnx",
        "tokens.txt",
        "lexicon.txt",
    ];

    private const string EnglishLexiconFile = "lexicon-us-en.txt";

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

    public MatchaTtsEngine(AppConfig config, TimeSpan? idleCheckInterval = null, Func<string>? modelDirSelector = null)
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

    /// <summary>检查当前配置的 Matcha 模型是否完备。</summary>
    public bool IsAvailable()
    {
        try
        {
            string resolved = PathResolver.ResolvePath(ResolveEffectiveModelDir(_config));
            return RequiredFiles.All(f => File.Exists(Path.Combine(resolved, f)));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 兼容旧 config.json：若 ModelDir 仍指向 kokoro 或 supertonic 目录且同级存在
    /// matcha-icefall-zh-en/model-steps-3.onnx，则自动切到 Matcha 目录。
    /// </summary>
    internal static string ResolveEffectiveModelDir(AppConfig config)
    {
        string configured = config.Tts.ModelDir?.Trim() ?? string.Empty;
        if (configured.Length == 0)
        {
            return "runtime/models/tts/matcha-icefall-zh-en";
        }

        string resolved = PathResolver.ResolvePath(configured);
        if (File.Exists(Path.Combine(resolved, "model-steps-3.onnx")))
        {
            return configured;
        }

        if (configured.Contains("kokoro", StringComparison.OrdinalIgnoreCase)
            || configured.Contains("supertonic", StringComparison.OrdinalIgnoreCase))
        {
            DirectoryInfo? parent = Directory.GetParent(resolved);
            if (parent is not null)
            {
                string sibling = Path.Combine(parent.FullName, "matcha-icefall-zh-en");
                if (File.Exists(Path.Combine(sibling, "model-steps-3.onnx")))
                {
                    return sibling;
                }
            }
        }

        return configured;
    }

    /// <summary>后台预热加载模型（纯 CPU，0 显存），避免首次点击朗读等待冷加载。</summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = await GetOrCreateAsync(ct).ConfigureAwait(false);
        Touch();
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
            float speed = (float)Math.Clamp(_config.Tts.Speed, 0.1, 4.0);
            return await Task.Run(() => Generate(session.Tts, session.NativeSync, normalized, speed), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Touch();
        }
    }

    private static TtsAudioClip Generate(OfflineTts tts, object nativeSync, string text, float speed)
    {
        lock (nativeSync)
        {
            OfflineTtsGeneratedAudio audio = tts.Generate(text, speed, speakerId: 0);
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
                var (engine, target) = ((MatchaTtsEngine, CancellationTokenSource))state!;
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
            Trace.WriteLine($"[VeloTrans] Matcha SpeakingChanged 处理器异常：{ex.Message}");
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
                Trace.WriteLine($"[VeloTrans] Matcha 空闲回收循环异常（忽略）：{ex.Message}");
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
            throw new InvalidOperationException("未配置 Matcha TTS 模型目录（tts.ModelDir）。");
        }

        string resolved = PathResolver.ResolvePath(modelDir);
        string[] missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(resolved, f))).ToArray();
        if (missing.Length > 0)
        {
            throw new FileNotFoundException($"Matcha TTS 模型文件缺失：{string.Join("、", missing)}（目录：{resolved}）");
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
            throw new ObjectDisposedException(nameof(MatchaTtsEngine));
        }
        finally
        {
            _loading.Release();
        }
    }

    private static (OfflineTts Tts, EnglishOovPreprocessor Preprocessor) CreateNative(string modelDir)
    {
        string P(string name) => Path.Combine(modelDir, name);

        string enLex = P(EnglishLexiconFile);
        string? techLex = EnglishOovPreprocessor.FindBundledTechLexiconPath();
        string? syllableLex = EnglishOovPreprocessor.FindBundledSyllableLexiconPath();
        var lexiconFiles = new List<string> { P("lexicon.txt") };
        var englishLexicons = new List<string>();
        if (File.Exists(enLex))
        {
            lexiconFiles.Add(enLex);
            englishLexicons.Add(enLex);
        }

        if (techLex is not null)
        {
            lexiconFiles.Add(techLex);
            englishLexicons.Add(techLex);
        }

        if (syllableLex is not null)
        {
            lexiconFiles.Add(syllableLex);
        }

        string lexicon = string.Join(",", lexiconFiles);
        EnglishOovPreprocessor preprocessor = EnglishOovPreprocessor.LoadFromFiles(englishLexicons, syllableLex);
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
                Matcha = new OfflineTtsMatchaModelConfig
                {
                    AcousticModel = P("model-steps-3.onnx"),
                    Vocoder = P("vocos-16khz-univ.onnx"),
                    Tokens = P("tokens.txt"),
                    Lexicon = lexicon,
                    DictDir = Directory.Exists(dictDir) ? dictDir : string.Empty,
                    NoiseScale = 0.667f,
                    LengthScale = 1.0f,
                },
            },
            RuleFsts = ruleFsts,
            SilenceScale = 0.2f,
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
