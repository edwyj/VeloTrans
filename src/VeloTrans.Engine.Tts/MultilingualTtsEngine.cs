using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;
using VeloTrans.Win32;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 多语种离线 TTS 路由引擎：
/// - 默认（<c>Auto</c>）在 Qwen3-TTS 资产就绪时优先使用 <see cref="Qwen3TtsEngine"/>（24 kHz 真流式，10 语种，9 音色）；
/// - 若 Qwen3-TTS 未安装，则优雅回退至传统引擎：中 / 英 → <see cref="KokoroTtsEngine"/>（或 <see cref="MatchaTtsEngine"/>），日文 → <see cref="SupertonicTtsEngine"/>。
/// </summary>
public sealed class MultilingualTtsEngine : ITtsEngine
{
    public const string AutoEngine = "Auto";
    public const string Qwen3EngineName = "Qwen3";
    public const string LightweightEngineName = "Lightweight";
    public const string MatchaEngineName = "Matcha";
    public const string KokoroEngineName = "Kokoro";
    public const string SupertonicEngineName = "Supertonic3";

    private readonly AppConfig _config;
    private readonly Qwen3TtsEngine _qwen3;
    private readonly MatchaTtsEngine _matcha;
    private readonly KokoroTtsEngine _kokoro;
    private readonly SupertonicTtsEngine _supertonic;

    public MultilingualTtsEngine(
        AppConfig config,
        TimeSpan? idleCheckInterval = null,
        IGpuMonitor? gpuMonitor = null,
        Func<bool>? hasDiscreteGpuProbe = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _qwen3 = new Qwen3TtsEngine(config, idleCheckInterval, gpuMonitor, hasDiscreteGpuProbe);
        _matcha = new MatchaTtsEngine(config, idleCheckInterval);
        _kokoro = new KokoroTtsEngine(config, idleCheckInterval);
        _supertonic = new SupertonicTtsEngine(
            config,
            idleCheckInterval,
            modelDirSelector: () => _config.Tts.JapaneseModelDir);
    }

    public bool IsQwen3Available => _qwen3.IsAvailable();
    public bool IsLightweightAvailable => _kokoro.IsAvailable() || _supertonic.IsAvailable();
    public bool IsQwen3Loaded => _qwen3.IsLoaded;
    public bool IsQwen3RunningOnGpu => _qwen3.IsRunningOnGpu;
    public bool IsMatchaLoaded => _matcha.IsLoaded;
    public bool IsKokoroLoaded => _kokoro.IsLoaded;
    public bool IsSupertonicLoaded => _supertonic.IsLoaded;

