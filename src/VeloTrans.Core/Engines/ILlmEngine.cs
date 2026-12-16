namespace VeloTrans.Core.Engines;

/// <summary>翻译引擎（由 llama-server 子进程托管实现，主进程内不得初始化 GPU 上下文）。</summary>
public interface ILlmEngine : IAsyncDisposable
{
    /// <summary>当前状态快照。</summary>
    EngineStatusSnapshot CurrentStatus { get; }

    /// <summary>状态变化时触发。处理器应轻量，不得阻塞。</summary>
    event EventHandler<EngineStatusSnapshot>? StatusChanged;

    /// <summary>
    /// 流式翻译，按增量片段产出译文。新请求到来时通过 <paramref name="cancellationToken"/> 立即抢占前序请求。
    /// </summary>
    IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>停止子进程并归还全部显存（空闲回收 / 显存礼让 / 手动释放）。</summary>
    Task ReleaseAsync(CancellationToken cancellationToken = default);

    /// <summary>切换设备策略（自动 / 强制 CPU）。</summary>
    Task SetDeviceModeAsync(DeviceMode mode, CancellationToken cancellationToken = default);
}
