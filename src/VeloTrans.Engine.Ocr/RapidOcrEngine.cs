using System.Diagnostics;
using RapidOcrNet;
using SkiaSharp;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Engines;
using VeloTrans.Core.Paths;

namespace VeloTrans.Engine.Ocr;

/// <summary>
/// RapidOCR（PP-OCRv6 Multilingual）离线识别引擎：纯 CPU（ONNX Runtime），懒加载 + 空闲释放。
/// 使用 <see cref="RapidOcrModelSet.PPOCRv6Small"/> 的归一化参数与 <see cref="RapidOcrOptions.PPOCRv6"/> 预处理预设，
/// 单个模型覆盖中 / 英 / 日。
/// </summary>
public sealed class RapidOcrEngine : IOcrEngine
{
    private const int NumThreads = 4;

    private const string DetFile = "PP-OCRv6_det_small.onnx";
    private const string ClsFile = "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx";
    private const string RecFile = "PP-OCRv6_rec_small.onnx";
    private const string DictFile = "ppocrv6_dict.txt";

    private static readonly string[] RequiredFiles = [DetFile, ClsFile, RecFile, DictFile];

    private readonly AppConfig _config;
    private readonly TimeSpan _idleCheckInterval;

    private readonly object _gate = new();
    private readonly object _nativeSync = new();
    private readonly SemaphoreSlim _loading = new(1, 1);
    private readonly CancellationTokenSource _idleCts = new();

    private RapidOcr? _ocr;
    private string? _loadedModelDir;
    private Task? _idleLoop;
    private long _lastUsedTicks;
    private bool _disposed;

