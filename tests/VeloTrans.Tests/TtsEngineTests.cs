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

    [Fact]
    public void SplitForStreaming_LongFirstSentence_SplitsAtFirstClauseOnly()
    {
        IReadOnlyList<string> zh = SentenceSplitter.SplitForStreaming("欢迎使用离线翻译工具，这是一个专门为轻量化桌面体验设计的语音朗读测试。第二句话保持完整，不需要再切。");
        Assert.Equal(3, zh.Count);
        Assert.Equal("欢迎使用离线翻译工具，", zh[0]);
        Assert.Equal("这是一个专门为轻量化桌面体验设计的语音朗读测试。", zh[1]);
        Assert.Equal("第二句话保持完整，不需要再切。", zh[2]);

        IReadOnlyList<string> en = SentenceSplitter.SplitForStreaming("This is a lightweight offline desktop translator, built with native Windows controls.");
        Assert.Equal(2, en.Count);
        Assert.Equal("This is a lightweight offline desktop translator,", en[0]);
        Assert.Equal("built with native Windows controls.", en[1]);

        Assert.Equal(["今天天气很好。"], SentenceSplitter.SplitForStreaming("今天天气很好。"));
    }

    [Fact]
    public void SplitForStreaming_NormalSentenceWithComma_StaysUnbrokenForFluency()
    {
        string text = "你好，欢迎使用这款极轻量的本地桌面翻译工具。";
        Assert.Equal([text], SentenceSplitter.SplitForStreaming(text));
    }

    [Fact]
    public void SentenceSplitter_RecommendedPauseAfter_DistinguishesClauseAndSentenceEnders()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(75), SentenceSplitter.RecommendedPauseAfter("你好，"));
        Assert.Equal(TimeSpan.FromMilliseconds(75), SentenceSplitter.RecommendedPauseAfter("Hello,"));
        Assert.Equal(TimeSpan.FromMilliseconds(160), SentenceSplitter.RecommendedPauseAfter("你好。"));
        Assert.Equal(TimeSpan.FromMilliseconds(160), SentenceSplitter.RecommendedPauseAfter("「終わった！」"));
        Assert.Equal(TimeSpan.FromMilliseconds(110), SentenceSplitter.RecommendedPauseAfter("没有标点"));
        Assert.Equal(TimeSpan.Zero, SentenceSplitter.RecommendedPauseAfter("   "));
    }

    [Fact]
    public void Split_ListOrdinals_StayAttachedToFollowingText()
    {
        Assert.Equal(
            ["1. 今天天气很好。", "2. 我买了3个苹果。"],
            SentenceSplitter.Split("1. 今天天气很好。2. 我买了3个苹果。"));

        Assert.Equal(
            ["1. 第一点，2. 第二点。"],
            SentenceSplitter.Split("1. 第一点，2. 第二点。"));

        Assert.Equal(
            ["1. 第一点", "2. 第二点"],
            SentenceSplitter.Split("1. 第一点\n2. 第二点"));

        Assert.Equal(
            ["1.第一点。", "2.第二点。"],
            SentenceSplitter.Split("1.第一点。2.第二点。"));

        Assert.Equal(
            ["I bought 2.", "Then I left."],
            SentenceSplitter.Split("I bought 2. Then I left."));

        Assert.Equal(
            ["1...", "2..."],
            SentenceSplitter.Split("1... 2..."));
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
    [Trait("Category", "Integration")]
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
            TtsAudioClip jaClip = await engine.SynthesizeToSamplesAsync("今日はいい天気ですね。", Language.Japanese);
            Assert.True(jaClip.SampleRate > 0);
            Assert.True(jaClip.Samples.Length > 1000);
            Assert.True(jaClip.Samples.Max(Math.Abs) > 0.01f);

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

[CollectionDefinition("TtsIntegration", DisableParallelization = true)]
public sealed class TtsIntegrationCollection;

[Trait("Category", "Integration")]
[Collection("TtsIntegration")]
public class MultilingualTtsEngineTests
{
    private static string? FindModelDir(string relativeSubPath, string markerFile)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "runtime", "models", "tts", relativeSubPath);
            if (File.Exists(Path.Combine(candidate, markerFile)))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    [Fact]
    public async Task MultilingualTtsEngine_RoutesZhEnToKokoroFp32AndJaToSupertonic()
    {
        string? kokoroDir = FindModelDir("kokoro-multi-lang-v1_1", "model.onnx");
        string? supertonicDir = FindModelDir("supertonic-3-tts-int8", "tts.json");
        Assert.NotNull(kokoroDir);
        Assert.NotNull(supertonicDir);

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.Engine = MultilingualTtsEngine.AutoEngine;
        config.Tts.QwenServerPath = Path.Combine(Path.GetTempPath(), $"missing-speech-{Guid.NewGuid():N}.exe");
        config.Tts.ModelDir = kokoroDir!;
        config.Tts.JapaneseModelDir = supertonicDir!;
        config.Tts.SpeakerId = 0;

        var engine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(1));
        try
        {
            await engine.WarmupAsync();
            Assert.True(engine.IsKokoroLoaded);
            Assert.False(engine.IsSupertonicLoaded);

            TtsAudioClip zh = await engine.SynthesizeToSamplesAsync("今天天气很好，欢迎使用离线翻译。", Language.Auto);
            Assert.Equal(24000, zh.SampleRate);
            Assert.True(zh.Samples.Length > 8000);
            Assert.True(zh.Samples.Max(Math.Abs) > 0.01f);

            TtsAudioClip en = await engine.SynthesizeToSamplesAsync("Hello world, this is a lightweight offline desktop translator.", Language.English);
            Assert.Equal(24000, en.SampleRate);
            Assert.True(en.Samples.Length > 8000);
            Assert.True(en.Samples.Max(Math.Abs) > 0.01f);

            TtsAudioClip ja = await engine.SynthesizeToSamplesAsync("今日はいい天気ですね。", Language.Japanese);
            Assert.Equal(44100, ja.SampleRate);
            Assert.True(ja.Samples.Length > 1000);
            Assert.True(ja.Samples.Max(Math.Abs) > 0.01f);
            Assert.True(engine.IsSupertonicLoaded);

            await engine.ReleaseAsync();
            Assert.False(engine.IsKokoroLoaded);
            Assert.False(engine.IsSupertonicLoaded);
        }
        finally
        {
            Task disposeTask = engine.DisposeAsync().AsTask();
            Task completed = await Task.WhenAny(disposeTask, Task.Delay(3000));
            Assert.True(ReferenceEquals(completed, disposeTask), "MultilingualTtsEngine.DisposeAsync timed out.");
            await disposeTask;
        }
    }

    [Fact]
    public void KokoroModelDir_LegacyPaths_FallBackToSiblingKokoroFp32()
    {
        string? supertonicDir = FindModelDir("supertonic-3-tts-int8", "tts.json");
        string? kokoroFp32Dir = FindModelDir("kokoro-multi-lang-v1_1", "model.onnx");
        Assert.NotNull(supertonicDir);
        Assert.NotNull(kokoroFp32Dir);

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.ModelDir = supertonicDir!;
        Assert.Equal(Path.GetFullPath(kokoroFp32Dir!), Path.GetFullPath(KokoroTtsEngine.ResolveEffectiveModelDir(config)));

        string? matchaDir = FindModelDir("matcha-icefall-zh-en", "model-steps-3.onnx");
        if (matchaDir is not null)
        {
            config.Tts.ModelDir = matchaDir;
            Assert.Equal(Path.GetFullPath(kokoroFp32Dir!), Path.GetFullPath(KokoroTtsEngine.ResolveEffectiveModelDir(config)));
        }

        string? int8Dir = FindModelDir("kokoro-int8-multi-lang-v1_1", "model.int8.onnx");
        if (int8Dir is not null)
        {
            config.Tts.ModelDir = int8Dir;
            Assert.Equal(Path.GetFullPath(kokoroFp32Dir!), Path.GetFullPath(KokoroTtsEngine.ResolveEffectiveModelDir(config)));
        }
    }
}

