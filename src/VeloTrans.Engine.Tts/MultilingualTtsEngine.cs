using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 多语种离线 TTS 路由引擎：
/// - 中文 / 英文 / 中英混读 → <see cref="KokoroTtsEngine"/>（Kokoro v1.1 FP32，24 kHz，103 音色）；
/// - 日文 → <see cref="SupertonicTtsEngine"/>（Supertonic 3 int8，原生 ja，44.1 kHz，NumSteps = 5）；
/// - 可选 <see cref="MatchaTtsEngine"/>（手动指定 <c>tts.Engine = "Matcha"</c> 或 Kokoro 缺失时回退）。
/// </summary>
public sealed class MultilingualTtsEngine : ITtsEngine
{
    public const string AutoEngine = "Auto";
    public const string MatchaEngineName = "Matcha";
    public const string KokoroEngineName = "Kokoro";
    public const string SupertonicEngineName = "Supertonic3";

    private readonly AppConfig _config;
    private readonly MatchaTtsEngine _matcha;
    private readonly KokoroTtsEngine _kokoro;
    private readonly SupertonicTtsEngine _supertonic;

    public MultilingualTtsEngine(AppConfig config, TimeSpan? idleCheckInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _matcha = new MatchaTtsEngine(config, idleCheckInterval);
        _kokoro = new KokoroTtsEngine(config, idleCheckInterval);
        _supertonic = new SupertonicTtsEngine(
            config,
            idleCheckInterval,
            modelDirSelector: () => _config.Tts.JapaneseModelDir);
    }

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
        if (resolved == Language.Japanese)
        {
            return _supertonic;
        }

        return _kokoro.IsAvailable() ? _kokoro : _matcha;
    }

    /// <summary>后台预热默认中/英 TTS 引擎（模型缺失时静默跳过，不影响 Lite 启动）。</summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        try
        {
            ITtsEngine target = SelectEngine("你好", Language.Chinese);
            switch (target)
            {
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

    /// <summary>按语种路由并纯合成 PCM 波形（供测试校验）。</summary>
    public Task<TtsAudioClip> SynthesizeToSamplesAsync(string text, Language language, CancellationToken ct = default)
    {
        Language resolved = ResolveUtteranceLanguage(text, language);
        ITtsEngine target = SelectEngine(text, resolved);
        return target switch
        {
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

        // 切换语种朗读时立即打断其他引擎，避免叠音。
        await Task.WhenAll(
            ReferenceEquals(target, _matcha) ? Task.CompletedTask : _matcha.StopAsync(cancellationToken),
            ReferenceEquals(target, _kokoro) ? Task.CompletedTask : _kokoro.StopAsync(cancellationToken),
            ReferenceEquals(target, _supertonic) ? Task.CompletedTask : _supertonic.StopAsync(cancellationToken))
            .ConfigureAwait(false);

        await target.SpeakAsync(text, resolved, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(
            _matcha.StopAsync(cancellationToken),
            _kokoro.StopAsync(cancellationToken),
            _supertonic.StopAsync(cancellationToken));

    public Task ReleaseAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(
            _matcha.ReleaseAsync(cancellationToken),
            _kokoro.ReleaseAsync(cancellationToken),
            _supertonic.ReleaseAsync(cancellationToken));

    public async ValueTask DisposeAsync()
    {
        await _matcha.DisposeAsync().ConfigureAwait(false);
        await _kokoro.DisposeAsync().ConfigureAwait(false);
        await _supertonic.DisposeAsync().ConfigureAwait(false);
    }
}
