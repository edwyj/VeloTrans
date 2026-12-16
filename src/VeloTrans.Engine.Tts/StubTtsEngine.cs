using VeloTrans.Core;
using VeloTrans.Core.Engines;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// M1-1 占位实现：不合成、不播放、不占资源。真实的 sherpa-onnx 引擎在后续批次实现。
/// </summary>
public sealed class StubTtsEngine : ITtsEngine
{
    public Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