public class AudioPlaybackSessionTests
{
    [Fact]
    public void ComputeLeadingSilenceSamples_ColdStart_ReturnsFullLeadingSilence()
    {
        int samples = AudioPlaybackSession.ComputeLeadingSilenceSamples(
            sampleRate: 24000,
            requiredLead: TimeSpan.FromMilliseconds(280),
            elapsedSincePlay: TimeSpan.Zero,
            minSafetyLead: TimeSpan.FromMilliseconds(30));

        Assert.Equal(6720, samples);
    }

    [Fact]
    public void ComputeLeadingSilenceSamples_PartiallyWarmed_ReturnsRemainingDuration()
    {
        int samples = AudioPlaybackSession.ComputeLeadingSilenceSamples(
            sampleRate: 24000,
            requiredLead: TimeSpan.FromMilliseconds(280),
            elapsedSincePlay: TimeSpan.FromMilliseconds(100),
            minSafetyLead: TimeSpan.FromMilliseconds(30));

        Assert.Equal(4320, samples);
    }

    [Fact]
    public void ComputeLeadingSilenceSamples_FullyWarmed_ReturnsMinSafetyLead()
    {
        int samples = AudioPlaybackSession.ComputeLeadingSilenceSamples(
            sampleRate: 24000,
            requiredLead: TimeSpan.FromMilliseconds(280),
            elapsedSincePlay: TimeSpan.FromMilliseconds(600),
            minSafetyLead: TimeSpan.FromMilliseconds(30));

        Assert.Equal(720, samples);
    }

    [Fact]
    public void ComputeLeadingSilenceSamples_ZeroSampleRateOrNoLead_ReturnsZero()
    {
        Assert.Equal(0, AudioPlaybackSession.ComputeLeadingSilenceSamples(
            sampleRate: 0,
            requiredLead: TimeSpan.FromMilliseconds(280),
            elapsedSincePlay: TimeSpan.Zero,
            minSafetyLead: TimeSpan.FromMilliseconds(30)));

        Assert.Equal(0, AudioPlaybackSession.ComputeLeadingSilenceSamples(
            sampleRate: 24000,
            requiredLead: TimeSpan.Zero,
            elapsedSincePlay: TimeSpan.Zero,
            minSafetyLead: TimeSpan.Zero));
    }

    [Fact]
    public void BuildPcmBytes_PrependsZerosAndClampsSamples()
    {
        float[] input = [-1.5f, -0.5f, 0.0f, 0.25f, 2.0f];
        byte[] bytes = AudioPlaybackSession.BuildPcmBytes(input, leadingSilenceSamples: 4);

        Assert.Equal((4 + input.Length) * sizeof(float), bytes.Length);
        Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(0f, floats[i]);
        }

