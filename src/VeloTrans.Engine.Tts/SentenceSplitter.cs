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

                // 列表序号（如 "1. 第一点"、"2. 第二点"）的点号不是句末，避免把序号拆成独立短句。
                if (c == '.' && IsListOrdinalDot(text, i))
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

    /// <summary>
    /// 流式首句短切：先按 <see cref="Split"/> 正常分句，再对过长的第一句在首个合理子句标点处
    /// （逗号 / 顿号 / 分号 / 冒号）切一刀，让第一声尽快出来；后续句子保持完整停顿韵律。
    /// </summary>
    public static IReadOnlyList<string> SplitForStreaming(string? text)
    {
        IReadOnlyList<string> sentences = Split(text);
        if (sentences.Count == 0)
        {
            return sentences;
        }

        string first = sentences[0];
        bool hasCjk = ContainsCjkOrKana(first);
        int triggerLength = hasCjk ? 32 : 80;
        int minLeadLength = hasCjk ? 10 : 28;
        if (first.Length <= triggerLength)
        {
            return sentences;
        }

        int splitIndex = -1;
        for (int i = minLeadLength; i < first.Length - 1; i++)
        {
            if (ClauseSeparators.IndexOf(first[i]) >= 0)
            {
                splitIndex = i;
                break;
            }
        }

        if (splitIndex < 0)
        {
            return sentences;
        }

        string lead = first[..(splitIndex + 1)].Trim();
        string tail = first[(splitIndex + 1)..].Trim();
        if (lead.Length == 0 || tail.Length == 0)
        {
            return sentences;
        }

        var result = new List<string>(sentences.Count + 1) { lead, tail };
        for (int i = 1; i < sentences.Count; i++)
        {
            result.Add(sentences[i]);
        }

        return result;
    }

    /// <summary>根据句尾标点推荐与下一句之间的自然停顿时长。</summary>
    public static TimeSpan RecommendedPauseAfter(string? sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence))
        {
            return TimeSpan.Zero;
        }

        ReadOnlySpan<char> trimmed = sentence.AsSpan().Trim();
        for (int i = trimmed.Length - 1; i >= 0; i--)
        {
            char c = trimmed[i];
            if (IsCloser(c))
            {
                continue;
            }

            if (ClauseSeparators.IndexOf(c) >= 0)
            {
                return TimeSpan.FromMilliseconds(75);
            }

            if (IsEnder(c))
            {
                return TimeSpan.FromMilliseconds(160);
            }

            break;
        }

        return TimeSpan.FromMilliseconds(110);
    }

    private const string ClauseSeparators = "，,、；;：:";
    private const string OrdinalPrecedingBoundary = "。！？!?;；，,、：:（([【「『";

    private static bool IsListOrdinalDot(string text, int dotIndex)
    {
        if (dotIndex <= 0 || dotIndex + 1 >= text.Length)
        {
            return false;
        }

        int pos = dotIndex - 1;
        int digitCount = 0;
        while (pos >= 0 && char.IsAsciiDigit(text[pos]))
        {
            digitCount++;
            pos--;
        }

        if (digitCount is < 1 or > 3)
        {
            return false;
        }

        while (pos >= 0 && text[pos] is ' ' or '\t')
        {
            pos--;
        }

        if (pos >= 0 && text[pos] is not ('\r' or '\n') && OrdinalPrecedingBoundary.IndexOf(text[pos]) < 0)
        {
            return false;
        }

        char next = text[dotIndex + 1];
        if (next is '.' or '\r' or '\n')
        {
            return false;
        }

        if (next is ' ' or '\t')
        {
            int after = dotIndex + 1;
            while (after < text.Length && text[after] is ' ' or '\t')
            {
                after++;
            }

            return after < text.Length && text[after] is not ('\r' or '\n');
        }

        return IsCjkOrKana(next);
    }

    private static bool IsCjkOrKana(char c)
        => c is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF');

    private static bool ContainsCjkOrKana(string text)
    {
        foreach (char c in text)
        {
            if (IsCjkOrKana(c))
            {
                return true;
            }
        }

        return false;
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
