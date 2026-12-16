using VeloTrans.Core;
using VeloTrans.Core.Engines;

namespace VeloTrans.Engine.Ocr;

/// <summary>
/// M1-1 占位实现：不识别，恒返回空字符串。真实的 RapidOcrNet 引擎在后续批次实现。
/// </summary>
public sealed class StubOcrEngine : IOcrEngine
{
    public Task<string> RecognizeAsync(ReadOnlyMemory<byte> imageData, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(string.Empty);
    }

    public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