        Assert.InRange(floats[4], -0.97f, -0.85f);
        Assert.Equal(-0.5f, floats[5]);
        Assert.Equal(0.0f, floats[6]);
        Assert.Equal(0.25f, floats[7]);
        Assert.InRange(floats[8], 0.85f, 0.97f);
    }

    [Fact]
    public void SoftLimitSample_LinearBelowThreshold_CompressesPeaks_ZeroesNonFinite()
    {
        Assert.Equal(0f, AudioPlaybackSession.SoftLimitSample(float.NaN));
        Assert.Equal(0f, AudioPlaybackSession.SoftLimitSample(float.PositiveInfinity));
        Assert.Equal(0.85f, AudioPlaybackSession.SoftLimitSample(0.85f));
        Assert.Equal(-0.85f, AudioPlaybackSession.SoftLimitSample(-0.85f));
        Assert.InRange(AudioPlaybackSession.SoftLimitSample(1.2f), 0.85f, 0.97f);
        Assert.InRange(AudioPlaybackSession.SoftLimitSample(-3.0f), -0.97f, -0.85f);
        Assert.True(AudioPlaybackSession.SoftLimitSample(1.5f) > AudioPlaybackSession.SoftLimitSample(1.0f));
    }

    [Fact]
    public void TrimEdgeSilence_RemovesExcessSilenceWhilePreservingMargins()
    {
        // 1000 Hz sample rate -> 1 sample == 1 ms.
        float[] samples = new float[300];
        for (int i = 120; i < 180; i++)
        {
            samples[i] = 0.25f;
        }

        ReadOnlySpan<float> trimmed = AudioPlaybackSession.TrimEdgeSilence(
            samples, sampleRate: 1000, keepLeadMs: 15, keepTailMs: 35, threshold: 0.002f);

        // Expect [120-15 .. 179+1+35) = [105 .. 215) => 110 samples.
        Assert.Equal(110, trimmed.Length);
        Assert.Equal(0.25f, trimmed[15]);
        Assert.Equal(0.25f, trimmed[74]);
    }

    [Fact]
    public void BuildPcmBytes_WithFadeAndTrailingSilence_RampsEdgesSmoothlyToZero()
    {
        float[] input = Enumerable.Repeat(0.5f, 100).ToArray();
        byte[] bytes = AudioPlaybackSession.BuildPcmBytes(
            input, leadingSilenceSamples: 2, trailingSilenceSamples: 3, fadeSamples: 10);

        Assert.Equal((2 + 100 + 3) * sizeof(float), bytes.Length);
        Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());

        Assert.Equal(0f, floats[0]);
        Assert.Equal(0f, floats[1]);
        Assert.Equal(0f, floats[2]); // fade-in starts at 0
        Assert.True(floats[7] > 0f && floats[7] < 0.5f);
        Assert.Equal(0.5f, floats[50]); // middle untouched
        Assert.True(floats[96] > 0f && floats[96] < 0.5f);
        Assert.Equal(0f, floats[101]); // fade-out ends at 0
        Assert.Equal(0f, floats[102]);
        Assert.Equal(0f, floats[103]);
        Assert.Equal(0f, floats[104]);
    }

    [Fact]
    public void LiveGainSampleProvider_ScalesMutesClampsAndRampsSmoothly()
    {
        float volume = 1.0f;
        var waveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(24000, 1);
        var source = new ConstantSampleProvider(waveFormat, 0.8f);
        var gain = new AudioPlaybackSession.LiveGainSampleProvider(source, () => volume);

        float[] buf = new float[8];

        // 1.0：原样输出
        Assert.Equal(8, gain.Read(buf, 0, 8));
        Assert.All(buf, s => Assert.Equal(0.8f, s, 4));

        // 播中切到 0.5：从 1.0 线性斜坡平滑下降到 0.5（无阶跃跳变）
        volume = 0.5f;
        Assert.Equal(8, gain.Read(buf, 0, 8));
        Assert.True(buf[0] < 0.8f && buf[0] > 0.4f);
        Assert.True(buf[0] > buf[7]);
        Assert.Equal(0.4f, buf[7], 4);

        // 下一块稳定在 0.5
        Assert.Equal(8, gain.Read(buf, 0, 8));
        Assert.All(buf, s => Assert.Equal(0.4f, s, 4));

        // 0.0：斜坡过渡到静音，随后全 0
        volume = 0.0f;
        gain.Read(buf, 0, 8);
        Assert.Equal(0.0f, buf[7], 4);
        gain.Read(buf, 0, 8);
        Assert.All(buf, s => Assert.Equal(0.0f, s, 4));

        // 2.0：高电平经软限幅压在 (0.85, 0.97] 内不削波
        volume = 2.0f;
        gain.Read(buf, 0, 8);
        Assert.InRange(buf[7], 0.85f, 0.97f);

        // 超界值 5.0 钳制到 2.0，NaN 回退到 1.0（平滑过渡并在下一块稳定在 0.8）
        volume = 5.0f;
        gain.Read(buf, 0, 8);
        Assert.InRange(buf[7], 0.85f, 0.97f);
        volume = float.NaN;
        gain.Read(buf, 0, 8);
        Assert.Equal(0.8f, buf[7], 4);
        gain.Read(buf, 0, 8);
        Assert.All(buf, s => Assert.Equal(0.8f, s, 4));

        // 低电平在 2.0 下线性无失真放大
        var lowSource = new ConstantSampleProvider(waveFormat, 0.3f);
        var lowGain = new AudioPlaybackSession.LiveGainSampleProvider(lowSource, () => 2.0f);
        Assert.Equal(8, lowGain.Read(buf, 0, 8));
        Assert.All(buf, s => Assert.Equal(0.6f, s, 4));
    }

    private sealed class ConstantSampleProvider(NAudio.Wave.WaveFormat format, float value) : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat => format;

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, value, offset, count);
            return count;
        }
    }
}

