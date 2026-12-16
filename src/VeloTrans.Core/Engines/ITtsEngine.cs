namespace VeloTrans.Core.Engines;

/// <summary>离线 TTS 引擎（纯 CPU，懒加载 + 空闲释放）。</summary>
public interface ITtsEngine : IAsyncDisposable
{
    /// <summary>合成并播放文本；再次调用或 <see cref="StopAsync"/> 会立即打断前序朗读。完成后返回。</summary>
    Task SpeakAsync(string text, Language language, CancellationToken cancellationToken = default);

    /// <summary>毫秒级停止当前播放并取消未合成的队列。</summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>释放底层 ONNX 资源。</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);
}
