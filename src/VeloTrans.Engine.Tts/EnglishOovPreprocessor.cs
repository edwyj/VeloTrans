using System.Text;
using System.Text.RegularExpressions;
using VeloTrans.Core;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 英文 OOV（词典外词）离线兜底预处理器：
/// 1. 处理含符号的常见技术词（C++、C#、.NET、Node.js、Wi-Fi、CI/CD 等）；
/// 2. 在纯英文文本中展开整数/年份/小数为英文读法，防止 <c>number-zh.fst</c> 把英文数字读成中文；
/// 3. 对未命中英文词典的缩写、驼峰词、字母数字混合词、复合词与生词进行拆分或逐字母拼读，
///    确保 Kokoro/Matcha 词典查表模式下不发生整词跳过。
/// </summary>
internal sealed partial class EnglishOovPreprocessor
{
    private static readonly HashSet<string> CommonTwoLetterWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai", "io", "os", "go", "ui", "ux", "db", "js", "ts", "py",
        "ml", "dl", "rl", "vr", "ar", "xr", "ip", "id", "ok", "in",
        "on", "up", "to", "by", "at", "of", "or", "as", "is", "it",
        "no", "so", "we", "my", "me", "he", "be", "do", "re", "un",
        "de", "co", "ex", "op", "ad", "am", "an",
    };

    private static readonly (Regex Pattern, string Replacement)[] SymbolReplacements =
    [
        (new Regex(@"(?<![A-Za-z0-9])C\+\+(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "C plus plus"),
        (new Regex(@"(?<![A-Za-z0-9])C#(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "C sharp"),
        (new Regex(@"(?<![A-Za-z0-9])F#(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "F sharp"),
        (new Regex(@"(?<![A-Za-z0-9])\.NET(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "dot net"),
        (new Regex(@"(?<![A-Za-z0-9])Node\.js(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nodejs"),
        (new Regex(@"(?<![A-Za-z0-9])Next\.js(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nextjs"),
        (new Regex(@"(?<![A-Za-z0-9])Vue\.js(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "vuejs"),
        (new Regex(@"(?<![A-Za-z0-9])Nuxt\.js(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nuxtjs"),
        (new Regex(@"(?<![A-Za-z0-9])Wi-Fi(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "wifi"),
        (new Regex(@"(?<![A-Za-z0-9])CI/CD(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "C I C D"),
        (new Regex(@"(?<![A-Za-z0-9])TCP/IP(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "T C P I P"),
        (new Regex(@"(?<![A-Za-z0-9])UI/UX(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "U I U X"),
        (new Regex(@"(?<![A-Za-z0-9])I/O(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "I O"),
    ];

    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
        "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens =
    [
        "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety",
    ];

    private readonly IReadOnlySet<string> _knownWords;
    private readonly IReadOnlySet<string> _syllables;

    internal EnglishOovPreprocessor(IReadOnlySet<string> knownWords, IReadOnlySet<string>? syllables = null)
    {
        _knownWords = knownWords ?? throw new ArgumentNullException(nameof(knownWords));
        _syllables = syllables ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>查找随程序发布的补充英文技术词典路径；缺失时返回 null。</summary>
    internal static string? FindBundledTechLexiconPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "lexicon-tech-en.txt");
        return File.Exists(path) ? path : null;
    }

    /// <summary>查找随程序发布的英文音节音素表路径（<c>qq</c> 前缀）；缺失时返回 null。</summary>
    internal static string? FindBundledSyllableLexiconPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "lexicon-syllables-en.txt");
        return File.Exists(path) ? path : null;
    }

    /// <summary>从指定英文词典文件列表（及可选音节音素表）加载已知词条集合（忽略大小写）。</summary>
    internal static EnglishOovPreprocessor LoadFromFiles(
        IEnumerable<string> lexiconPaths,
        string? syllableLexiconPath = null)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in lexiconPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                int sep = line.IndexOfAny([' ', '\t']);
                if (sep > 0)
                {
                    words.Add(line[..sep]);
                }
            }
        }

        var syllables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(syllableLexiconPath) && File.Exists(syllableLexiconPath))
        {
            foreach (string line in File.ReadLines(syllableLexiconPath, Encoding.UTF8))
            {
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                int sep = line.IndexOfAny([' ', '\t']);
                if (sep > 2 && line.StartsWith("qq", StringComparison.OrdinalIgnoreCase))
                {
                    syllables.Add(line[2..sep]);
                }
            }
        }

        return new EnglishOovPreprocessor(words, syllables);
    }

    /// <summary>对输入文本做英文技术词与 OOV 预处理；保留中文/日文/标点与空白原样不动。</summary>
    public string Normalize(string text, Language resolvedLanguage)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string processed = text;
        foreach ((Regex pattern, string replacement) in SymbolReplacements)
        {
            processed = pattern.Replace(processed, replacement);
        }

        bool expandEnglishNumbers = resolvedLanguage == Language.English && !ContainsCjkOrKana(processed);
        return AsciiTokenRegex().Replace(processed, match => ResolveToken(match.Value, expandEnglishNumbers));
    }

    private string ResolveToken(string token, bool expandEnglishNumbers)
    {
        if (token.Length == 0)
        {
            return token;
        }

        if (_knownWords.Contains(token))
        {
            return token;
        }

        if (IsDecimalNumber(token))
        {
            return expandEnglishNumbers ? DecimalToEnglishWords(token) : token;
        }

        if (IsDigitsOnly(token))
        {
            return expandEnglishNumbers ? IntegerToEnglishWords(token) : token;
        }

        // 先按 - / _、驼峰、字母数字边界拆分；例如 Hy-MT3-1.8B-Q4_K_M、RapidOcrNet、RTX5060、FP32。
        List<string> segments = SplitCompositeSegments(token);
        if (segments.Count > 1)
        {
            var resolved = new List<string>(segments.Count);
            foreach (string seg in segments)
            {
                string part = ResolveToken(seg, expandEnglishNumbers);
                if (part.Length > 0)
                {
                    resolved.Add(part);
                }
            }

            return string.Join(' ', resolved);
        }

        // 所有格 's / ’s 兜底：若整词未登录，提取词干递归解析。
        if (token.Length > 2 && (token.EndsWith("'s", StringComparison.OrdinalIgnoreCase)
                                 || token.EndsWith("’s", StringComparison.OrdinalIgnoreCase)))
        {
            string stem = token[..^2];
            string resolvedStem = ResolveToken(stem, expandEnglishNumbers);
            return resolvedStem;
        }

        if (!IsAsciiLettersOnly(token))
        {
            return token;
        }

        // a. 短全大写缩写或无元音短词 → 逐字母拼读。
        if (token.Length is >= 2 and <= 5 && (IsAllUpper(token) || !HasVowel(token)))
        {
            return SpellOutLetters(token);
        }

        // b. 严格复合词动态规划拆分（每段 ≥ 3 字母，或位于常见 2 字母词白名单内）。
        if (TrySegmentStrict(token, out List<string> strictParts))
        {
            return string.Join(' ', strictParts);
        }

        // c. 常见英文屈折词尾回退（-ies, -es, -s, -ing, -ed）。
        if (TryFindInflectionStem(token, out string? stemHit))
        {
            return stemHit!;
        }

        // d. 可读专有名词 / 品牌名的音节级读音猜测（例如 Martel -> mar qqtel、Lumina -> qqlu qqmi qqna）。
        if (_syllables.Count > 0
            && token.Length >= 3
            && HasVowel(token)
            && TrySegmentPhoneticSyllables(token, out List<string> syllableParts))
        {
            return string.Join(' ', syllableParts);
        }

        // e. 终极兜底：长度 ≤ 6 逐字母拼读；> 6 使用宽容 DP 拆分为词典已知片段。
        if (token.Length <= 6)
        {
            return SpellOutLetters(token);
        }

        return SegmentLenient(token);
    }

    private List<string> SplitCompositeSegments(string token)
    {
        var result = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length > 0)
            {
                result.Add(current.ToString());
                current.Clear();
            }
        }

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c is '-' or '_' or '\'' or '’')
            {
                // 保留词内撇号（如 don't / let's / O'Brien）作为整体，仅对末尾 's 在外层处理。
                if (c is '\'' or '’')
                {
                    current.Append(c);
                    continue;
                }

                Flush();
                continue;
            }

            if (c == '.')
            {
                bool prevDigit = i > 0 && char.IsAsciiDigit(token[i - 1]);
                bool nextDigit = i + 1 < token.Length && char.IsAsciiDigit(token[i + 1]);
                bool singleDot = token.IndexOf('.') == token.LastIndexOf('.');
                if (prevDigit && nextDigit && singleDot)
                {
                    current.Append(c);
                    continue;
                }

                Flush();
                continue;
            }

            if (current.Length > 0)
            {
                char prev = token[i - 1];
                bool prevLetter = char.IsAsciiLetter(prev);
                bool currLetter = char.IsAsciiLetter(c);
                bool prevDigit = char.IsAsciiDigit(prev);
                bool currDigit = char.IsAsciiDigit(c);

                // 字母与数字边界（MT3 → MT|3, 1080p → 1080|p）。
                if ((prevLetter && currDigit) || (prevDigit && currLetter))
                {
                    Flush();
                }
                // 驼峰边界：aB → a|B，或 ABc → A|Bc（仅当前后都是字母）。
                else if (prevLetter && currLetter)
                {
                    if (char.IsAsciiLetterLower(prev) && char.IsAsciiLetterUpper(c))
                    {
                        Flush();
                    }
                    else if (char.IsAsciiLetterUpper(prev)
                             && char.IsAsciiLetterUpper(c)
                             && i + 1 < token.Length
                             && char.IsAsciiLetterLower(token[i + 1]))
                    {
                        Flush();
                    }
                }
            }

            current.Append(c);
        }

        Flush();
        return result;
    }

    private bool TrySegmentStrict(string word, out List<string> parts)
    {
        int n = word.Length;
        var dpCount = new int[n + 1];
        var dpScore = new int[n + 1];
        var dpPrev = new int[n + 1];
        const int inf = int.MaxValue / 4;

        for (int i = 1; i <= n; i++)
        {
            dpCount[i] = inf;
            dpScore[i] = -1;
            dpPrev[i] = -1;
        }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (dpCount[j] == inf)
                {
                    continue;
                }

                int len = i - j;
                if (len < 2)
                {
                    continue;
                }

                string slice = word[j..i];
                if (len == 2 && !CommonTwoLetterWords.Contains(slice))
                {
                    continue;
                }

                if (!_knownWords.Contains(slice))
                {
                    continue;
                }

                int candCount = dpCount[j] + 1;
                int candScore = dpScore[j] + len * len;
                if (candCount < dpCount[i] || (candCount == dpCount[i] && candScore > dpScore[i]))
                {
                    dpCount[i] = candCount;
                    dpScore[i] = candScore;
                    dpPrev[i] = j;
                }
            }
        }

        if (dpCount[n] == inf || dpCount[n] <= 1)
        {
            parts = [];
            return false;
        }

        parts = Reconstruct(word, dpPrev);
        return true;
    }

    /// <summary>
    /// 使用真实词 + <c>qq</c> 前缀音节表做最小代价切分，让可读专名按音节连读而非逐字母拼读。
    /// 若最佳切分全由单字母组成，则返回 false 退回逐字母拼读。
    /// </summary>
    private bool TrySegmentPhoneticSyllables(string word, out List<string> outputTokens)
    {
        string lower = word.ToLowerInvariant();
        int n = lower.Length;
        var dpCost = new int[n + 1];
        var dpPrev = new int[n + 1];
        var dpIsSyllable = new bool[n + 1];
        const int inf = int.MaxValue / 4;

        for (int i = 1; i <= n; i++)
        {
            dpCost[i] = inf;
            dpPrev[i] = -1;
        }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (dpCost[j] == inf)
                {
                    continue;
                }

                int len = i - j;
                string slice = lower[j..i];

                // 优先尝试真实词（仅允许 >= 3 或常见 2 字母词，避免把 mi/na 等缩写当真实词误读）。
                if (len >= 3 || (len == 2 && CommonTwoLetterWords.Contains(slice)))
                {
                    if (_knownWords.Contains(slice))
                    {
                        int wordCost = len >= 4 ? 12 : (len == 3 ? 18 : 28);
                        int cand = dpCost[j] + wordCost;
                        if (cand < dpCost[i])
                        {
                            dpCost[i] = cand;
                            dpPrev[i] = j;
                            dpIsSyllable[i] = false;
                        }
                    }
                }

                if (_syllables.Contains(slice))
                {
                    int sylCost = len >= 4 ? 16 : (len == 3 ? 22 : (len == 2 ? 30 : 65));
                    int cand = dpCost[j] + sylCost;
                    if (cand < dpCost[i])
                    {
                        dpCost[i] = cand;
                        dpPrev[i] = j;
                        dpIsSyllable[i] = true;
                    }
                }
            }
        }

        if (dpCost[n] == inf)
        {
            outputTokens = [];
            return false;
        }

        var tokens = new List<string>();
        int maxRawLen = 0;
        int cur = n;
        while (cur > 0)
        {
            int p = dpPrev[cur];
            string slice = lower[p..cur];
            if (slice.Length > maxRawLen)
            {
                maxRawLen = slice.Length;
            }

            tokens.Add(dpIsSyllable[cur] ? "qq" + slice : slice);
            cur = p;
        }

        if (maxRawLen < 2)
        {
            outputTokens = [];
            return false;
        }

        tokens.Reverse();
        outputTokens = tokens;
        return true;
    }

    private string SegmentLenient(string word)
    {
        int n = word.Length;
        var dpCost = new int[n + 1];
        var dpPrev = new int[n + 1];
        const int inf = int.MaxValue / 4;

        for (int i = 1; i <= n; i++)
        {
            dpCost[i] = inf;
            dpPrev[i] = -1;
        }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (dpCost[j] == inf)
                {
                    continue;
                }

                int len = i - j;
                string slice = word[j..i];
                int stepCost;
                if (len == 1)
                {
                    // 单字母允许兜底但惩罚较高，尽量优先匹配更长词根。
                    stepCost = 200;
                }
                else if (_knownWords.Contains(slice))
                {
                    stepCost = 10 + Math.Max(0, 6 - len);
                }
                else
                {
                    continue;
                }

                int cand = dpCost[j] + stepCost;
                if (cand < dpCost[i])
                {
                    dpCost[i] = cand;
                    dpPrev[i] = j;
                }
            }
        }

        if (dpCost[n] == inf)
        {
            return SpellOutLetters(word);
        }

        List<string> raw = Reconstruct(word, dpPrev);
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].Length == 1)
            {
                raw[i] = raw[i].ToUpperInvariant();
            }
        }

        return string.Join(' ', raw);
    }

    private static List<string> Reconstruct(string word, int[] prev)
    {
        var list = new List<string>();
        int cur = word.Length;
        while (cur > 0)
        {
            int p = prev[cur];
            list.Add(word[p..cur]);
            cur = p;
        }

        list.Reverse();
        return list;
    }

    private bool TryFindInflectionStem(string word, out string? stem)
    {
        string lower = word.ToLowerInvariant();

        if (lower.Length > 4 && lower.EndsWith("ies", StringComparison.Ordinal))
        {
            string cand = lower[..^3] + "y";
            if (_knownWords.Contains(cand))
            {
                stem = cand;
                return true;
            }
        }

        if (lower.Length > 3 && lower.EndsWith("es", StringComparison.Ordinal))
        {
            string cand = lower[..^2];
            if (_knownWords.Contains(cand))
            {
                stem = cand;
                return true;
            }
        }

        if (lower.Length > 2 && lower.EndsWith('s') && !lower.EndsWith("ss", StringComparison.Ordinal))
        {
            string cand = lower[..^1];
            if (_knownWords.Contains(cand))
            {
                stem = cand;
                return true;
            }
        }

        if (lower.Length > 4 && lower.EndsWith("ing", StringComparison.Ordinal))
        {
            string raw = lower[..^3];
            if (_knownWords.Contains(raw))
            {
                stem = raw;
                return true;
            }

            if (raw.Length >= 2 && raw[^1] == raw[^2] && _knownWords.Contains(raw[..^1]))
            {
                stem = raw[..^1];
                return true;
            }

            if (_knownWords.Contains(raw + "e"))
            {
                stem = raw + "e";
                return true;
            }
        }

        if (lower.Length > 3 && lower.EndsWith("ed", StringComparison.Ordinal))
        {
            string raw = lower[..^2];
            if (_knownWords.Contains(raw))
            {
                stem = raw;
                return true;
            }

            if (raw.Length >= 2 && raw[^1] == raw[^2] && _knownWords.Contains(raw[..^1]))
            {
                stem = raw[..^1];
                return true;
            }

            if (_knownWords.Contains(raw + "e"))
            {
                stem = raw + "e";
                return true;
            }
        }

        stem = null;
        return false;
    }

    private static string SpellOutLetters(string word)
    {
        var sb = new StringBuilder(word.Length * 2 - 1);
        for (int i = 0; i < word.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(char.ToUpperInvariant(word[i]));
        }

        return sb.ToString();
    }

    private static string DecimalToEnglishWords(string token)
    {
        int dot = token.IndexOf('.');
        string intPart = token[..dot];
        string fracPart = token[(dot + 1)..];
        var parts = new List<string> { IntegerToEnglishWords(intPart), "point" };
        foreach (char c in fracPart)
        {
            parts.Add(Ones[c - '0']);
        }

        return string.Join(' ', parts);
    }

    private static string IntegerToEnglishWords(string digits)
    {
        // 前导零或超过 6 位的长数字（如 ID / 端口号）逐位读出。
        if ((digits.Length > 1 && digits[0] == '0') || digits.Length > 6)
        {
            return string.Join(' ', digits.Select(c => Ones[c - '0']));
        }

        int value = int.Parse(digits);
        if (value is >= 1900 and <= 2099)
        {
            int hi = value / 100;
            int lo = value % 100;
            if (value == 2000)
            {
                return "two thousand";
            }

            if (lo == 0)
            {
                return $"{NumberBelow100(hi)} hundred";
            }

            if (lo < 10)
            {
                return value >= 2000
                    ? $"two thousand {Ones[lo]}"
                    : $"{NumberBelow100(hi)} oh {Ones[lo]}";
            }

            return $"{NumberBelow100(hi)} {NumberBelow100(lo)}";
        }

        return NumberToWords(value);
    }

    private static string NumberToWords(int n)
    {
        if (n < 20)
        {
            return Ones[n];
        }

        if (n < 100)
        {
            return NumberBelow100(n);
        }

        if (n < 1000)
        {
            int rem = n % 100;
            return rem == 0
                ? $"{Ones[n / 100]} hundred"
                : $"{Ones[n / 100]} hundred {NumberBelow100(rem)}";
        }

        int thousands = n / 1000;
        int rest = n % 1000;
        return rest == 0
            ? $"{NumberToWords(thousands)} thousand"
            : $"{NumberToWords(thousands)} thousand {NumberToWords(rest)}";
    }

    private static string NumberBelow100(int n)
    {
        if (n < 20)
        {
            return Ones[n];
        }

        int rem = n % 10;
        return rem == 0 ? Tens[n / 10] : $"{Tens[n / 10]} {Ones[rem]}";
    }

    private static bool IsDecimalNumber(string token)
    {
        int dot = token.IndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1 || token.IndexOf('.', dot + 1) >= 0)
        {
            return false;
        }

        return IsDigitsOnly(token.AsSpan(0, dot)) && IsDigitsOnly(token.AsSpan(dot + 1));
    }

    private static bool IsDigitsOnly(ReadOnlySpan<char> s)
    {
        if (s.Length == 0)
        {
            return false;
        }

        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiLettersOnly(string s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiLetter(c))
            {
                return false;
            }
        }

        return s.Length > 0;
    }

    private static bool IsAllUpper(string s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiLetterUpper(c))
            {
                return false;
            }
        }

        return s.Length > 0;
    }

    private static bool HasVowel(string s)
    {
        foreach (char c in s)
        {
            char l = char.ToLowerInvariant(c);
            if (l is 'a' or 'e' or 'i' or 'o' or 'u' or 'y')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsCjkOrKana(string text)
    {
        foreach (char c in text)
        {
            if (c is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF'))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"[A-Za-z0-9]+(?:[-_'’][A-Za-z0-9]+|\.\d+[A-Za-z0-9]*)*")]
    private static partial Regex AsciiTokenRegex();
}
