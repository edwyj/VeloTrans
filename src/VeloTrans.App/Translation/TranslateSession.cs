using System.Diagnostics;
using VeloTrans.Core;
using VeloTrans.Core.Engines;

namespace VeloTrans.App.Translation;

/// <summary>一次翻译的生命周期阶段。</summary>
public enum TranslatePhase
{
    /// <summary>原文为空，无内容。</summary>
    Idle = 0,
    /// <summary>防抖等待中，尚未发起请求。</summary>
    Pending = 1,
    /// <summary>请求已发出，等待或接收流式片段。</summary>
    Running = 2,
    Completed = 3,
    /// <summary>被 Esc / 隐藏窗口取消。</summary>
    Cancelled = 4,
    Failed = 5,
    /// <summary>语种组合不合法（如显式源语种与目标语种相同），未发请求。</summary>
    Invalid = 6,
}

/// <summary>会话状态通知；<see cref="Message"/> 为界面直接展示的附加说明，可为空。</summary>
public sealed record TranslateSessionState(TranslatePhase Phase, string? Message);

/// <summary>
/// 浮窗翻译会话的纯逻辑部分：300ms 防抖、请求抢占（每次新输入立即取消上一次未完成的流）、
/// 语种切换立即重译。不含任何 WPF 类型；事件可能在后台线程触发，由界面层自行切回 UI 线程。
/// </summary>
public sealed class TranslateSession : IAsyncDisposable
{
    /// <summary>原文修改后的默认防抖时长。</summary>
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(300);

    private readonly ILlmEngine _engine;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();

    // 以下字段仅在持有 _gate 时读写。
    private CancellationTokenSource? _cts;
    private string _text = string.Empty;
    private int _version;
    private bool _disposed;

    public TranslateSession(ILlmEngine engine, TimeSpan? debounce = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _debounce = debounce ?? DefaultDebounce;
        if (_debounce < TimeSpan.Zero || _debounce > TimeSpan.FromSeconds(10))
        {
            throw new ArgumentOutOfRangeException(nameof(debounce), "防抖时长应在 0~10 秒之间。");
        }
    }

    /// <summary>收到一个译文增量片段（界面应追加而非替换）。</summary>
    public event Action<string>? DeltaReceived;

    /// <summary>阶段变化。按发生顺序触发；被抢占的旧请求不会再发通知。</summary>
    public event Action<TranslateSessionState>? StateChanged;

    /// <summary>当前原文。</summary>
    public string SourceText => _text;

    public Language SourceLanguage { get; private set; } = Language.Auto;

    public Language TargetLanguage { get; private set; } = Language.Auto;