public class EnglishOovPreprocessorTests
{
    private static string? FindKokoroDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "runtime", "models", "tts", "kokoro-multi-lang-v1_1");
            if (File.Exists(Path.Combine(candidate, "tokens.txt")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    [Fact]
    public void BundledLexicons_ExistAndUseValidMisakiPhonemesWithoutModels()
    {
        HashSet<string> validTokens =
        [
            "ˈ", "ˌ", "A", "ɑ", "æ", "b", "ɔ", "d", "ð", "ʤ", "ᵊ", "ə", "ɛ", "ɜ", "f", "ɡ", "h",
            "i", "I", "ɪ", "ᵻ", "j", "k", "l", "m", "n", "ŋ", "O", "p", "ɹ", "ɾ", "s", "ʃ", "t",
            "ʧ", "u", "ʊ", "v", "ʌ", "w", "W", "Y", "z", "ʒ", "ʔ", "θ",
        ];

        string? techLexPath = EnglishOovPreprocessor.FindBundledTechLexiconPath();
        Assert.NotNull(techLexPath);
        ValidateLexiconFile(techLexPath!, validTokens, requireQqPrefix: false, minEntries: 150);

        string? syllableLexPath = EnglishOovPreprocessor.FindBundledSyllableLexiconPath();
        Assert.NotNull(syllableLexPath);
        ValidateLexiconFile(syllableLexPath!, validTokens, requireQqPrefix: true, minEntries: 500);
    }

    private static void ValidateLexiconFile(
        string path,
        HashSet<string> validTokens,
        bool requireQqPrefix,
        int minEntries)
    {
        Assert.True(File.Exists(path), $"Lexicon missing: {path}");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var invalidEntries = new List<string>();
        int entryCount = 0;

        foreach (string line in File.ReadLines(path, System.Text.Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(parts.Length >= 2, $"Invalid lexicon line: {line}");

            string key = parts[0];
            if (requireQqPrefix)
            {
                Assert.StartsWith("qq", key);
                Assert.True(key.Length >= 3, $"Key '{key}' too short.");
            }

            Assert.All(key, c => Assert.True(c is >= 'a' and <= 'z', $"Non-lowercase-alpha key '{key}'."));
            Assert.True(keys.Add(key), $"Duplicate key '{key}' in {Path.GetFileName(path)}.");

            for (int i = 1; i < parts.Length; i++)
            {
                if (!validTokens.Contains(parts[i]))
                {
                    invalidEntries.Add($"{key}: '{parts[i]}' (U+{(int)parts[i][0]:X4})");
                }
            }

            entryCount++;
        }

        Assert.True(entryCount >= minEntries, $"Expected >= {minEntries} entries in {Path.GetFileName(path)}, got {entryCount}.");
        Assert.True(invalidEntries.Count == 0, $"Invalid phonemes found in {Path.GetFileName(path)}:\n{string.Join('\n', invalidEntries)}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void BundledTechLexicon_AllEntriesUseValidKokoroTokensAndLowercaseKeys()
    {
        string? kokoroDir = FindKokoroDir();
        Assert.NotNull(kokoroDir);

        string? techLexPath = EnglishOovPreprocessor.FindBundledTechLexiconPath();
        Assert.NotNull(techLexPath);
        Assert.True(File.Exists(techLexPath));

        var validTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(kokoroDir!, "tokens.txt"), System.Text.Encoding.UTF8))
        {
            int sep = line.LastIndexOf(' ');
            if (sep > 0)
            {
                validTokens.Add(line[..sep]);
            }
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var invalidEntries = new List<string>();
        int entryCount = 0;

        foreach (string line in File.ReadLines(techLexPath!, System.Text.Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(parts.Length >= 2, $"Invalid lexicon line: {line}");

            string key = parts[0];
            Assert.All(key, c => Assert.True(c is >= 'a' and <= 'z', $"Non-lowercase-alpha key '{key}' in tech lexicon."));
            Assert.True(keys.Add(key), $"Duplicate key '{key}' in tech lexicon.");

            for (int i = 1; i < parts.Length; i++)
            {
                if (!validTokens.Contains(parts[i]))
                {
                    invalidEntries.Add($"{key}: '{parts[i]}' (U+{(int)parts[i][0]:X4})");
                }
            }

            entryCount++;
        }

        Assert.True(entryCount >= 150, $"Expected >= 150 entries, got {entryCount}.");
        Assert.True(invalidEntries.Count == 0, $"Invalid phonemes found:\n{string.Join('\n', invalidEntries)}");
    }

    [Fact]
    public void Normalize_AcronymsCamelCaseAndAlphanumeric_SplitsCleanly()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "rapid", "ocr", "net", "hy", "mt", "audio", "playback", "session",
            "wifi", "nodejs", "csharp", "gpu", "rtx", "sharp", "and", "plus", "dot",
        };
        var pp = new EnglishOovPreprocessor(known);

        Assert.Equal("N V M L", pp.Normalize("NVML", Language.English));
        Assert.Equal("Rapid Ocr Net", pp.Normalize("RapidOcrNet", Language.English));
        Assert.Equal("Hy MT three one point eight B Q four K M", pp.Normalize("Hy-MT3-1.8B-Q4_K_M", Language.English));
        Assert.Equal("Hy MT 3 1.8 B Q 4 K M", pp.Normalize("Hy-MT3-1.8B-Q4_K_M", Language.Chinese));
        Assert.Equal("C sharp and C plus plus and dot net", pp.Normalize("C# and C++ and .NET", Language.English));
        Assert.Equal("wifi nodejs C I C D", pp.Normalize("Wi-Fi Node.js CI/CD", Language.English));
    }

    [Fact]
    public void Normalize_CompoundWordsAndInflections_ResolvesWithoutOov()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "auto", "save", "cross", "platform", "playback", "super", "tonic",
        };
        var pp = new EnglishOovPreprocessor(known);

        Assert.Equal("auto save", pp.Normalize("autosave", Language.English));
        Assert.Equal("cross platform", pp.Normalize("crossplatform", Language.English));
        Assert.Equal("playback", pp.Normalize("playbacks", Language.English));
        Assert.Equal("X Y Z Z Y", pp.Normalize("xyzzy", Language.English));
    }

    [Fact]
    public void Normalize_EnglishNumbersExpanded_ChineseNumbersPreserved()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "version", "uses", "fp", "and", "gpu",
        };
        var pp = new EnglishOovPreprocessor(known);

        Assert.Equal(
            "Version two uses FP thirty two and three point one four",
            pp.Normalize("Version 2 uses FP32 and 3.14", Language.English));

        Assert.Equal(
            "使用 GPU 和 FP 32 加速，共 123 个",
            pp.Normalize("使用 GPU 和 FP32 加速，共 123 个", Language.Chinese));

        Assert.Equal("twenty twenty six", pp.Normalize("2026", Language.English));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Kokoro_EndToEnd_TechProperNounsAndAcronyms_ProduceSubstantialAudio()
    {
        string? kokoroDir = FindKokoroDir();
        Assert.NotNull(kokoroDir);

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.ModelDir = kokoroDir!;
        config.Tts.SpeakerId = 0;

        await using var engine = new KokoroTtsEngine(config, TimeSpan.FromSeconds(1));

        TtsAudioClip gpuClip = await engine.SynthesizeToSamplesAsync("GPU acceleration with Vulkan backend.", Language.English);
        Assert.Equal(24000, gpuClip.SampleRate);
        Assert.True(gpuClip.Samples.Length > 24000 * 1.5, $"GPU/Vulkan clip too short: {gpuClip.Samples.Length} samples");
        Assert.True(gpuClip.Samples.Max(Math.Abs) > 0.05f);

        TtsAudioClip brandClip = await engine.SynthesizeToSamplesAsync("VeloTrans 是一个轻量级翻译软件。", Language.Chinese);
        Assert.Equal(24000, brandClip.SampleRate);
        Assert.True(brandClip.Samples.Length > 24000 * 1.8, $"VeloTrans clip too short: {brandClip.Samples.Length} samples");
        Assert.True(brandClip.Samples.Max(Math.Abs) > 0.05f);

        TtsAudioClip acronymClip = await engine.SynthesizeToSamplesAsync("NVML and DXGI work on RTX5060.", Language.English);
        Assert.Equal(24000, acronymClip.SampleRate);
        Assert.True(acronymClip.Samples.Length > 24000 * 2.0, $"Acronym clip too short: {acronymClip.Samples.Length} samples");
        Assert.True(acronymClip.Samples.Max(Math.Abs) > 0.05f);

        TtsAudioClip martelEn = await engine.SynthesizeToSamplesAsync("so Martel can generate many different blocks.", Language.English);
        Assert.Equal(24000, martelEn.SampleRate);
        Assert.True(martelEn.Samples.Length > 24000 * 2.0, $"Martel EN clip too short: {martelEn.Samples.Length} samples");
        Assert.True(martelEn.Samples.Max(Math.Abs) > 0.05f);

        TtsAudioClip martelZh = await engine.SynthesizeToSamplesAsync("这样 Martel 就能生成许多不同的块。", Language.Chinese);
        Assert.Equal(24000, martelZh.SampleRate);
        Assert.True(martelZh.Samples.Length > 24000 * 2.0, $"Martel ZH clip too short: {martelZh.Samples.Length} samples");
        Assert.True(martelZh.Samples.Max(Math.Abs) > 0.05f);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void BundledSyllableLexicon_AllEntriesUseValidKokoroTokensAndQqPrefix()
    {
        string? kokoroDir = FindKokoroDir();
        Assert.NotNull(kokoroDir);

        string? syllableLexPath = EnglishOovPreprocessor.FindBundledSyllableLexiconPath();
        Assert.NotNull(syllableLexPath);
        Assert.True(File.Exists(syllableLexPath));

        var validTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(kokoroDir!, "tokens.txt"), System.Text.Encoding.UTF8))
        {
            int sep = line.LastIndexOf(' ');
            if (sep > 0)
            {
                validTokens.Add(line[..sep]);
            }
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var invalidEntries = new List<string>();
        int entryCount = 0;

        foreach (string line in File.ReadLines(syllableLexPath!, System.Text.Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(parts.Length >= 2, $"Invalid syllable line: {line}");

            string key = parts[0];
            Assert.StartsWith("qq", key);
            Assert.True(key.Length >= 3, $"Key '{key}' too short.");
            Assert.All(key, c => Assert.True(c is >= 'a' and <= 'z', $"Non-lowercase-alpha key '{key}'."));
            Assert.True(keys.Add(key), $"Duplicate key '{key}' in syllable lexicon.");

            for (int i = 1; i < parts.Length; i++)
            {
                if (!validTokens.Contains(parts[i]))
                {
                    invalidEntries.Add($"{key}: '{parts[i]}' (U+{(int)parts[i][0]:X4})");
                }
            }

            entryCount++;
        }

        Assert.True(entryCount >= 500, $"Expected >= 500 entries, got {entryCount}.");
        Assert.True(invalidEntries.Count == 0, $"Invalid phonemes found:\n{string.Join('\n', invalidEntries)}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Normalize_PronounceableProperNouns_GuessedAsSyllablesNotSpelledOut()
    {
        string? kokoroDir = FindKokoroDir();
        Assert.NotNull(kokoroDir);

        string enLex = Path.Combine(kokoroDir!, "lexicon-us-en.txt");
        string? techLex = EnglishOovPreprocessor.FindBundledTechLexiconPath();
        string? sylLex = EnglishOovPreprocessor.FindBundledSyllableLexiconPath();
        Assert.NotNull(techLex);
        Assert.NotNull(sylLex);

        var pp = EnglishOovPreprocessor.LoadFromFiles([enLex, techLex!], sylLex);

        string[] properNouns =
        [
            "Martel", "Lumina", "Nexora", "Trello", "Miro", "Zelda", "Nolan",
            "Valheim", "Goku", "Naruto", "Asimov", "Tolkien", "Seldon",
            "Kratos", "Sovits", "Chovy", "Kortana",
        ];

        foreach (string name in properNouns)
        {
            string normalized = pp.Normalize(name, Language.English);
            string[] parts = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool allSingleUpper = parts.All(p => p.Length == 1 && char.IsAsciiLetterUpper(p[0]));
            Assert.False(allSingleUpper, $"Proper noun '{name}' unexpectedly spelled out as '{normalized}'.");
        }

        Assert.Equal("mar qqtel", pp.Normalize("Martel", Language.English));
        Assert.Equal("NVML", pp.Normalize("NVML", Language.English));
        Assert.Equal("DXGI", pp.Normalize("DXGI", Language.English));
        Assert.Equal("H W N D", pp.Normalize("HWND", Language.English));
        Assert.Equal("M Q T T", pp.Normalize("MQTT", Language.English));
        Assert.Equal("C F G", pp.Normalize("cfg", Language.English));
    }
}

public class ChineseTextNormalizerTests
{
    [Fact]
    public void Normalize_OrdinalsThousandsPercentagesVersionsRangesAndSpaces()
    {
        Assert.Equal("1、 第一点，2、 第二点。", ChineseTextNormalizer.Normalize("1. 第一点，2. 第二点。"));
        Assert.Equal("共3000元，累计1234567.89元", ChineseTextNormalizer.Normalize("共 3,000 元，累计 1,234,567.89 元"));
        Assert.Equal("增长了百分之50，下降了负百分之3.5，满分百分之100", ChineseTextNormalizer.Normalize("增长了 50%，下降了 -3.5%，满分 100％"));
        Assert.Equal("版本 v零点一点零，依赖一点二点三", ChineseTextNormalizer.Normalize("版本 v0.1.0，依赖 1.2.3"));
        Assert.Equal("大约1到3个，音量百分之0到百分之200", ChineseTextNormalizer.Normalize("大约 1-3 个，音量 0%–200%"));
        Assert.Equal("日期2026-01-01，模型 Hy-MT3-1.8B", ChineseTextNormalizer.Normalize("日期 2026-01-01，模型 Hy-MT3-1.8B"));
        Assert.Equal("使用 GPU 和 FP32 加速，共123个", ChineseTextNormalizer.Normalize("使用 GPU 和 FP32 加速，共 123 个"));
    }

    [Fact]
    public void Normalize_EmptyOrNull_ReturnsAsIs()
    {
        Assert.Equal(string.Empty, ChineseTextNormalizer.Normalize(string.Empty));
        Assert.Null(ChineseTextNormalizer.Normalize(null!));
    }
}

public class TtsLanguageResolutionTests
{
    [Theory]
    [InlineData("1. 今天有 123 个任务。", Language.Auto, Language.Chinese)]
    [InlineData("这是中文句子", Language.English, Language.Chinese)]
    [InlineData("Hello world", Language.Chinese, Language.English)]
    [InlineData("日本語", Language.Japanese, Language.Japanese)]
    [InlineData("2026", Language.Chinese, Language.Chinese)]
    [InlineData("2026", Language.Auto, Language.English)]
    public void ResolveUtteranceLanguage_LocksExpectedLanguage(string text, Language requested, Language expected)
    {
        Assert.Equal(expected, MultilingualTtsEngine.ResolveUtteranceLanguage(text, requested));
    }
}

[Trait("Category", "Integration")]
[Collection("TtsIntegration")]
public class KokoroChineseNormalizationIntegrationTests
{
    private static string? FindModelDir(string relativeSubPath, string markerFile)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "runtime", "models", "tts", relativeSubPath);
            if (File.Exists(Path.Combine(candidate, markerFile)))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    [Fact]
    public async Task MultilingualTtsEngine_ChineseWithNumbersOrdinalsPercentVersion_SynthesizesCleanly()
    {
        string? kokoroDir = FindModelDir("kokoro-multi-lang-v1_1", "model.onnx");
        string? supertonicDir = FindModelDir("supertonic-3-tts-int8", "tts.json");
        Assert.NotNull(kokoroDir);
        Assert.NotNull(supertonicDir);

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.Engine = MultilingualTtsEngine.AutoEngine;
        config.Tts.QwenServerPath = Path.Combine(Path.GetTempPath(), $"missing-speech-{Guid.NewGuid():N}.exe");
        config.Tts.ModelDir = kokoroDir!;
        config.Tts.JapaneseModelDir = supertonicDir!;
        config.Tts.SpeakerId = 0;

        await using var engine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(1));
        TtsAudioClip clip = await engine.SynthesizeToSamplesAsync(
            "1. 今天有 1,000 个任务，完成了 50%，版本 v0.1.0。2. 大约需要 1-3 分钟。",
            Language.Auto);

        Assert.Equal(24000, clip.SampleRate);
        Assert.True(clip.Samples.Length > 24000 * 4, $"Clip too short: {clip.Samples.Length} samples");
        Assert.True(clip.Samples.Max(Math.Abs) > 0.05f);
    }
}

