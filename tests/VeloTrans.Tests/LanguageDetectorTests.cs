using VeloTrans.Core;
using VeloTrans.Core.Detection;
using Xunit;

namespace VeloTrans.Tests;

public class LanguageDetectorTests
{
    [Theory]
    [InlineData("今天天气很好", Language.Chinese)]
    [InlineData("机器翻译", Language.Chinese)]
    [InlineData("The quick brown fox jumps over the lazy dog.", Language.English)]
    [InlineData("Hello, world! 123", Language.English)]
    [InlineData("これは日本語のテキストです", Language.Japanese)]           // 纯平假名
    [InlineData("カタカナ", Language.Japanese)]                              // 纯片假名
    [InlineData("ｶﾀｶﾅ", Language.Japanese)]                                // 纯半角片假名
    [InlineData("東京都は今日雨です", Language.Japanese)]                     // 汉字 + 平假名
    [InlineData("機械学習モデルをロードする", Language.Japanese)]             // 汉字 + 片假名/平假名
    [InlineData("中文English混排", Language.Chinese)]                        // 中英混排，无假名
    [InlineData("VeloTrans 是一款离线翻译工具", Language.Chinese)]
    [InlineData("", Language.Auto)]
    [InlineData("   ", Language.Auto)]
    [InlineData("\t\r\n", Language.Auto)]
    public void Detect_ReturnsExpectedLanguage(string text, Language expected)
    {
        Assert.Equal(expected, LanguageDetector.Detect(text));
    }

    [Fact]
    public void Detect_Null_ReturnsAuto()
    {
        Assert.Equal(Language.Auto, LanguageDetector.Detect(null));
    }

    [Fact]
    public void Detect_KanaWinsOverHan()
    {
        // 同时含汉字与假名时必须判为日文，而非中文
        Assert.Equal(Language.Japanese, LanguageDetector.Detect("中国語を勉強します"));
    }

    [Fact]
    public void Detect_DoesNotTreatPunctuationOrLatinAsChinese()
    {
        Assert.Equal(Language.English, LanguageDetector.Detect("Hello, 「世界」...!".Replace("世界", "world")));
        Assert.Equal(Language.English, LanguageDetector.Detect("—「」…、。！？"));
    }

    [Theory]
    [InlineData(Language.Chinese, Language.Auto, Language.English)]
    [InlineData(Language.English, Language.Auto, Language.Chinese)]
    [InlineData(Language.Japanese, Language.Auto, Language.Chinese)]
    [InlineData(Language.Auto, Language.Auto, Language.Chinese)]
    [InlineData(Language.Chinese, Language.English, Language.English)]
    [InlineData(Language.English, Language.Chinese, Language.Chinese)]
    [InlineData(Language.Japanese, Language.English, Language.English)]
    [InlineData(Language.Chinese, Language.Chinese, Language.English)]   // 同语种翻转
    [InlineData(Language.English, Language.English, Language.Chinese)]   // 同语种翻转
    [InlineData(Language.Japanese, Language.Japanese, Language.Chinese)] // 同语种翻转
    public void ResolveTargetLanguage_ReturnsExpected(Language source, Language preferred, Language expected)
    {
        Assert.Equal(expected, LanguageDetector.ResolveTargetLanguage(source, preferred));
    }
}
