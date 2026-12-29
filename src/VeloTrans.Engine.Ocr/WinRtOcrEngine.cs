using System.Runtime.InteropServices.WindowsRuntime;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using CoreOcrEngine = VeloTrans.Core.Engines.IOcrEngine;

namespace VeloTrans.Engine.Ocr;

/// <summary>
/// Windows 系统自带 OCR（Windows.Media.Ocr）后备引擎：零模型体积、纯系统组件。
/// 优先使用用户语言配置；不可用时依次回退到已安装的中文 / 英文 / 日文识别器。
/// </summary>
public sealed class WinRtOcrEngine : CoreOcrEngine
{
    private static readonly string[] PreferredLanguageTags = ["zh-Hans-CN", "zh-Hans", "en-US", "en", "ja-JP", "ja"];

    private readonly AppConfig _config;
    private readonly object _gate = new();
    private Windows.Media.Ocr.OcrEngine? _engine;
    private bool _disposed;

    public WinRtOcrEngine(AppConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public async Task<string> RecognizeAsync(ReadOnlyMemory<byte> imageData, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (imageData.IsEmpty)
        {
            return string.Empty;
        }

        Windows.Media.Ocr.OcrEngine engine = GetOrCreateEngine();

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(imageData.ToArray().AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
        stream.Seek(0);

        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        if (result.Lines is null || result.Lines.Count == 0)
        {
            return string.Empty;
        }

        List<OcrTextLine> lines = new(result.Lines.Count);
        foreach (OcrLine line in result.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            if (line.Words is { Count: > 0 } words)
            {
                double left = words.Min(w => w.BoundingRect.X);
                double top = words.Min(w => w.BoundingRect.Y);
                double right = words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                double bottom = words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
                lines.Add(new OcrTextLine(line.Text, (float)left, (float)top, (float)right, (float)bottom));
            }
            else
            {
                lines.Add(new OcrTextLine(line.Text, 0, lines.Count * 20, 0, (lines.Count + 1) * 20));
            }
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        return _config.Ocr.AutoMergeLines
            ? TextLineMerger.MergeLines(lines)
            : string.Join("\n", lines.Select(l => l.Text));
    }

    public Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _engine = null;
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _engine = null;
        }

        return ValueTask.CompletedTask;
    }

    private Windows.Media.Ocr.OcrEngine GetOrCreateEngine()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_engine is not null)
            {
                return _engine;
            }

            Windows.Media.Ocr.OcrEngine? created = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (created is null)
            {
                IReadOnlyList<Language> available = Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages;
                foreach (string tag in PreferredLanguageTags)
                {
                    Language? match = available.FirstOrDefault(l =>
                        l.LanguageTag.StartsWith(tag, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        created = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(match);
                        if (created is not null)
                        {
                            break;
                        }
                    }
                }

                created ??= available.Count > 0 ? Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(available[0]) : null;
            }

            _engine = created ?? throw new InvalidOperationException("系统未安装可用的 Windows OCR 语言包，请在设置中切换到 RapidOCR。");
            return _engine;
        }
    }
}