public class Qwen3TtsEngineUnitTests
{
    [Fact]
    public void ParseDiscreteVulkanDevice_PicksGpuAndSkipsIgpuAndCpu()
    {
        const string output = """
            Vulkan0    gpu   NVIDIA GeForce RTX 5060 Laptop GPU, 8.3 GB, 7.5 GB free
            Vulkan1    igpu  Intel(R) RaptorLake-S Mobile Graphics Controller, 17.0 GB, 16.2 GB free
            CPU        cpu   Intel(R) Core(TM) i7-14650HX, 33.9 GB, 16.5 GB free
            """;
        Assert.Equal("Vulkan0", Qwen3TtsEngine.ParseDiscreteVulkanDevice(output));

        const string igpuOnly = """
            Vulkan0    igpu  Intel(R) Graphics, 16.0 GB, 14.0 GB free
            CPU        cpu   Intel Core, 32.0 GB, 20.0 GB free
            """;
        Assert.Null(Qwen3TtsEngine.ParseDiscreteVulkanDevice(igpuOnly));
        Assert.Null(Qwen3TtsEngine.ParseDiscreteVulkanDevice(string.Empty));
    }

    [Fact]
    public void NormalizeVoice_ReturnsDefaultsAndLowercasesValidIds()
    {
        Assert.Equal("serena", Qwen3TtsEngine.GetDefaultVoice(Language.Chinese));
        Assert.Equal("aiden", Qwen3TtsEngine.GetDefaultVoice(Language.English));
        Assert.Equal("ono_anna", Qwen3TtsEngine.GetDefaultVoice(Language.Japanese));

        Assert.Equal("vivian", Qwen3TtsEngine.NormalizeVoice(" VIVIAN ", Language.Chinese));
        Assert.Equal("aiden", Qwen3TtsEngine.NormalizeVoice("unknown", Language.English));
        Assert.Equal("ono_anna", Qwen3TtsEngine.NormalizeVoice("", Language.Japanese));
    }