    /// <summary>
    /// 整段统一解析朗读语种：结合文本实际内容兜底，避免 <c>Auto</c> 逐句重判导致双声线，
    /// 或下拉框残留旧语种导致中文被英文声线硬念。
    /// </summary>
    internal static Language ResolveUtteranceLanguage(string? text, Language requested)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return requested;
        }

        Language detected = LanguageDetector.Detect(text);
        if (requested == Language.Auto)
        {
            return detected;
        }

        // 日语纯汉字词（无假名）会被 Detect 判成 Chinese，尊重显式 Japanese。
        if (requested == Language.Japanese && detected == Language.Chinese)
        {
            return Language.Japanese;
        }

        // 纯数字/符号（无拉丁字母也无中日文）尊重显式选择的语种。
        if (detected == Language.English && !ContainsAsciiLetter(text))
        {
            return requested;
        }

        return detected;
    }

    private static bool ContainsAsciiLetter(string text)
    {
        foreach (char c in text)
        {
            if (char.IsAsciiLetter(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>根据配置与文本语种决定路由目标（纯逻辑，便于测试）。</summary>
    public ITtsEngine SelectEngine(string text, Language language)
    {
        string mode = _config.Tts.Engine?.Trim() ?? AutoEngine;
        if (string.Equals(mode, Qwen3EngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _qwen3;
        }

        if (string.Equals(mode, MatchaEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _matcha;
        }

        if (string.Equals(mode, KokoroEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _kokoro;
        }

        if (string.Equals(mode, SupertonicEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _supertonic;
        }

        Language resolved = ResolveUtteranceLanguage(text, language);
        ITtsEngine lightEngine = resolved == Language.Japanese
            ? _supertonic
            : (_kokoro.IsAvailable() ? _kokoro : _matcha);

        if (string.Equals(mode, LightweightEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return lightEngine;
        }

        bool qwenOk = _qwen3.IsAvailable();
        bool lightReady = resolved == Language.Japanese
            ? _supertonic.IsAvailable()
            : _kokoro.IsAvailable();

        if (qwenOk && lightReady)
        {
            // 双档均已安装时：独显空闲优先 Qwen3 高清流式，CpuOnly 或显存繁忙自动切轻量纯 CPU 3× 实时。
            return _qwen3.CanPreferGpuNow() ? _qwen3 : lightEngine;
        }

        if (qwenOk)
        {
            return _qwen3;
        }

        return lightEngine;
    }

    /// <summary>后台预热默认中/英 TTS 引擎（Qwen3 采用按需懒启动以保持空闲 0 显存与低内存）。</summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        try
        {
            ITtsEngine target = SelectEngine("你好", Language.Chinese);
            switch (target)
            {
                case Qwen3TtsEngine:
                    // Qwen3-TTS 通过 speech.exe 按需懒启动（冷启动仅 ~1s），不在启动时预热。
                    break;
                case KokoroTtsEngine k when k.IsAvailable():
                    await k.WarmupAsync(ct).ConfigureAwait(false);
                    break;
                case MatchaTtsEngine m when m.IsAvailable():
                    await m.WarmupAsync(ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>使用指定 Qwen3-TTS 音色试听某语种示例句（不修改已保存配置）。</summary>
    public async Task PreviewVoiceAsync(Language language, string voiceId, CancellationToken ct = default)
    {
        if (!_qwen3.IsAvailable())
        {
            throw new FileNotFoundException("尚未安装 Qwen3-TTS 语音组件，请先在「模型管理」中下载语音朗读（TTS）。");
        }

        string sample = language switch
        {
            Language.English => "Hello, this is VeloTrans offline voice.",
            Language.Japanese => "こんにちは、VeloTransのオフライン音声です。",
            _ => "你好，我是 VeloTrans 离线语音助手。",
        };

        await Task.WhenAll(
            _matcha.StopAsync(ct),
            _kokoro.StopAsync(ct),
            _supertonic.StopAsync(ct))
            .ConfigureAwait(false);

        await _qwen3.SpeakWithVoiceAsync(sample, language, voiceId, ct).ConfigureAwait(false);
    }

    /// <summary>按语种路由并纯合成 PCM 波形（供测试校验）。</summary>
    public Task<TtsAudioClip> SynthesizeToSamplesAsync(string text, Language language, CancellationToken ct = default)
    {
        Language resolved = ResolveUtteranceLanguage(text, language);
        ITtsEngine target = SelectEngine(text, resolved);
        return target switch
        {
            Qwen3TtsEngine q => q.SynthesizeToSamplesAsync(text, resolved, voiceOverride: null, ct),
            MatchaTtsEngine m => m.SynthesizeToSamplesAsync(text, resolved, ct),
            KokoroTtsEngine k => k.SynthesizeToSamplesAsync(text, resolved, ct),
            SupertonicTtsEngine s => s.SynthesizeToSamplesAsync(text, resolved, ct),
            _ => throw new InvalidOperationException("未知的 TTS 子引擎。"),
        };
    }

    public async Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
    {
        Language resolved = ResolveUtteranceLanguage(text, language);
        ITtsEngine target = SelectEngine(text, resolved);

        // 切换语种或引擎朗读时立即打断其他引擎，避免叠音。
        await Task.WhenAll(
            ReferenceEquals(target, _qwen3) ? Task.CompletedTask : _qwen3.StopAsync(cancellationToken),
            ReferenceEquals(target, _matcha) ? Task.CompletedTask : _matcha.StopAsync(cancellationToken),
            ReferenceEquals(target, _kokoro) ? Task.CompletedTask : _kokoro.StopAsync(cancellationToken),
            ReferenceEquals(target, _supertonic) ? Task.CompletedTask : _supertonic.StopAsync(cancellationToken))
            .ConfigureAwait(false);

        await target.SpeakAsync(text, resolved, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(
            _qwen3.StopAsync(cancellationToken),
            _matcha.StopAsync(cancellationToken),
            _kokoro.StopAsync(cancellationToken),
            _supertonic.StopAsync(cancellationToken));

    public Task ReleaseAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(
            _qwen3.ReleaseAsync(cancellationToken),
            _matcha.ReleaseAsync(cancellationToken),
            _kokoro.ReleaseAsync(cancellationToken),
            _supertonic.ReleaseAsync(cancellationToken));

    public async ValueTask DisposeAsync()
    {
        await _qwen3.DisposeAsync().ConfigureAwait(false);
        await _matcha.DisposeAsync().ConfigureAwait(false);
        await _kokoro.DisposeAsync().ConfigureAwait(false);
        await _supertonic.DisposeAsync().ConfigureAwait(false);
    }
}
