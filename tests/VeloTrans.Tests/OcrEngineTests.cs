using SkiaSharp;
using VeloTrans.Core.Configuration;
using VeloTrans.Engine.Ocr;
using Xunit;

namespace VeloTrans.Tests;

public class TextLineMergerTests
{
    [Fact]
    public void MergeLines_EnglishWrappedLines_JoinedWithSpace()
    {
        OcrTextLine[] lines =
        [
            new("This is a long sentence", 10, 10, 300, 30),
            new("that wraps onto the next line.", 10, 34, 280, 54),
        ];

        Assert.Equal("This is a long sentence that wraps onto the next line.", TextLineMerger.MergeLines(lines));
    }

    [Fact]
    public void MergeLines_HyphenatedEnglishWord_RemovesHyphen()
    {
        OcrTextLine[] lines =
        [
            new("Ultra-lightweight trans-", 10, 10, 300, 30),
            new("lation engine.", 10, 34, 200, 54),
        ];

        Assert.Equal("Ultra-lightweight translation engine.", TextLineMerger.MergeLines(lines));
    }

    [Fact]
    public void MergeLines_ChineseAndJapaneseWrappedLines_JoinedWithoutSpace()
    {
        OcrTextLine[] zh =
        [
            new("这是一个完全离线的", 10, 10, 260, 32),
            new("轻量级翻译工具。", 10, 36, 220, 58),
        ];
        Assert.Equal("这是一个完全离线的轻量级翻译工具。", TextLineMerger.MergeLines(zh));

        OcrTextLine[] ja =
        [
            new("これはオフラインの", 10, 10, 260, 32),
            new("翻訳ツールです。", 10, 36, 220, 58),
        ];
        Assert.Equal("これはオフラインの翻訳ツールです。", TextLineMerger.MergeLines(ja));
    }

    [Fact]
    public void MergeLines_LargeVerticalGap_CreatesParagraphBreak()
    {
        OcrTextLine[] lines =
        [
            new("First paragraph line", 10, 10, 260, 30),
            new("Second paragraph line", 10, 60, 260, 80),
        ];

        Assert.Equal("First paragraph line\n\nSecond paragraph line", TextLineMerger.MergeLines(lines));
    }

    [Fact]
    public void MergeLines_SentenceTerminator_PreservesLineBreak()
    {
        OcrTextLine[] lines =
        [
            new("First sentence.", 10, 10, 200, 30),
            new("Second sentence.", 10, 34, 200, 54),
        ];

        Assert.Equal("First sentence.\nSecond sentence.", TextLineMerger.MergeLines(lines));
    }

    [Fact]
    public void MergePlainText_HandlesCrLfBlankLinesAndMixedCjkLatin()
    {
        string raw = "第一行文本\r\n第二行内容\r\n\r\nHello trans-\r\nlation world.\r\nNext line";
        string merged = TextLineMerger.MergePlainText(raw);
        Assert.Equal("第一行文本第二行内容\n\nHello translation world.\nNext line", merged);
    }
}

public class RapidOcrEngineTests
{
    private static string? FindOcrModelDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "runtime", "models", "ocr");
            if (File.Exists(Path.Combine(candidate, "PP-OCRv6_rec_small.onnx")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static byte[] RenderTextPng(string text, string fontFamily)
    {
        const int width = 640;
        const int height = 140;
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using SKTypeface typeface = SKTypeface.FromFamilyName(fontFamily) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, 42);
        using var paint = new SKPaint
        {
            Color = SKColors.Black,
            IsAntialias = true,
        };

        canvas.DrawText(text, 40, 88, SKTextAlign.Left, font, paint);
        canvas.Flush();

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public async Task RecognizeAsync_MissingModelDir_ThrowsFileNotFoundException()
    {
        AppConfig config = AppConfig.CreateDefault();
        config.Ocr.ModelDir = Path.Combine(Path.GetTempPath(), $"velotrans-missing-ocr-{Guid.NewGuid():N}");

        await using var engine = new RapidOcrEngine(config);
        byte[] png = RenderTextPng("Hello", "Segoe UI");
        await Assert.ThrowsAsync<FileNotFoundException>(() => engine.RecognizeAsync(png));
        Assert.False(engine.IsLoaded);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecognizeAsync_MultilingualImages_RecognizeAndDisposeCleanly()
    {
        string? modelDir = FindOcrModelDir();
        Assert.NotNull(modelDir);

        AppConfig config = AppConfig.CreateDefault();
        config.Ocr.ModelDir = modelDir!;
        config.Ocr.AutoMergeLines = true;
        config.Ocr.IdleTimeoutSeconds = 300;

        var engine = new RapidOcrEngine(config, TimeSpan.FromSeconds(1));
        Assert.False(engine.IsLoaded);

        try
        {
            byte[] enPng = RenderTextPng("Hello VeloTrans", "Segoe UI");
            string en = await engine.RecognizeAsync(enPng);
            Assert.Contains("Hello", en, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("VeloTrans", en, StringComparison.OrdinalIgnoreCase);

            byte[] zhPng = RenderTextPng("离线翻译测试", "Microsoft YaHei");
            string zh = await engine.RecognizeAsync(zhPng);
            Assert.True(zh.Contains("离线") || zh.Contains("翻译"), $"Unexpected Chinese OCR result: '{zh}'");

            byte[] jaPng = RenderTextPng("日本語テスト", "Yu Gothic UI");
            string ja = await engine.RecognizeAsync(jaPng);
            Assert.True(ja.Contains("日本語") || ja.Contains("テスト"), $"Unexpected Japanese OCR result: '{ja}'");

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

    [Fact]
    public async Task CompositeOcrEngine_SwitchesAndDisposesCleanly()
    {
        AppConfig config = AppConfig.CreateDefault();
        await using var composite = new CompositeOcrEngine(config);

        config.Ocr.Engine = CompositeOcrEngine.RapidOcrName;
        Assert.IsType<RapidOcrEngine>(composite.ActiveEngine);

        config.Ocr.Engine = CompositeOcrEngine.WindowsOcrName;
        Assert.IsType<WinRtOcrEngine>(composite.ActiveEngine);

        await composite.ReleaseAsync();
    }
}