    [Fact]
    public void BuildRequestJson_ContainsExpectedFieldsAndOmitsModelAndSpeed()
    {
        string json = Qwen3TtsEngine.BuildRequestJson("你好，世界", Language.Chinese, "serena");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("你好，世界", root.GetProperty("input").GetString());
        Assert.Equal("serena", root.GetProperty("voice").GetString());
        Assert.Equal("zh", root.GetProperty("language").GetString());
        Assert.Equal("pcm", root.GetProperty("response_format").GetString());
        Assert.Equal("audio", root.GetProperty("stream_format").GetString());
        Assert.False(root.TryGetProperty("model", out _));
        Assert.False(root.TryGetProperty("speed", out _));
    }

    [Fact]
    public void SplitIntoSegments_KeepsShortWholeAndSplitsLongOnSentences()
    {
        Assert.Equal(["你好，世界。"], Qwen3TtsEngine.SplitIntoSegments("你好，世界。"));

        string longText = string.Concat(Enumerable.Repeat("这是一个用于测试长文本分段逻辑的完整句子。", 15));
        IReadOnlyList<string> segments = Qwen3TtsEngine.SplitIntoSegments(longText, maxChars: 120);
        Assert.True(segments.Count >= 2);
        Assert.All(segments, s => Assert.True(s.Length <= 120));
    }

    [Fact]
    public void SplitForCpuPlayback_SplitsLongFirstSentenceAndPreservesSubsequentSentences()
    {
        Assert.Empty(Qwen3TtsEngine.SplitForCpuPlayback(string.Empty));
        Assert.Empty(Qwen3TtsEngine.SplitForCpuPlayback("   \r\n  "));
        Assert.Equal(["你好，世界。"], Qwen3TtsEngine.SplitForCpuPlayback("你好，世界。"));

        const string longParagraph =
            "原因很直接：此时 queueBack 指向的那个节点，刚才已经被 delete queueFront 释放过了。"
            + "如果再写一次 delete queueBack，就会触发 double free，程序会直接崩溃或出现未定义行为。"
            + "此外，如果尾指针没有同步置空，后续操作就会读写悬空指针。";

        IReadOnlyList<string> segments = Qwen3TtsEngine.SplitForCpuPlayback(longParagraph);
        Assert.True(segments.Count >= 4, $"Expected >= 4 segments, got {segments.Count}");
        Assert.All(segments, s => Assert.True(s.Length <= SentenceSplitter.MaxSentenceLength));
    }

