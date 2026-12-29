using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Detection;
using VeloTrans.Core.Engines;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 多语种离线 TTS 路由引擎：
/// - 中文 / 英文（及未识别语种）→ <see cref="KokoroTtsEngine"/>（Kokoro v1.1 int8，原生中/英，24 kHz）；
/// - 日文 → <see cref="SupertonicTtsEngine"/>（Supertonic 3 int8，原生 ja，44.1 kHz，NumSteps=8）。
/// 因 Supertonic 3 官方 31 种语言不包含中文，此前回退到 na 标签会把汉字念成日语。
/// </summary>
public sealed class MultilingualTtsEngine : ITtsEngine
{
    public const string AutoEngine = "Auto";
    public const string KokoroEngineName = "Kokoro";
    public const string SupertonicEngineName = "Supertonic3";

    private readonly AppConfig _config;
    private readonly KokoroTtsEngine _kokoro;
    private readonly SupertonicTtsEngine _supertonic;

    public MultilingualTtsEngine(AppConfig config, TimeSpan? idleCheckInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _kokoro = new KokoroTtsEngine(config, idleCheckInterval);
        _supertonic = new SupertonicTtsEngine(
            config,
            idleCheckInterval,
            modelDirSelector: () => _config.Tts.JapaneseModelDir);
    }

    public bool IsKokoroLoaded => _kokoro.IsLoaded;
    public bool IsSupertonicLoaded => _supertonic.IsLoaded;

    /// <summary>根据配置与文本语种决定路由目标（纯逻辑，便于测试）。</summary>
    public ITtsEngine SelectEngine(string text, Language language)
    {
        string mode = _config.Tts.Engine?.Trim() ?? AutoEngine;
        if (string.Equals(mode, KokoroEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _kokoro;
        }

        if (string.Equals(mode, SupertonicEngineName, StringComparison.OrdinalIgnoreCase))
        {
            return _supertonic;
        }

        Language resolved = language == Language.Auto ? LanguageDetector.Detect(text ?? string.Empty) : language;
        return resolved == Language.Japanese ? _supertonic : _kokoro;
    }

    /// <summary>按语种路由并纯合成 PCM 波形（供测试校验）。</summary>
    public Task<TtsAudioClip> SynthesizeToSamplesAsync(string text, Language language, CancellationToken ct = default)
    {
        ITtsEngine target = SelectEngine(text, language);
        return target switch
        {
            KokoroTtsEngine k => k.SynthesizeToSamplesAsync(text, language, ct),
            SupertonicTtsEngine s => s.SynthesizeToSamplesAsync(text, language, ct),
            _ => throw new InvalidOperationException("未知的 TTS 子引擎。"),
        };
    }

    public async Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
    {
        ITtsEngine target = SelectEngine(text, language);
        ITtsEngine other = ReferenceEquals(target, _kokoro) ? _supertonic : _kokoro;

        // 切换语种朗读时立即打断另一套引擎，避免双声道叠音。
        await other.StopAsync(cancellationToken).ConfigureAwait(false);
        await target.SpeakAsync(text, language, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(_kokoro.StopAsync(cancellationToken), _supertonic.StopAsync(cancellationToken));

    public Task ReleaseAsync(CancellationToken cancellationToken = default)
        => Task.WhenAll(_kokoro.ReleaseAsync(cancellationToken), _supertonic.ReleaseAsync(cancellationToken));

    public async ValueTask DisposeAsync()
    {
        await _kokoro.DisposeAsync().ConfigureAwait(false);
        await _supertonic.DisposeAsync().ConfigureAwait(false);
    }
}
