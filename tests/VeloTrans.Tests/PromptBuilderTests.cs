using VeloTrans.Core;
using VeloTrans.Core.Prompts;
using Xunit;

namespace VeloTrans.Tests;

public class PromptBuilderTests
{
    private const string Text = "Hello, world!";

    [Theory]
    [InlineData(Language.Chinese, Language.English)]
    [InlineData(Language.Chinese, Language.Japanese)]
    [InlineData(Language.English, Language.Chinese)]
    [InlineData(Language.Japanese, Language.Chinese)]
    public void BuildPrompt_InvolvingChinese_UsesChineseTemplateWithChineseTargetName(Language source, Language target)
    {
        string expectedName = source == Language.Chinese
            ? (target == Language.English ? "英文" : "日文")
            : "中文";

        string prompt = PromptBuilder.BuildPrompt(Text, source, target);

        Assert.Equal($"将以下文本翻译为{expectedName}，注意只需要输出翻译后的结果，不要额外解释：\n{Text}", prompt);
    }

    [Theory]
    [InlineData(Language.English, Language.Japanese, "Japanese")]
    [InlineData(Language.Japanese, Language.English, "English")]
    public void BuildPrompt_NonChinesePair_UsesEnglishTemplate(Language source, Language target, string expectedName)
    {
        string prompt = PromptBuilder.BuildPrompt(Text, source, target);

        Assert.Equal($"Translate the following segment into {expectedName}, without additional explanation.\n{Text}", prompt);
    }

    [Theory]
    [InlineData(Language.Chinese, "中文", "Chinese")]
    [InlineData(Language.English, "英文", "English")]
    [InlineData(Language.Japanese, "日文", "Japanese")]
    public void LanguageNames_AreConsistent(Language language, string chinese, string english)
    {
        Assert.Equal(chinese, PromptBuilder.GetChineseName(language));
        Assert.Equal(english, PromptBuilder.GetEnglishName(language));
    }

    [Fact]
    public void BuildPrompt_AutoLanguage_Throws()
    {
        Assert.Throws<ArgumentException>(() => PromptBuilder.BuildPrompt(Text, Language.English, Language.Auto));
        Assert.Throws<ArgumentException>(() => PromptBuilder.BuildPrompt(Text, Language.Auto, Language.English));
    }

    [Fact]
    public void BuildPrompt_FromRequest_ResolvesAutoLanguages()
    {
        // 英文原文 → 默认目标中文
        Assert.Equal(
            $"将以下文本翻译为中文，注意只需要输出翻译后的结果，不要额外解释：\n{Text}",
            PromptBuilder.BuildPrompt(new TranslationRequest(Text)));

        // 中文原文 → 默认目标英文
        Assert.Equal(
            "将以下文本翻译为英文，注意只需要输出翻译后的结果，不要额外解释：\n你好",
            PromptBuilder.BuildPrompt(new TranslationRequest("你好")));

        // 日文原文，显式指定英文目标 → 英文模板
        Assert.Equal(
            "Translate the following segment into English, without additional explanation.\nこんにちは",
            PromptBuilder.BuildPrompt(new TranslationRequest("こんにちは", Language.Auto, Language.English)));
    }

    [Theory]
    [InlineData(0, 256)]          // 下界
    [InlineData(1, 256)]
    [InlineData(50, 256)]         // 150 → 夹到下界
    [InlineData(100, 300)]
    [InlineData(1000, 2048)]      // 恰好上界
    [InlineData(5000, 2048)]      // 上界
    public void EstimateMaxTokens_ClampsToExpectedRange(int length, int expected)
    {
        Assert.Equal(expected, PromptBuilder.EstimateMaxTokens(new string('a', length)));
    }

    [Fact]
    public void EstimateMaxTokens_Null_ReturnsLowerBound()
    {
        Assert.Equal(256, PromptBuilder.EstimateMaxTokens(null));
    }
}