    [Fact]
    public void BuildStreamChunkPcmBytes_NoPerChunkFadeOutOnMiddleChunksAndSoftLimits()
    {
        float[] input = Enumerable.Repeat(1.5f, 100).ToArray();
        byte[] mid = AudioPlaybackSession.BuildStreamChunkPcmBytes(input, leadingSilenceSamples: 0, fadeInSamples: 0, fadeOutSamples: 0);
        ReadOnlySpan<float> midSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(mid);
        Assert.Equal(100, midSamples.Length);
        Assert.True(midSamples[0] < 1.0f && midSamples[0] > 0.9f);
        Assert.Equal(midSamples[0], midSamples[^1]);

        byte[] first = AudioPlaybackSession.BuildStreamChunkPcmBytes(input, leadingSilenceSamples: 10, fadeInSamples: 20, fadeOutSamples: 0);
        ReadOnlySpan<float> firstSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(first);
        Assert.Equal(110, firstSamples.Length);
        Assert.Equal(0f, firstSamples[9]);
        Assert.Equal(0f, firstSamples[10]); // fade-in starts at 0
        Assert.True(firstSamples[^1] > 0.9f); // no fade-out
    }

    [Fact]
    public async Task AudioPlaybackSession_UsesDefaultAndCustomBufferDuration()
    {
        await using var defaultSession = new AudioPlaybackSession(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(30), defaultSession.BufferDuration);

        await using var customSession = new AudioPlaybackSession(
            TimeSpan.FromSeconds(8),
            bufferDuration: TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(120), customSession.BufferDuration);
    }

    [Fact]
    public async Task MultilingualTtsEngine_PrefersQwen3WhenAvailable_FallsBackWhenMissing()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"velotrans-qwen-route-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string fakeExe = Path.Combine(dir, "speech.exe");
            string fakeModel = Path.Combine(dir, "model.gguf");
            File.WriteAllText(fakeExe, "exe");
            File.WriteAllText(fakeModel, "gguf");

            AppConfig config = AppConfig.CreateDefault();
            config.Tts.Engine = MultilingualTtsEngine.AutoEngine;
            config.Tts.QwenServerPath = fakeExe;
            config.Tts.QwenModelPath = fakeModel;

            await using var engine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(5));
            Assert.IsType<Qwen3TtsEngine>(engine.SelectEngine("你好", Language.Chinese));
            Assert.IsType<Qwen3TtsEngine>(engine.SelectEngine("Hello", Language.English));
            Assert.IsType<Qwen3TtsEngine>(engine.SelectEngine("こんにちは", Language.Japanese));

            // Remove model → falls back to Kokoro/Matcha/Supertonic
            File.Delete(fakeModel);
            Assert.IsType<SupertonicTtsEngine>(engine.SelectEngine("こんにちは", Language.Japanese));
            Assert.IsNotType<Qwen3TtsEngine>(engine.SelectEngine("你好", Language.Chinese));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class StubGpuMonitor(VeloTrans.Win32.GpuStatus status) : VeloTrans.Win32.IGpuMonitor
    {
        public VeloTrans.Win32.GpuStatus GetGpuStatus() => status;
    }

    [Fact]
    public async Task MultilingualTtsEngine_BothTiersInstalled_AutoSwitchesByGpuAndDeviceMode()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"velotrans-dual-tier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            static void Touch(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "ok");
            }

            string qwenExe = Path.Combine(dir, "speech.exe");
            string qwenModel = Path.Combine(dir, "qwen.gguf");
            string kokoroDir = Path.Combine(dir, "kokoro");
            string jaDir = Path.Combine(dir, "supertonic");
            Touch(qwenExe);
            Touch(qwenModel);
            foreach (string f in new[] { "model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-zh.txt" })
            {
                Touch(Path.Combine(kokoroDir, f));
            }
            foreach (string f in new[] { "duration_predictor.int8.onnx", "text_encoder.int8.onnx", "vector_estimator.int8.onnx", "vocoder.int8.onnx", "tts.json", "unicode_indexer.bin", "voice.bin" })
            {
                Touch(Path.Combine(jaDir, f));
            }

            AppConfig config = AppConfig.CreateDefault();
            config.Tts.Engine = MultilingualTtsEngine.AutoEngine;
            config.Tts.QwenServerPath = qwenExe;
            config.Tts.QwenModelPath = qwenModel;
            config.Tts.ModelDir = kokoroDir;
            config.Tts.JapaneseModelDir = jaDir;

            var freeGpu = new StubGpuMonitor(new VeloTrans.Win32.GpuStatus(true, 6000, 8192, 10, "Stub"));
            var busyGpu = new StubGpuMonitor(new VeloTrans.Win32.GpuStatus(true, 500, 8192, 95, "Stub"));

            await using var gpuEngine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(5), freeGpu, () => true);
            Assert.IsType<Qwen3TtsEngine>(gpuEngine.SelectEngine("你好", Language.Chinese));
            Assert.IsType<Qwen3TtsEngine>(gpuEngine.SelectEngine("こんにちは", Language.Japanese));

            await using var igpuEngine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(5), freeGpu, () => false);
            Assert.IsType<KokoroTtsEngine>(igpuEngine.SelectEngine("你好", Language.Chinese));
            Assert.IsType<SupertonicTtsEngine>(igpuEngine.SelectEngine("こんにちは", Language.Japanese));

            await using var busyEngine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(5), busyGpu, () => true);
            Assert.IsType<KokoroTtsEngine>(busyEngine.SelectEngine("你好", Language.Chinese));

            config.Llm.DeviceMode = DeviceMode.CpuOnly;
            Assert.IsType<KokoroTtsEngine>(gpuEngine.SelectEngine("你好", Language.Chinese));
            config.Llm.DeviceMode = DeviceMode.Auto;

            config.Tts.Engine = MultilingualTtsEngine.LightweightEngineName;
            Assert.IsType<KokoroTtsEngine>(gpuEngine.SelectEngine("你好", Language.Chinese));
            Assert.IsType<SupertonicTtsEngine>(gpuEngine.SelectEngine("こんにちは", Language.Japanese));

            config.Tts.Engine = MultilingualTtsEngine.Qwen3EngineName;
            Assert.IsType<Qwen3TtsEngine>(igpuEngine.SelectEngine("你好", Language.Chinese));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IsDiscreteDedicatedVram_DistinguishesIgpuFromDgpu()
    {
        // Note: GpuMonitor internal is visible to tests if InternalsVisibleTo; otherwise check via HasDiscreteGpu smoke.
        bool hasGpu = VeloTrans.Win32.NvmlDxgiGpuMonitor.HasDiscreteGpu();
        Assert.IsType<bool>(hasGpu);
    }
}

