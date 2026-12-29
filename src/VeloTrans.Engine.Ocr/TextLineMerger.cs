using System.Text;

namespace VeloTrans.Engine.Ocr;

/// <summary>一条带物理包围盒（像素）的 OCR 文本行。</summary>
public sealed record OcrTextLine(string Text, float Left, float Top, float Right, float Bottom)
{
    public float Height => Math.Max(1f, Bottom - Top);
}

/// <summary>
/// 纯静态段落换行合并器：把 PDF / OCR 产生的断行还原成自然段落。
/// 规则：
/// - 垂直间距过大、或前一行以句末标点结尾、或显著缩进时保留段落换行；
/// - 英文连字符断词（trans- / lation）直接拼接并去掉连字符；
/// - 边界任一侧为中日文字符 / 假名 / 全角标点时不插空格；其余情况（拉丁 / 数字）插单个空格。
/// </summary>
public static class TextLineMerger
{
    private const float ParagraphGapFactor = 0.65f;
    private const float IndentFactor = 1.2f;
    private const float SameLineOverlapRatio = 0.5f;
    private const string StrongEnders = "。！？.!?…：:";

    /// <summary>按包围盒排序并把 OCR 文本行合并成自然段落。</summary>
    public static string MergeLines(IReadOnlyList<OcrTextLine>? lines)
    {
        if (lines is null || lines.Count == 0)
        {
            return string.Empty;
        }

        List<OcrTextLine> valid = lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .Select(l => l with { Text = l.Text.Trim() })
            .ToList();

        if (valid.Count == 0)
        {
            return string.Empty;
        }

        float medianHeight = ComputeMedianHeight(valid);
        List<OcrTextLine> ordered = SortReadingOrder(valid, medianHeight);

        var sb = new StringBuilder();
        OcrTextLine prev = ordered[0];
        sb.Append(prev.Text);

        for (int i = 1; i < ordered.Count; i++)
        {
            OcrTextLine cur = ordered[i];
            float gap = cur.Top - prev.Bottom;
            float indent = cur.Left - prev.Left;

            bool isNewParagraph =
                gap > medianHeight * ParagraphGapFactor
                || EndsWithStrongTerminator(prev.Text)
                || (indent > medianHeight * IndentFactor && prev.Right < cur.Right);

            if (isNewParagraph)
            {
                sb.Append(gap > medianHeight * ParagraphGapFactor ? "\n\n" : "\n");
                sb.Append(cur.Text);
            }
            else
            {
                AppendJoined(sb, cur.Text);
            }

            prev = cur;
        }

        return sb.ToString();
    }

    /// <summary>
    /// 合并纯文本里的多余换行（适用于已经拿到文本的 OCR 原文或 PDF 划词文本）。
    /// 空行（\n\n）始终视作段落分隔；段内单换行按标点、连字符与中日英间距规则合并。
    /// </summary>
    public static string MergePlainText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string normalized = rawText.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] rawLines = normalized.Split('\n');

        var result = new StringBuilder();
        var paragraph = new StringBuilder();
        bool pendingBlank = false;

        foreach (string rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (paragraph.Length > 0)
                {
                    result.Append(paragraph);
                    paragraph.Clear();
                    pendingBlank = true;
                }

                continue;
            }

            if (pendingBlank && result.Length > 0)
            {
                result.Append("\n\n");
                pendingBlank = false;
            }

            if (paragraph.Length == 0)
            {
                paragraph.Append(line);
                continue;
            }

            if (EndsWithStrongTerminator(paragraph))
            {
                result.Append(paragraph);
                result.Append('\n');
                paragraph.Clear();
                paragraph.Append(line);
            }
            else
            {
                AppendJoined(paragraph, line);
            }
        }

        if (paragraph.Length > 0)
        {
            result.Append(paragraph);
        }

        return result.ToString();
    }

    private static float ComputeMedianHeight(List<OcrTextLine> lines)
    {
        float[] heights = lines.Select(l => l.Height).Order().ToArray();
        int mid = heights.Length / 2;
        return heights.Length % 2 == 1 ? heights[mid] : (heights[mid - 1] + heights[mid]) * 0.5f;
    }

    private static List<OcrTextLine> SortReadingOrder(List<OcrTextLine> lines, float medianHeight)
    {
        // 先按 Top 排序，再把垂直重叠度高的行归为同一视觉行并按 Left 排序。
        List<OcrTextLine> byTop = lines.OrderBy(l => l.Top).ThenBy(l => l.Left).ToList();
        List<OcrTextLine> result = new(byTop.Count);
        List<OcrTextLine> row = [byTop[0]];
        float rowCenterY = (byTop[0].Top + byTop[0].Bottom) * 0.5f;

        for (int i = 1; i < byTop.Count; i++)
        {
            OcrTextLine cur = byTop[i];
            float centerY = (cur.Top + cur.Bottom) * 0.5f;
            if (Math.Abs(centerY - rowCenterY) <= medianHeight * SameLineOverlapRatio)
            {
                row.Add(cur);
            }
            else
            {
                result.AddRange(row.OrderBy(l => l.Left));
                row.Clear();
                row.Add(cur);
                rowCenterY = centerY;
            }
        }

        result.AddRange(row.OrderBy(l => l.Left));
        return result;
    }

    private static void AppendJoined(StringBuilder target, string next)
    {
        if (target.Length == 0)
        {
            target.Append(next);
            return;
        }

        char last = target[^1];
        char first = next[0];

        // 英文连字符断词：trans- + lation -> translation
        if (last == '-' && target.Length >= 2 && IsAsciiLetter(target[^2]) && IsAsciiLetter(first))
        {
            target.Length -= 1;
            target.Append(next);
            return;
        }

        if (IsCjkOrFullwidth(last) || IsCjkOrFullwidth(first))
        {
            target.Append(next);
            return;
        }

        target.Append(' ');
        target.Append(next);
    }

    private static bool EndsWithStrongTerminator(string text)
        => text.Length > 0 && StrongEnders.IndexOf(text[^1]) >= 0;

    private static bool EndsWithStrongTerminator(StringBuilder text)
        => text.Length > 0 && StrongEnders.IndexOf(text[^1]) >= 0;

    private static bool IsAsciiLetter(char c)
        => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsCjkOrFullwidth(char c)
        => c is (>= '\u3000' and <= '\u303F') // CJK 标点
            or (>= '\u3040' and <= '\u30FF')  // 平假名 / 片假名
            or (>= '\u3400' and <= '\u4DBF')  // CJK 扩展 A
            or (>= '\u4E00' and <= '\u9FFF')  // CJK 统一表意文字
            or (>= '\uFF00' and <= '\uFFEF'); // 全角标点 / 片假名
}
