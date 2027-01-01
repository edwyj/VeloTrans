using System.Text;
using System.Text.RegularExpressions;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 中文 TTS 文本规范化器：在交给 sherpa-onnx 规则 FST 之前修正其已知短板
/// （列表序号点号、千分位逗号、百分比符号、多点版本号、数值/百分比区间、以及中数之间多余空格）。
/// </summary>
internal static partial class ChineseTextNormalizer
{
    private const string ChineseDigits = "零一二三四五六七八九";

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string result = ListOrdinalRegex().Replace(text, "$1$2、");
        result = ThousandsRegex().Replace(result, static m => m.Value.Replace(",", string.Empty));
        result = CjkBeforeDigitSpaceRegex().Replace(result, string.Empty);
        result = DigitBeforeCjkSpaceRegex().Replace(result, string.Empty);
        result = PercentageRegex().Replace(result, static m =>
            m.Groups[1].Success
                ? $"负百分之{m.Groups[2].Value}"
                : $"百分之{m.Groups[2].Value}");
        result = MultiDotVersionRegex().Replace(result, static m => ConvertVersionToChinese(m.Value));
        result = PercentageRangeRegex().Replace(result, "$1到$2");
        result = NumericRangeRegex().Replace(result, "$1到$2");
        return result;
    }

    private static string ConvertVersionToChinese(string version)
    {
        var sb = new StringBuilder(version.Length);
        foreach (char c in version)
        {
            if (char.IsAsciiDigit(c))
            {
                sb.Append(ChineseDigits[c - '0']);
            }
            else if (c == '.')
            {
                sb.Append('点');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"(?:^|(?<=[。！？!?;；，,、：:\r\n]))([ \t]*)(\d{1,3})\.(?=[ \t]*[\u4E00-\u9FFF]|[ \t]+\S)")]
    private static partial Regex ListOrdinalRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9,])(\d{1,3}(?:,\d{3})+(?:\.\d+)?)(?![A-Za-z0-9,])")]
    private static partial Regex ThousandsRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9.])(-)?(\d+(?:\.\d+)?)[ \t]*[%％]")]
    private static partial Regex PercentageRegex();

    [GeneratedRegex(@"(?<!\d)(\d+(?:\.\d+){2,})(?!\d)")]
    private static partial Regex MultiDotVersionRegex();

    [GeneratedRegex(@"(负?百分之\d+(?:\.\d+)?)[ \t]*[-–—~～][ \t]*(负?百分之\d+(?:\.\d+)?)")]
    private static partial Regex PercentageRangeRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9.\-–—~～])(\d+(?:\.\d+)?)[ \t]*[-–—~～][ \t]*(\d+(?:\.\d+)?)(?![A-Za-z0-9.\-–—~～])")]
    private static partial Regex NumericRangeRegex();

    [GeneratedRegex(@"(?<=[\u4E00-\u9FFF])[ \t]+(?=-?\d)")]
    private static partial Regex CjkBeforeDigitSpaceRegex();

    [GeneratedRegex(@"(?<=\d)(?<![A-Za-z][A-Za-z0-9]*)[ \t]+(?=[\u4E00-\u9FFF])")]
    private static partial Regex DigitBeforeCjkSpaceRegex();
}