    public RapidOcrEngine(AppConfig config, TimeSpan? idleCheckInterval = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _idleCheckInterval = idleCheckInterval ?? TimeSpan.FromSeconds(1);
        if (_idleCheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleCheckInterval), "空闲检查间隔必须为正。");
        }
    }

    /// <summary>模型当前是否已加载到内存。</summary>
    public bool IsLoaded
    {
        get
        {
            lock (_gate)
            {
                return _ocr is not null;
            }
        }
    }

    public async Task<string> RecognizeAsync(ReadOnlyMemory<byte> imageData, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (imageData.IsEmpty)
        {
            return string.Empty;
        }

        using SKBitmap bitmap = SKBitmap.Decode(imageData.Span)
            ?? throw new InvalidDataException("无法解码待识别的图片数据。");

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return string.Empty;
        }

        (RapidOcr Ocr, object NativeSync) session = await GetOrCreateAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            OcrResult result = await Task.Run(() =>
            {
                lock (session.NativeSync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return session.Ocr.Detect(bitmap, RapidOcrOptions.PPOCRv6);
                }
            }, cancellationToken).ConfigureAwait(false);

            if (result.TextBlocks is null || result.TextBlocks.Length == 0)
            {
                return string.Empty;
            }

            List<OcrTextLine> lines = new(result.TextBlocks.Length);
            foreach (TextBlock block in result.TextBlocks)
            {
                if (string.IsNullOrWhiteSpace(block.Text))
                {
                    continue;
                }

                SKPointI[]? pts = block.BoxPoints;
                if (pts is { Length: > 0 })
                {
                    float left = pts.Min(p => p.X);
                    float top = pts.Min(p => p.Y);
                    float right = pts.Max(p => p.X);
                    float bottom = pts.Max(p => p.Y);
                    lines.Add(new OcrTextLine(block.Text, left, top, right, bottom));
                }
                else
                {
                    lines.Add(new OcrTextLine(block.Text, 0, lines.Count * 20, 0, (lines.Count + 1) * 20));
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
        finally
        {
            Touch();
        }
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        RapidOcr? ocr;
        lock (_gate)
        {
            ocr = _ocr;
            _ocr = null;
            _loadedModelDir = null;
        }

        if (ocr is not null)
        {
            await Task.Run(() => DisposeNative(ocr), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _idleCts.Cancel();
            loop = _idleLoop;
            _idleLoop = null;
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] OCR 空闲回收循环异常（忽略）：{ex.Message}");
            }
        }

        RapidOcr? ocr;
        lock (_gate)
        {
            ocr = _ocr;
            _ocr = null;
            _loadedModelDir = null;
        }

        if (ocr is not null)
        {
            await Task.Run(() => DisposeNative(ocr)).ConfigureAwait(false);
        }

        _idleCts.Dispose();
    }

    // ------------------------------------------------------------------ 懒加载与空闲回收

    private void Touch() => Volatile.Write(ref _lastUsedTicks, Environment.TickCount64);

    private async Task<(RapidOcr Ocr, object NativeSync)> GetOrCreateAsync(CancellationToken ct)
    {
        string modelDir = _config.Ocr.ModelDir?.Trim() ?? string.Empty;
        if (modelDir.Length == 0)
        {
            throw new InvalidOperationException("未配置 OCR 模型目录（ocr.ModelDir）。");
        }

        string resolved = PathResolver.ResolvePath(modelDir);
        string[] missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(resolved, f))).ToArray();
        if (missing.Length > 0)
        {
            throw new FileNotFoundException($"OCR 模型文件缺失：{string.Join("、", missing)}（目录：{resolved}）");
        }

        await _loading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RapidOcr? stale = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_ocr is not null && string.Equals(_loadedModelDir, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    Touch();
                    return (_ocr, _nativeSync);
                }

                stale = _ocr;
                _ocr = null;
                _loadedModelDir = null;
                Touch();
                _idleLoop ??= Task.Run(IdleLoopAsync);
            }

            if (stale is not null)
            {
                await Task.Run(() => DisposeNative(stale), ct).ConfigureAwait(false);
            }

            RapidOcr created = await Task.Run(() => CreateNative(resolved), ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_disposed)
                {
                    _ocr = created;
                    _loadedModelDir = resolved;
                    Touch();
                    return (created, _nativeSync);
                }
            }

            await Task.Run(() => DisposeNative(created)).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(RapidOcrEngine));
        }
        finally
        {
            _loading.Release();
        }
    }

    private static RapidOcr CreateNative(string modelDir)
    {
        string P(string name) => Path.Combine(modelDir, name);

        var modelSet = RapidOcrModelSet.PPOCRv6Small with
        {
            DetModelPath = P(DetFile),
            ClsModelPath = P(ClsFile),
            RecModelPath = P(RecFile),
            KeysPath = P(DictFile),
        };

        var ocr = new RapidOcr();
        try
        {
            using var sessionOptions = RapidOcr.GetDefaultSessionOptions(numThread: NumThreads);
            ocr.InitModels(modelSet, sessionOptions);
            return ocr;
        }
        catch
        {
            ocr.Dispose();
            throw;
        }
    }

    private void DisposeNative(RapidOcr ocr)
    {
        lock (_nativeSync)
        {
            ocr.Dispose();
        }
    }

    private async Task IdleLoopAsync()
    {
        using PeriodicTimer timer = new(_idleCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_idleCts.Token).ConfigureAwait(false))
            {
                RapidOcr? ocr = TakeIfIdle();
                if (ocr is not null)
                {
                    await Task.Run(() => DisposeNative(ocr)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // DisposeAsync 取消后的正常退出路径。
        }
    }

    private RapidOcr? TakeIfIdle()
    {
        lock (_gate)
        {
            if (_disposed || _ocr is null)
            {
                return null;
            }

            double timeoutSeconds = Math.Max(0, _config.Ocr.IdleTimeoutSeconds);
            if (timeoutSeconds <= 0
                || Environment.TickCount64 - Volatile.Read(ref _lastUsedTicks) < timeoutSeconds * 1000)
            {
                return null;
            }

            RapidOcr ocr = _ocr;
            _ocr = null;
            _loadedModelDir = null;
            return ocr;
        }
    }
}