    /// <summary>更新原文：空白立即清空，否则启动防抖。</summary>
    public void SetText(string? text)
    {
        text ??= string.Empty;
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (_disposed || string.Equals(text, _text, StringComparison.Ordinal))
            {
                return;
            }

            _text = text;
            old = RestartNoLock(useDebounce: true);
            old?.Cancel();
            old?.Dispose();
        }
    }

    /// <summary>切换语种；原文非空时立即重译（跳过防抖）。</summary>
    public void SetLanguages(Language source, Language target)
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            SourceLanguage = source;
            TargetLanguage = target;
            if (string.IsNullOrWhiteSpace(_text))
            {
                return;
            }

            old = RestartNoLock(useDebounce: false);
            old?.Cancel();
            old?.Dispose();
        }
    }

    /// <summary>立即重译当前原文（如按 Enter）。进行中的流会被取消后重新发起。</summary>
    public void RetranslateNow()
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_text))
            {
                return;
            }

            old = RestartNoLock(useDebounce: false);
            old?.Cancel();
            old?.Dispose();
        }
    }

    /// <summary>取消进行中的翻译（防抖等待或流式输出）。</summary>
    public void Cancel()
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            old = _cts;
            _cts = null;
            _version++;
            if (old is null)
            {
                return;
            }

            old.Cancel();
            old.Dispose();
            var handlers = StateChanged;
            var state = new TranslateSessionState(TranslatePhase.Cancelled, null);
            if (handlers is not null)
            {
                TryInvoke(handlers, state, "StateChanged");
            }
        }
    }

    /// <summary>释放会话并取消进行中的请求。</summary>
    public ValueTask DisposeAsync()
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            old = _cts;
            _cts = null;
            _version++;
            old?.Cancel();
            old?.Dispose();
            DeltaReceived = null;
            StateChanged = null;
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ 内部

    /// <summary>
    /// 调用方持有 <see cref="_gate"/>。使旧请求失效、按需登记新请求，并同步发出首个状态通知。
    /// 返回被取代的旧 <see cref="CancellationTokenSource"/>（由调用方在适当时机 Cancel / Dispose）。
    /// </summary>
    private CancellationTokenSource? RestartNoLock(bool useDebounce)
    {
        CancellationTokenSource? old = _cts;
        _cts = null;
        int version = ++_version;

        // 先让旧请求失效，再发新状态，保证旧请求的尾部通知被版本号挡住。
        old?.Cancel();

        TranslateSessionState state;
        if (string.IsNullOrWhiteSpace(_text))
        {
            state = new TranslateSessionState(TranslatePhase.Idle, null);
        }
        else if (IsInvalidPairNoLock())
        {
            state = new TranslateSessionState(TranslatePhase.Invalid, "源语种与目标语种相同");
        }
        else
        {
            bool debounce = useDebounce && _debounce > TimeSpan.Zero;
            state = new TranslateSessionState(debounce ? TranslatePhase.Pending : TranslatePhase.Running, null);

            CancellationTokenSource cts = new();
            _cts = cts;
            // Task.Run：让请求在锁外启动，首个状态通知先于任何流式片段到达界面。
            _ = debounce
                ? Task.Run(() => StartAfterDebounceAsync(cts, version))
                : Task.Run(() => RunAsync(cts, version));
        }

        var handlers = StateChanged;
        if (handlers is not null)
        {
            TryInvoke(handlers, state, "StateChanged");
        }

        return old;
    }

    private bool IsInvalidPairNoLock()
        => SourceLanguage != Language.Auto
           && TargetLanguage != Language.Auto
           && SourceLanguage == TargetLanguage;

    private async Task StartAfterDebounceAsync(CancellationTokenSource cts, int version)
    {
        try
        {
            await Task.Delay(_debounce, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        bool start;
        lock (_gate)
        {
            start = !_disposed && version == _version && ReferenceEquals(_cts, cts);
        }

        if (start)
        {
            await RunAsync(cts, version).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationTokenSource cts, int version)
    {
        TranslationRequest request;
        lock (_gate)
        {
            request = new TranslationRequest(_text, SourceLanguage, TargetLanguage);
        }

        CancellationToken token = cts.Token;
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            await foreach (string chunk in _engine.TranslateStreamAsync(request, token).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(chunk))
                {
                    continue;
                }

                lock (_gate)
                {
                    if (_disposed || version != _version || !ReferenceEquals(_cts, cts))
                    {
                        return;
                    }

                    var deltaHandlers = DeltaReceived;
                    if (deltaHandlers is not null)
                    {
                        TryInvoke(deltaHandlers, chunk, "DeltaReceived");
                    }
                }
            }

            RaiseFor(new TranslateSessionState(
                         TranslatePhase.Completed,
                         $"完成 ({stopwatch.Elapsed.TotalSeconds:0.00}s)"),
                     cts, version);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 被新输入抢占或用户取消：新状态已先行发出，这里保持沉默。
        }
        catch (Exception ex)
        {
            RaiseFor(new TranslateSessionState(TranslatePhase.Failed, FirstLine(ex.Message)), cts, version);
        }
        finally
        {
            // 此时 _cts 已被替换或清空，不会再有人 Cancel 这个实例，可以安全释放。
            cts.Dispose();
        }
    }

    /// <summary>仅当该请求仍是当前请求时才通知（挡住被抢占请求的尾部通知）。</summary>
    private void RaiseFor(TranslateSessionState state, CancellationTokenSource cts, int version)
    {
        lock (_gate)
        {
            if (_disposed || version != _version || !ReferenceEquals(_cts, cts))
            {
                return;
            }

            _cts = null;
            var handlers = StateChanged;
            if (handlers is not null)
            {
                TryInvoke(handlers, state, "StateChanged");
            }
        }
    }

    private static void TryInvoke<T>(Action<T> handlers, T value, string eventName)
    {
        try
        {
            handlers.Invoke(value);
        }
        catch (Exception ex)
        {
            // 界面处理器异常不能打断翻译流程。
            Trace.WriteLine($"[VeloTrans] {eventName} 处理器异常：{ex.Message}");
        }
    }

    private static string FirstLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "未知错误";
        }

        string text = message.Trim();
        int newline = text.IndexOfAny(['\r', '\n']);
        return newline < 0 ? text : text[..newline];
    }
}
