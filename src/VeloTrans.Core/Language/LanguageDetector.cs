using System.Text.RegularExpressions;

// 注意：命名空间不能叫 VeloTrans.Core.Language，否则与 VeloTrans.Core.Language 枚举同名冲突。
namespace VeloTrans.Core.Detection;

/// <summary>本地规则语种检测（无模型、&lt; 1 ms）。</summary>
public static partial class LanguageDetector
{
    [GeneratedRegex(@"[぀-ゟ゠-ヿ･-ﾟ]")]
    private static partial Regex KanaRegex();

    [GeneratedRegex(@"[一-鿿㐀-䶿]")]
    private static partial Regex CjkRegex();

    /// <summary>
    /// 检测文本语种：含假名 → 日语；否则含 CJK 汉字 → 中文；否则非空 → 英文；空白 → <see cref="Language.Auto"/>。
    /// </summary>
    public static Language Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Language.Auto;
        }

        if (KanaRegex().IsMatch(text))
        {
            return Language.Japanese;
        }

        if (CjkRegex().IsMatch(text))
        {
            return Language.Chinese;
        }

        return Language.English;
    }

    /// <summary>
    /// 推导目标语种。
    /// preferred 为 Auto：中文 → 英文，其余 → 中文。preferred 与源语种相同时翻转（中文 ↔ 英文，其余 → 中文）。
    /// </summary>
    public static Language ResolveTargetLanguage(Language detectedSource, Language preferredTarget)
    {
        if (preferredTarget == Language.Auto)
        {
            return detectedSource == Language.Chinese ? Language.English : Language.Chinese;
        }

        if (preferredTarget == detectedSource)
        {
            return detectedSource == Language.Chinese ? Language.English : Language.Chinese;
        }

        return preferredTarget;
    }
}
