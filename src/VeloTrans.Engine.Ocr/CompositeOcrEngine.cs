using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;

namespace VeloTrans.Engine.Ocr;

/// <summary>
/// 组合 OCR 引擎：按 <see cref="OcrConfig.Engine"/> 动态路由到 RapidOCR（默认离线模型）或 Windows OCR（系统组件）。
/// 切换引擎无需重启进程；<see cref="ReleaseAsync"/> 与 <see cref="DisposeAsync"/> 同时释放两者。
/// </summary>
public sealed class CompositeOcrEngine : IOcrEngine
{
    public const string RapidOcrName = "RapidOcr";
    public const string WindowsOcrName = "WindowsOcr";

    private readonly AppConfig _config;
    private readonly RapidOcrEngine _rapid;
    private readonly WinRtOcrEngine _winrt;

    public CompositeOcrEngine(AppConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _rapid = new RapidOcrEngine(config);
        _winrt = new WinRtOcrEngine(config);
    }

    public bool IsRapidLoaded => _rapid.IsLoaded;

    public IOcrEngine ActiveEngine
        => string.Equals(_config.Ocr.Engine, WindowsOcrName, StringComparison.OrdinalIgnoreCase)
            ? _winrt
            : _rapid;

    public Task<string> RecognizeAsync(ReadOnlyMemory<byte> imageData, CancellationToken cancellationToken = default)
        => ActiveEngine.RecognizeAsync(imageData, cancellationToken);

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(
            _rapid.ReleaseAsync(cancellationToken),
            _winrt.ReleaseAsync(cancellationToken)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _rapid.DisposeAsync().ConfigureAwait(false);
        await _winrt.DisposeAsync().ConfigureAwait(false);
    }
}
