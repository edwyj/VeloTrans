using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 一段朗读专用的播放会话：WASAPI 共享模式 + 内存缓冲。所有成员线程安全；
/// 停止之后 <see cref="Add"/> 变为空操作，保证打断后不会再出声。
/// 通过预热静音 + 首段前导静音 + 尾部排空等待，避免声卡/蓝牙冷唤醒吞首字或截尾音。
/// </summary>
internal sealed class AudioPlaybackSession : IAsyncDisposable
{
    internal static readonly TimeSpan DefaultLeadingSilence = TimeSpan.FromMilliseconds(280);
    internal static readonly TimeSpan MinSafetyLead = TimeSpan.FromMilliseconds(30);
    internal static readonly TimeSpan DefaultTrailingDrain = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(10);

    private readonly TimeSpan _refillThreshold;
    private readonly TimeSpan _leadingSilence;
    private readonly TimeSpan _trailingDrain;
    private readonly object _sync = new();
    private WasapiOut? _out;
    private BufferedWaveProvider? _buffer;
    private int _sampleRate;
    private long _playStartTimestamp;
    private bool _firstClipAdded;
    private bool _stopped;

    public AudioPlaybackSession(
        TimeSpan refillThreshold,
        TimeSpan? leadingSilence = null,
        TimeSpan? trailingDrain = null)
    {
        _refillThreshold = refillThreshold;
        _leadingSilence = leadingSilence ?? DefaultLeadingSilence;
        _trailingDrain = trailingDrain ?? DefaultTrailingDrain;
    }

    /// <summary>计算首段音频前还需补足的静音采样点数。</summary>
    internal static int ComputeLeadingSilenceSamples(
        int sampleRate,
        TimeSpan requiredLead,
        TimeSpan elapsedSincePlay,
        TimeSpan minSafetyLead)
    {
        if (sampleRate <= 0 || (requiredLead <= TimeSpan.Zero && minSafetyLead <= TimeSpan.Zero))
        {
            return 0;
        }

        TimeSpan remaining = requiredLead - elapsedSincePlay;
        TimeSpan effective = remaining > minSafetyLead ? remaining : minSafetyLead;
        return effective <= TimeSpan.Zero
            ? 0
            : (int)Math.Ceiling((decimal)effective.Ticks * sampleRate / TimeSpan.TicksPerSecond);
    }

    /// <summary>分配并填充 PCM float 字节缓冲（前置静音 + 限幅样本）。</summary>
    internal static byte[] BuildPcmBytes(ReadOnlySpan<float> samples, int leadingSilenceSamples)
    {
        int lead = Math.Max(0, leadingSilenceSamples);
        byte[] bytes = new byte[(lead + samples.Length) * sizeof(float)];
        Span<float> dst = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        for (int i = 0; i < samples.Length; i++)
        {
            dst[lead + i] = Math.Clamp(samples[i], -0.99f, 0.99f);
        }

        return bytes;
    }