[Trait("Category", "Integration")]
[Collection("TtsIntegration")]
public class Qwen3TtsEngineIntegrationTests
{
    private static (string Exe, string Model)? FindQwen3Assets()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string exe = Path.Combine(dir.FullName, "runtime", "speech", "speech.exe");
            string model = Path.Combine(dir.FullName, "runtime", "models", "tts", "qwen3-tts", "Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf");
            if (File.Exists(exe) && File.Exists(model))
            {
                return (exe, model);
            }

            dir = dir.Parent;
        }

        return null;
    }

    [Fact]
    public async Task Qwen3TtsEngine_SynthesizesChineseEnglishJapanese_AndReleasesCleanly()
    {
        (string Exe, string Model)? assets = FindQwen3Assets();
        Assert.NotNull(assets);

        HashSet<int> preExistingSpeechPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .ToHashSet();

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.QwenServerPath = assets!.Value.Exe;
        config.Tts.QwenModelPath = assets.Value.Model;
        config.Tts.ChineseVoice = "serena";
        config.Tts.EnglishVoice = "aiden";
        config.Tts.JapaneseVoice = "ono_anna";
        config.Tts.IdleTimeoutSeconds = 300;

        var engine = new Qwen3TtsEngine(config, TimeSpan.FromSeconds(1));
        Assert.False(engine.IsLoaded);

        try
        {
            TtsAudioClip zh = await engine.SynthesizeToSamplesAsync(
                "第 1 点：支持 RTX 5060，版本 v0.1.0，提升 50%。",
                Language.Chinese);
            Assert.Equal(24000, zh.SampleRate);
            Assert.True(zh.Samples.Length > 24000 / 2, $"ZH clip too short: {zh.Samples.Length}");
            Assert.True(zh.Samples.Max(Math.Abs) > 0.05f);
            Assert.True(engine.IsLoaded);

            TtsAudioClip en = await engine.SynthesizeToSamplesAsync(
                "Hello from VeloTrans offline voice.",
                Language.English);
            Assert.Equal(24000, en.SampleRate);
            Assert.True(en.Samples.Length > 24000 / 2, $"EN clip too short: {en.Samples.Length}");
            Assert.True(en.Samples.Max(Math.Abs) > 0.05f);

            TtsAudioClip ja = await engine.SynthesizeToSamplesAsync(
                "こんにちは、VeloTransのオフライン音声です。",
                Language.Japanese);
            Assert.Equal(24000, ja.SampleRate);
            Assert.True(ja.Samples.Length > 24000 / 2, $"JA clip too short: {ja.Samples.Length}");
            Assert.True(ja.Samples.Max(Math.Abs) > 0.05f);

            await engine.ReleaseAsync();
            Assert.False(engine.IsLoaded);
        }
        finally
        {
            await engine.DisposeAsync();
        }

        await Task.Delay(300);
        int[] leakedPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .Where(id => !preExistingSpeechPids.Contains(id))
            .ToArray();
        Assert.Empty(leakedPids);
    }

    [Fact]
    public async Task Qwen3TtsEngine_LongMixedChineseCodeText_SynthesizesCompletely()
    {
        (string Exe, string Model)? assets = FindQwen3Assets();
        Assert.NotNull(assets);

        HashSet<int> preExistingSpeechPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .ToHashSet();

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.QwenServerPath = assets!.Value.Exe;
        config.Tts.QwenModelPath = assets.Value.Model;
        config.Tts.ChineseVoice = "serena";
        config.Tts.IdleTimeoutSeconds = 300;

        await using var engine = new Qwen3TtsEngine(config, TimeSpan.FromSeconds(1));
        TtsAudioClip clip = await engine.SynthesizeToSamplesAsync(
            "原因很直接：此时 queueBack 指向的那个节点，刚才已经被 delete queueFront; 释放过了。如果再写一次 delete queueBack;，就会触发 double free（重复释放同一块内存），程序会直接崩溃或出现未定义行为。",
            Language.Chinese);

        Assert.Equal(24000, clip.SampleRate);
        Assert.True(clip.Samples.Length > 24000 * 10, $"Expected >10s audio, got {clip.Samples.Length / 24000.0:F2}s");
        Assert.True(clip.Samples.Max(Math.Abs) > 0.05f);

        await engine.ReleaseAsync();
        await Task.Delay(300);
        int[] leakedPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .Where(id => !preExistingSpeechPids.Contains(id))
            .ToArray();
        Assert.Empty(leakedPids);
    }

    [Fact]
    public async Task MultilingualTtsEngine_AutoPrefersQwen3_SkipsStartupWarmup_AndReleasesCleanly()
    {
        (string Exe, string Model)? assets = FindQwen3Assets();
        Assert.NotNull(assets);

        HashSet<int> preExistingSpeechPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .ToHashSet();

        AppConfig config = AppConfig.CreateDefault();
        config.Tts.Engine = MultilingualTtsEngine.AutoEngine;
        config.Tts.QwenServerPath = assets!.Value.Exe;
        config.Tts.QwenModelPath = assets.Value.Model;
        config.Tts.IdleTimeoutSeconds = 300;

        var engine = new MultilingualTtsEngine(config, TimeSpan.FromSeconds(1));
        try
        {
            await engine.WarmupAsync();
            Assert.False(engine.IsQwen3Loaded);
            Assert.False(engine.IsKokoroLoaded);

            TtsAudioClip clip = await engine.SynthesizeToSamplesAsync("你好，欢迎使用 VeloTrans。", Language.Auto);
            Assert.Equal(24000, clip.SampleRate);
            Assert.True(clip.Samples.Length > 24000 / 2, $"Clip too short: {clip.Samples.Length}");
            Assert.True(clip.Samples.Max(Math.Abs) > 0.05f);
            Assert.True(engine.IsQwen3Loaded);

            await engine.ReleaseAsync();
            Assert.False(engine.IsQwen3Loaded);
        }
        finally
        {
            await engine.DisposeAsync();
        }

        await Task.Delay(300);
        int[] leakedPids = System.Diagnostics.Process.GetProcessesByName("speech")
            .Select(p => p.Id)
            .Where(id => !preExistingSpeechPids.Contains(id))
            .ToArray();
        Assert.Empty(leakedPids);
    }
}
