namespace VeloTrans.Core.Engines;

/// <summary>离线 OCR 引擎（纯 CPU，懒加载 + 空闲释放）。</summary>
public interface IOcrEngine : IAsyncDisposable
{
    /// <summary>识别一张编码后的图片（PNG/BMP 等，解码由实现负责）并返回文本；无结果返回空字符串。</summary>
    Task<string> RecognizeAsync(ReadOnlyMemory<byte> imageData, CancellationToken cancellationToken = default);

    /// <summary>释放底层 ONNX 资源。</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);
}
