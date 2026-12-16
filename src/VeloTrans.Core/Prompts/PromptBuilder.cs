using VeloTrans.Core.Detection;

namespace VeloTrans.Core.Prompts;

/// <summary>Hy-MT3 翻译 Prompt 拼装（无 System Prompt，作为单条 user 消息走 /v1/chat/completions，由内嵌 chat_template 包装）。</summary>
public static class PromptBuilder
{
    private const string ChineseTemplate = "将以下文本翻译为{0}，注意只需要输出翻译后的结果，不要额外解释：\n{1}";
    private const string EnglishTemplate = "Translate the following segment into {0}, without additional explanation.\n{1}";

    /// <summary>
    /// 构造 Prompt。涉及中文（源或目标为中文）用中文模板与目标语种中文名，其余（如英 ↔ 日）用英文模板与英文名。
    /// </summary>
    /// <exception cref="ArgumentException">source 或 target 为 <see cref="Language.Auto"/>。</exception>
    public static string BuildPrompt(string sourceText, Language source, Language target)
    {
        if (source == Language.Auto || target == Language.Auto)
        {
            throw new ArgumentException("源语种与目标语种不能为 Auto，请先检测 / 推导具体语种。", nameof(source));
        }

        string targetName = GetTargetName(target, chinese: source == Language.Chinese || target == Language.Chinese);
        string template = source == Language.Chinese || target == Language.Chinese ? ChineseTemplate : EnglishTemplate;
        return string.Format(template, targetName, sourceText);
    }

    /// <summary>由 <see cref="TranslationRequest"/> 构造 Prompt（Auto 语种会先经本地规则检测与推导）。</summary>
    public static string BuildPrompt(TranslationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Language source = request.SourceLanguage == Language.Auto
            ? LanguageDetector.Detect(request.SourceText)
            : request.SourceLanguage;
        if (source == Language.Auto)
        {
            throw new ArgumentException("原文为空白且未指定源语种，无法构造 Prompt。", nameof(request));
        }

        Language target = request.TargetLanguage == Language.Auto
            ? LanguageDetector.ResolveTargetLanguage(source, Language.Auto)
            : request.TargetLanguage;

        return BuildPrompt(request.SourceText, source, target);
    }

    /// <summary>目标语种的中文名（Chinese → 中文，English → 英文，Japanese → 日文）。</summary>
    public static string GetChineseName(Language language) => GetTargetName(language, chinese: true);

    /// <summary>目标语种的英文名（Chinese → Chinese，English → English，Japanese → Japanese）。</summary>
    public static string GetEnglishName(Language language) => GetTargetName(language, chinese: false);

    /// <summary>按原文字符数动态估算 n_predict 上限，防止小模型偶发复读死循环。</summary>
    public static int EstimateMaxTokens(string? sourceText)
    {
        int length = sourceText?.Length ?? 0;
        return Math.Clamp(length * 3, 256, 2048);
    }

    private static string GetTargetName(Language language, bool chinese) => language switch
    {
        Language.Chinese => chinese ? "中文" : "Chinese",
        Language.English => chinese ? "英文" : "English",
        Language.Japanese => chinese ? "日文" : "Japanese",
        _ => throw new ArgumentException("目标语种不能为 Auto，请先推导具体语种。", nameof(language)),
    };
}
