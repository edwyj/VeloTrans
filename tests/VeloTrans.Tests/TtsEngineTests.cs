using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Tts;
using Xunit;

namespace VeloTrans.Tests;

public class SentenceSplitterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t  ")]
    public void Split_EmptyOrWhitespace_ReturnsEmpty(string? text)
    {
        Assert.Empty(SentenceSplitter.Split(text));
    }

    [Fact]
    public void Split_SingleSentence_ReturnsTrimmed()
    {
        Assert.Equal(["Hello world."], SentenceSplitter.Split("  Hello world.  "));
    }

    [Fact]
    public void Split_ChinesePunctuation_SplitsAndKeepsEnder()
    {
        IReadOnlyList<string> parts = SentenceSplitter.Split("今天天气很好。你吃饭了吗？太棒了！");
        Assert.Equal(["今天天气很好。", "你吃饭了吗？", "太棒了！"], parts);
    }

    [Fact]
    public void Split_EnglishPunctuation_PreservesDecimalsAndSplitsSentences()
    {
        IReadOnlyList<string> parts = SentenceSplitter.Split("Pi is 3.14 today. Is that true? Yes!");
        Assert.Equal(["Pi is 3.14 today.", "Is that true?", "Yes!"], parts);
    }

    [Fact]
    public void Split_JapanesePunctuation_SplitsAndKeepsClosers()
    {
        IReadOnlyList<string> parts = SentenceSplitter.Split("「今日はいい天気ですね。」明日も晴れですか？");
        Assert.Equal(["「今日はいい天気ですね。」", "明日も晴れですか？"], parts);
    }

    [Fact]
    public void Split_Newlines_SplitParagraphs()
    {
        IReadOnlyList<string> parts = SentenceSplitter.Split("第一行\r\n\r\n第二行\n第三行");
        Assert.Equal(["第一行", "第二行", "第三行"], parts);
    }

    [Fact]
    public void Split_LongClauseWithoutEnder_SplitsAtSoftSeparator()
    {
        string clause = string.Join("，", Enumerable.Repeat("这是一段非常长的子句内容", 15));
        Assert.True(clause.Length > SentenceSplitter.MaxSentenceLength);

        IReadOnlyList<string> parts = SentenceSplitter.Split(clause);
        Assert.True(parts.Count >= 2);
        Assert.All(parts, p => Assert.False(string.IsNullOrWhiteSpace(p)));
        Assert.All(parts, p => Assert.True(p.Length <= SentenceSplitter.MaxSentenceLength));
    }
}

public class SupertonicTtsEngineTests
{
    private static string? FindModelDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "runtime", "models", "tts", "supertonic-3-tts-int8");
            if (File.Exists(Path.Combine(candidate, "tts.json")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    [Fact]
    public async Task SynthesizeToSamplesAsync_MissingModelDir_ThrowsFileNotFoundException()
    {
        AppConfig config = AppConfig.CreateDefault();
        config.Tts.ModelDir = Path.Combine(Path.GetTempPath(), $"velotrans-missing-tts-{Guid.NewGuid():N}");

        await using var engine = new SupertonicTtsEngine(config);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            engine.SynthesizeToSamplesAsync("Hello", Language.English));
        Assert.False(engine.IsLoaded);
    }

    [Fact]
    public async Task SynthesizeToSamplesAsync_AllLanguages_ProduceNonSilentAudioAndCleanDispose()
    {
        string? modelDir = FindModelDir();
        Assert.NotNull(modelDir);

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.ModelDir = modelDir!;
        config.Tts.IdleTimeoutSeconds = 300;

        var engine = new SupertonicTtsEngine(config, TimeSpan.FromSeconds(1));
        Assert.False(engine.IsLoaded);

        try
        {
            (Language Lang, string Text)[] cases =
            [
                (Language.Chinese, "今天天气很好。"),
                (Language.English, "Hello, world!"),
                (Language.Japanese, "今日はいい天気ですね。"),
            ];

            foreach ((Language lang, string text) in cases)
            {
                TtsAudioClip clip = await engine.SynthesizeToSamplesAsync(text, lang);
                Assert.True(clip.SampleRate > 0, $"{lang}: invalid sample rate {clip.SampleRate}");
                Assert.True(clip.Samples.Length > 1000, $"{lang}: too few samples {clip.Samples.Length}");
                float peak = clip.Samples.Max(Math.Abs);
                Assert.True(peak > 0.01f, $"{lang}: audio appears silent (peak={peak})");
            }

            Assert.True(engine.IsLoaded);

            await engine.ReleaseAsync();
            Assert.False(engine.IsLoaded);
        }
        finally
        {
            Task disposeTask = engine.DisposeAsync().AsTask();
            Task completed = await Task.WhenAny(disposeTask, Task.Delay(3000));
            Assert.True(ReferenceEquals(completed, disposeTask), "DisposeAsync timed out (possible IdleLoopAsync deadlock).");
            await disposeTask;
        }
    }
}
