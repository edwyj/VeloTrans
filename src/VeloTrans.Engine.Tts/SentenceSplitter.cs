using System.Text;

namespace VeloTrans.Engine.Tts;

/// <summary>纯静态分句器：把文本切成适合逐句合成的短句，不含任何引擎依赖。</summary>
public static class SentenceSplitter
{
    /// <summary>单个片段超过该长度且没有句末标点时，按逗号 / 顿号 / 空白做二次切分。</summary>
    public const int MaxSentenceLength = 120;

    private const string Enders = "。！？.!?…;；";
    private const string Closers = "”’」』）)]》〉】";
    private const string SoftSeparators = "，,、；;：: \t ";

    /// <summary>
    /// 按中 / 英 / 日句末标点切分（保留结尾标点，换行仅作分隔符），
    /// 超长且无句末标点的片段再温和地从中点附近的逗号 / 顿号 / 空白处切开；纯空白片段被过滤。
    /// </summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        List<string> result = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        StringBuilder current = new();
        int length = text.Length;
        for (int i = 0; i < length; i++)
        {
            char c = text[i];
            if (c is '\r' or '\n')
            {
                Flush(current, result);
                continue;
            }

            if (IsEnder(c))
            {
                // 小数点（3.14）、版本号（1.2.3）不是句末。
                if (c == '.' && i > 0 && i + 1 < length && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1]))
                {
                    current.Append(c);
                    continue;
                }

                // 连续标点（“？！”“……”）与紧跟的后引号 / 后括号归入本句。
                while (i < length && (IsEnder(text[i]) || IsCloser(text[i])))
                {
                    current.Append(text[i++]);
                }

                i--;
                Flush(current, result);
                continue;
            }

            current.Append(c);
        }

        Flush(current, result);
        return result;
    }

    private static bool IsEnder(char c) => Enders.IndexOf(c) >= 0;

    private static bool IsCloser(char c) => Closers.IndexOf(c) >= 0;

    private static void Flush(StringBuilder current, List<string> result)
    {
        if (current.Length > 0)
        {
            SoftSplit(current.ToString(), result);
            current.Clear();
        }
    }

    /// <summary>调用方持有文本非空。过长时在最接近中点的软分隔符处切成两半，递归到每段不超过 <see cref="MaxSentenceLength"/>。</summary>
    private static void SoftSplit(string piece, List<string> result)
    {
        string trimmed = piece.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (trimmed.Length <= MaxSentenceLength)
        {
            result.Add(trimmed);
            return;
        }

        int middle = trimmed.Length / 2;
        int best = -1;
        int bestDistance = int.MaxValue;
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (SoftSeparators.IndexOf(trimmed[i]) < 0)
            {
                continue;
            }

            int distance = Math.Abs(i - middle);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        if (best <= 0 || best >= trimmed.Length - 1)
        {
            // 没有可用的软分隔符：整段保留，交给引擎内部处理。
            result.Add(trimmed);
            return;
        }

        SoftSplit(trimmed[..best], result);
        SoftSplit(trimmed[(best + 1)..], result);
    }
}