    /// <summary>
    /// 提前打开音频设备并开始输出静音（<c>ReadFully = true</c>），在首句合成期间并行唤醒声卡/蓝牙。
    /// </summary>
    public void PreWarm(int sampleRate)
    {
        lock (_sync)
        {
            if (_stopped || _buffer is not null || sampleRate <= 0)
            {
                return;
            }

            BufferedWaveProvider buffer = CreateBuffer(sampleRate);
            WasapiOut device = CreateAndStartDevice(buffer);
            _buffer = buffer;
            _out = device;
            _sampleRate = sampleRate;
            _playStartTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>兼容旧调用入口：转发至 <see cref="PreWarm"/>。</summary>
    public void EnsureDevice(int sampleRate) => PreWarm(sampleRate);

    public void Add(TtsAudioClip clip)
    {
        WasapiOut? staleDevice = null;
        lock (_sync)
        {
            if (_stopped || clip.Samples.Length == 0 || clip.SampleRate <= 0)
            {
                return;
            }

            if (_buffer is not null && _sampleRate != clip.SampleRate)
            {
                staleDevice = _out;
                _out = null;
                _buffer.ClearBuffer();
                _buffer = null;
                _sampleRate = 0;
                _playStartTimestamp = 0;
                _firstClipAdded = false;
            }

            if (_buffer is null)
            {
                int leadSamples = ComputeLeadingSilenceSamples(
                    clip.SampleRate, _leadingSilence, TimeSpan.Zero, MinSafetyLead);
                byte[] bytes = BuildPcmBytes(clip.Samples, leadSamples);

                BufferedWaveProvider buffer = CreateBuffer(clip.SampleRate);
                buffer.AddSamples(bytes, 0, bytes.Length);
                WasapiOut device = CreateAndStartDevice(buffer);

                _buffer = buffer;
                _out = device;
                _sampleRate = clip.SampleRate;
                _playStartTimestamp = Stopwatch.GetTimestamp();
                _firstClipAdded = true;
            }
            else if (!_firstClipAdded)
            {
                TimeSpan elapsed = _playStartTimestamp != 0
                    ? Stopwatch.GetElapsedTime(_playStartTimestamp)
                    : TimeSpan.Zero;
                int leadSamples = ComputeLeadingSilenceSamples(
                    clip.SampleRate, _leadingSilence, elapsed, MinSafetyLead);
                byte[] bytes = BuildPcmBytes(clip.Samples, leadSamples);

                _buffer.AddSamples(bytes, 0, bytes.Length);
                _firstClipAdded = true;
            }
            else
            {
                byte[] bytes = BuildPcmBytes(clip.Samples, 0);
                _buffer.AddSamples(bytes, 0, bytes.Length);
            }
        }

        if (staleDevice is not null)
        {
            _ = Task.Run(() => DisposeDevice(staleDevice));
        }
    }

    private static BufferedWaveProvider CreateBuffer(int sampleRate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        return new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(30),
            DiscardOnBufferOverflow = true,
            ReadFully = true, // 缓冲见底时输出静音而不是让渲染线程退出，后续句子可无缝续上
        };
    }

    private static WasapiOut CreateAndStartDevice(BufferedWaveProvider buffer)
    {
        WasapiOut? device = null;
        try
        {
            device = new WasapiOut(AudioClientShareMode.Shared, true, 30);
            device.Init(buffer);
            device.Play();
            return device;
        }
        catch (Exception ex)
        {
            device?.Dispose();
            throw new TtsPlaybackException($"无法打开音频设备：{ex.Message}", ex);
        }
    }

    /// <summary>等待缓冲里的余量低于补充阈值（下一句可以写入了）。</summary>
    public async Task WaitUntilBelowAsync(CancellationToken ct)
    {
        while (BufferedDuration() > _refillThreshold)
        {
            await Task.Delay(DrainPollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>等待全部样本播放完，并额外排空 WASAPI 硬件/混音缓冲避免截尾音。</summary>
    public async Task WaitUntilDrainedAsync(CancellationToken ct)
    {
        while (BufferedDuration() > TimeSpan.Zero)
        {
            await Task.Delay(DrainPollInterval, ct).ConfigureAwait(false);
        }

        bool shouldTailDrain;
        lock (_sync)
        {
            shouldTailDrain = !_stopped && _firstClipAdded && _trailingDrain > TimeSpan.Zero;
        }

        if (shouldTailDrain)
        {
            await Task.Delay(_trailingDrain, ct).ConfigureAwait(false);
        }
    }

    private TimeSpan BufferedDuration()
    {
        lock (_sync)
        {
            if (_stopped)
            {
                return TimeSpan.Zero;
            }

            return _buffer?.BufferedDuration ?? TimeSpan.Zero;
        }
    }

    public async ValueTask DisposeAsync()
    {
        WasapiOut? device;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            device = _out;
            _out = null;
            _buffer?.ClearBuffer();
            _buffer = null;
            _sampleRate = 0;
            _playStartTimestamp = 0;
        }

        if (device is not null)
        {
            // Stop 会等待渲染线程退出，放到线程池，避免在调用方线程上同步阻塞。
            await Task.Run(() => DisposeDevice(device)).ConfigureAwait(false);
        }
    }

    private static void DisposeDevice(WasapiOut device)
    {
        try
        {
            device.Stop();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 停止音频播放异常（忽略）：{ex.Message}");
        }

        try
        {
            device.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 释放音频设备异常（忽略）：{ex.Message}");
        }
    }
}
