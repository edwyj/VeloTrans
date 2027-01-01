using System.Globalization;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Tts;

namespace VeloTrans.App;

/// <summary>一条设置校验错误：<see cref="Field"/> 是界面上的字段标识，<see cref="Message"/> 是展示给用户的原因。</summary>
public sealed record SettingsError(string Field, string Message);

/// <summary>快捷键的冲突检测（纯函数）。</summary>
public static class HotkeyRules
{
    /// <summary>规范化快捷键文本：去首尾空白；空串视为 null（禁用）。</summary>
    public static string? Normalize(string? hotkey)
    {
        string trimmed = hotkey?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>两个快捷键是否等效（按解析出的修饰键 + 主键比较，其次忽略大小写比较文本）。</summary>
    public static bool AreEquivalent(string? left, string? right)
    {
        string? a = Normalize(left);
        string? b = Normalize(right);
        if (a is null || b is null)
        {
            return false;
        }

        if (Win32.GlobalHotkeyManager.TryParse(a, out uint am, out uint ak, out _)
            && Win32.GlobalHotkeyManager.TryParse(b, out uint bm, out uint bk, out _))
        {
            return am == bm && ak == bk;
        }

        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 找出与前面某一项重复的快捷键。空值（禁用）不参与比较，因此多项同时为空是允许的。
    /// 每个重复项只在后出现的那一项上报错。
    /// </summary>
    public static IReadOnlyList<SettingsError> FindDuplicates(IEnumerable<(string Id, string Label, string? Hotkey)> items)
    {
        List<(string Id, string Label, string? Hotkey)> list = items.ToList();
        List<SettingsError> errors = [];
        for (int i = 0; i < list.Count; i++)
        {
            if (Normalize(list[i].Hotkey) is null)
            {
                continue;
            }

            for (int j = 0; j < i; j++)
            {
                if (AreEquivalent(list[j].Hotkey, list[i].Hotkey))
                {
                    errors.Add(new SettingsError(
                        HotkeyField(list[i].Id),
                        $"与「{list[j].Label}」的快捷键重复（{Normalize(list[i].Hotkey)}）"));
                    break;
                }
            }
        }

        return errors;
    }

    /// <summary>界面字段标识。</summary>
    public static string HotkeyField(string id) => "hotkey:" + id;
}

/// <summary>
/// 设置窗的草稿：一次编辑中的全部取值。校验与写回配置都是纯逻辑，不依赖界面。
/// </summary>
public sealed class SettingsDraft
{
    public const double MinSpeed = 0.5;
    public const double MaxSpeed = 2.0;
    public const double MinVolume = 0.0;
    public const double MaxVolume = 2.0;

    public const int MinIdleTimeoutSeconds = 0;
    public const int MaxIdleTimeoutSeconds = 86400;
    public const int MaxVramMb = 1_000_000;

    public static readonly IReadOnlyList<string> Themes = ["System", "Light", "Dark"];
    public static readonly IReadOnlyList<string> TtsEngines = ["Auto", "Qwen3", "Lightweight"];
    private static readonly IReadOnlyList<string> LegacyTtsEngines = ["Kokoro", "Matcha", "Supertonic3"];
    public static readonly IReadOnlyList<string> OcrEngines = ["RapidOcr", "WindowsOcr"];

    public string SelectionTranslate { get; set; } = string.Empty;
    public string InputPopup { get; set; } = string.Empty;
    public string ScreenshotOcr { get; set; } = string.Empty;

    public DeviceMode DeviceMode { get; set; } = DeviceMode.Auto;
    public int MinFreeVramMb { get; set; }
    public int YieldVramThresholdMb { get; set; }
    public int IdleTimeoutSeconds { get; set; }
    public string ServerPath { get; set; } = string.Empty;
    public string ModelPath { get; set; } = string.Empty;

    public string Theme { get; set; } = "System";
    public bool StartWithWindows { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool AutoCheckUpdates { get; set; }

    public string TtsEngine { get; set; } = "Auto";
    public string TtsChineseVoice { get; set; } = Qwen3TtsEngine.DefaultChineseVoice;
    public string TtsEnglishVoice { get; set; } = Qwen3TtsEngine.DefaultEnglishVoice;
    public string TtsJapaneseVoice { get; set; } = Qwen3TtsEngine.DefaultJapaneseVoice;
    public string TtsModelDir { get; set; } = string.Empty;
    public int TtsSpeakerId { get; set; }
    public double TtsSpeed { get; set; } = 1.0;
    public double TtsVolume { get; set; } = 1.0;
    public string OcrEngine { get; set; } = "RapidOcr";
    public string OcrModelDir { get; set; } = string.Empty;
    public bool OcrAutoMergeLines { get; set; }

    /// <summary>从当前配置建立草稿。</summary>
    public static SettingsDraft FromConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new SettingsDraft
        {
            SelectionTranslate = HotkeyRules.Normalize(config.Hotkeys.SelectionTranslate) ?? string.Empty,
            InputPopup = HotkeyRules.Normalize(config.Hotkeys.InputPopup) ?? string.Empty,
            ScreenshotOcr = HotkeyRules.Normalize(config.Hotkeys.ScreenshotOcr) ?? string.Empty,
            DeviceMode = config.Llm.DeviceMode,
            MinFreeVramMb = config.Llm.MinFreeVramMb,
            YieldVramThresholdMb = config.Llm.YieldVramThresholdMb,
            IdleTimeoutSeconds = config.Llm.IdleTimeoutSeconds,
            ServerPath = config.Llm.ServerPath,
            ModelPath = config.Llm.ModelPath,
            Theme = config.Ui.Theme,
            StartWithWindows = StartupManager.IsEnabled(),
            AlwaysOnTop = config.Ui.AlwaysOnTop,
            AutoCheckUpdates = config.Ui.AutoCheckUpdates,
            TtsEngine = NormalizeTtsEngineForUi(config.Tts.Engine),
            TtsChineseVoice = Qwen3TtsEngine.NormalizeVoice(config.Tts.ChineseVoice, Language.Chinese),
            TtsEnglishVoice = Qwen3TtsEngine.NormalizeVoice(config.Tts.EnglishVoice, Language.English),
            TtsJapaneseVoice = Qwen3TtsEngine.NormalizeVoice(config.Tts.JapaneseVoice, Language.Japanese),
            TtsModelDir = config.Tts.ModelDir,
            TtsSpeakerId = config.Tts.SpeakerId,
            TtsSpeed = config.Tts.Speed,
            TtsVolume = Math.Clamp(double.IsFinite(config.Tts.Volume) ? config.Tts.Volume : 1.0, MinVolume, MaxVolume),
            OcrEngine = config.Ocr.Engine,
            OcrModelDir = config.Ocr.ModelDir,
            OcrAutoMergeLines = config.Ocr.AutoMergeLines,
        };
    }

    /// <summary>
    /// 校验全部取值，返回需要修改的项（空列表即通过）。
    /// 快捷键：非空项必须可解析，且任意两项不能等效；空值表示禁用，允许同时为空。
    /// </summary>
    public IReadOnlyList<SettingsError> Validate()
    {
        List<SettingsError> errors = [];
        (string Id, string Label, string? Hotkey)[] hotkeys =
        [
            ("SelectionTranslate", "划词翻译", SelectionTranslate),
            ("InputPopup", "输入弹窗", InputPopup),
            ("ScreenshotOcr", "截图 OCR", ScreenshotOcr),
        ];

        foreach ((string id, string label, string? hotkey) in hotkeys)
        {
            if (HotkeyRules.Normalize(hotkey) is { } text
                && !Win32.GlobalHotkeyManager.TryParse(text, out _, out _, out string? error))
            {
                errors.Add(new SettingsError(HotkeyRules.HotkeyField(id), $"「{label}」{error}"));
            }
        }

        errors.AddRange(HotkeyRules.FindDuplicates(hotkeys));

        CheckRange(errors, "llm.MinFreeVramMb", "最小可用显存阈值", MinFreeVramMb, 0, MaxVramMb);
        CheckRange(errors, "llm.YieldVramThresholdMb", "显存礼让阈值", YieldVramThresholdMb, 0, MaxVramMb);
        CheckRange(
            errors, "llm.IdleTimeoutSeconds", "空闲释放时长", IdleTimeoutSeconds,
            MinIdleTimeoutSeconds, MaxIdleTimeoutSeconds);

        if (string.IsNullOrWhiteSpace(ServerPath))
        {
            errors.Add(new SettingsError("llm.ServerPath", "llama-server 路径不能为空"));
        }

        if (string.IsNullOrWhiteSpace(ModelPath))
        {
            errors.Add(new SettingsError("llm.ModelPath", "模型路径不能为空"));
        }

        if (!Themes.Contains(Theme, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(new SettingsError("ui.Theme", "主题必须是 System / Light / Dark 之一"));
        }

        if (!TtsEngines.Contains(TtsEngine, StringComparer.OrdinalIgnoreCase)
            && !LegacyTtsEngines.Contains(TtsEngine, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(new SettingsError("tts.Engine", "TTS 引擎必须是 Auto / Qwen3 / Lightweight 之一"));
        }

        if (!Qwen3TtsEngine.SupportedVoiceIds.Contains(TtsChineseVoice?.Trim() ?? string.Empty))
        {
            errors.Add(new SettingsError("tts.ChineseVoice", "中文音色无效"));
        }

        if (!Qwen3TtsEngine.SupportedVoiceIds.Contains(TtsEnglishVoice?.Trim() ?? string.Empty))
        {
            errors.Add(new SettingsError("tts.EnglishVoice", "英文音色无效"));
        }

        if (!Qwen3TtsEngine.SupportedVoiceIds.Contains(TtsJapaneseVoice?.Trim() ?? string.Empty))
        {
            errors.Add(new SettingsError("tts.JapaneseVoice", "日文音色无效"));
        }

        if (string.IsNullOrWhiteSpace(TtsModelDir))
        {
            errors.Add(new SettingsError("tts.ModelDir", "TTS 模型目录不能为空"));
        }

        if (TtsSpeakerId < 0)
        {
            errors.Add(new SettingsError("tts.SpeakerId", "音色 ID 不能为负数"));
        }

        if (double.IsNaN(TtsSpeed) || TtsSpeed < MinSpeed || TtsSpeed > MaxSpeed)
        {
            errors.Add(new SettingsError("tts.Speed", $"语速须在 {MinSpeed:0.0} ~ {MaxSpeed:0.0} 之间"));
        }

        if (double.IsNaN(TtsVolume) || TtsVolume < MinVolume || TtsVolume > MaxVolume)
        {
            errors.Add(new SettingsError("tts.Volume", $"音量须在 {MinVolume:0%} ~ {MaxVolume:0%} 之间"));
        }

        if (!OcrEngines.Contains(OcrEngine, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(new SettingsError("ocr.Engine", "OCR 引擎必须是 RapidOcr 或 WindowsOcr"));
        }

        if (string.IsNullOrWhiteSpace(OcrModelDir))
        {
            errors.Add(new SettingsError("ocr.ModelDir", "OCR 模型目录不能为空"));
        }

        return errors;
    }

    /// <summary>把草稿就地写入配置对象（保留 <see cref="AppConfig"/> 及其各节的实例，引擎持有同一引用）。</summary>
    public void ApplyTo(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.Hotkeys.SelectionTranslate = HotkeyRules.Normalize(SelectionTranslate) ?? string.Empty;
        config.Hotkeys.InputPopup = HotkeyRules.Normalize(InputPopup) ?? string.Empty;
        config.Hotkeys.ScreenshotOcr = HotkeyRules.Normalize(ScreenshotOcr) ?? string.Empty;

        config.Llm.DeviceMode = DeviceMode;
        config.Llm.MinFreeVramMb = MinFreeVramMb;
        config.Llm.YieldVramThresholdMb = YieldVramThresholdMb;
        config.Llm.IdleTimeoutSeconds = IdleTimeoutSeconds;
        config.Llm.ServerPath = ServerPath.Trim();
        config.Llm.ModelPath = ModelPath.Trim();

        config.Ui.Theme = Themes.FirstOrDefault(t => string.Equals(t, Theme, StringComparison.OrdinalIgnoreCase)) ?? "System";
        config.Ui.StartWithWindows = StartWithWindows;
        config.Ui.AlwaysOnTop = AlwaysOnTop;
        config.Ui.AutoCheckUpdates = AutoCheckUpdates;

        config.Tts.Engine = TtsEngines.FirstOrDefault(e => string.Equals(e, TtsEngine, StringComparison.OrdinalIgnoreCase))
            ?? LegacyTtsEngines.FirstOrDefault(e => string.Equals(e, TtsEngine, StringComparison.OrdinalIgnoreCase))
            ?? "Auto";
        config.Tts.ChineseVoice = Qwen3TtsEngine.NormalizeVoice(TtsChineseVoice, Language.Chinese);
        config.Tts.EnglishVoice = Qwen3TtsEngine.NormalizeVoice(TtsEnglishVoice, Language.English);
        config.Tts.JapaneseVoice = Qwen3TtsEngine.NormalizeVoice(TtsJapaneseVoice, Language.Japanese);
        config.Tts.ModelDir = TtsModelDir.Trim();
        config.Tts.SpeakerId = TtsSpeakerId;
        config.Tts.Speed = TtsSpeed;
        config.Tts.Volume = TtsVolume;
        config.Ocr.Engine = OcrEngines.FirstOrDefault(e => string.Equals(e, OcrEngine, StringComparison.OrdinalIgnoreCase)) ?? "RapidOcr";
        config.Ocr.ModelDir = OcrModelDir.Trim();
        config.Ocr.AutoMergeLines = OcrAutoMergeLines;
    }

    /// <summary>解析用户输入的整数（允许首尾空白与千位分隔符）。</summary>
    public static bool TryParseInt(string? text, out int value)
    {
        if (double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d)
            && double.IsFinite(d) && d is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)d;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>解析用户输入的小数：先按不区分区域的小数点，再按当前系统区域设置。</summary>
    public static bool TryParseDouble(string? text, out double value)
    {
        const NumberStyles style = NumberStyles.Float | NumberStyles.AllowThousands;
        if (double.TryParse(text, style, CultureInfo.InvariantCulture, out value)
            || double.TryParse(text, style, CultureInfo.CurrentCulture, out value))
        {
            return double.IsFinite(value);
        }

        value = 0;
        return false;
    }

    private static string NormalizeTtsEngineForUi(string? raw)
    {
        string trimmed = raw?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, "Qwen3", StringComparison.OrdinalIgnoreCase))
        {
            return "Qwen3";
        }

        if (string.Equals(trimmed, "Lightweight", StringComparison.OrdinalIgnoreCase)
            || LegacyTtsEngines.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            return "Lightweight";
        }

        return "Auto";
    }

    private static void CheckRange(List<SettingsError> errors, string field, string label, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add(new SettingsError(field, $"{label}须在 {min} ~ {max} 之间"));
        }
    }
}
