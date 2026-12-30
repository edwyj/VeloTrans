using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 一段朗读专用的播放会话：WASAPI 共享模式 + 内存缓冲。所有成员线程安全；
/// 停止之后 <see cref="Add"/> 变为空操作，保证打断后不会再出声。
/// </summary>
internal sealed class AudioPlaybackSession : IAsyncDisposable
{
    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(10);

    private readonly TimeSpan _refillThreshold;
    private readonly object _sync = new();
    private WasapiOut? _out;
    private BufferedWaveProvider? _buffer;
    private bool _stopped;

    public AudioPlaybackSession(TimeSpan refillThreshold) => _refillThreshold = refillThreshold;

    /// <summary>首次收到音频时才打开设备；之后的采样率必须一致（同一模型）。</summary>
    public void EnsureDevice(int sampleRate)
    {
        lock (_sync)
        {
            if (_stopped || _buffer is not null)
            {
                return;
            }

            var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromSeconds(30),
                DiscardOnBufferOverflow = true,
                ReadFully = true, // 缓冲见底时输出静音而不是让渲染线程退出，后续句子可无缝续上
            };

            WasapiOut? device = null;
            try
            {
                device = new WasapiOut(AudioClientShareMode.Shared, true, 30);
                device.Init(buffer);
                device.Play();
            }
            catch (Exception ex)
            {
                device?.Dispose();
                throw new TtsPlaybackException($"无法打开音频设备：{ex.Message}", ex);
            }

            _buffer = buffer;
            _out = device;
        }
    }

    public void Add(TtsAudioClip clip)
    {
        lock (_sync)
        {
            if (_stopped || _buffer is null)
            {
                return;
            }

            float[] src = clip.Samples;
            byte[] bytes = new byte[src.Length * sizeof(float)];
            Span<float> dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = Math.Clamp(src[i], -0.99f, 0.99f);
            }

            _buffer.AddSamples(bytes, 0, bytes.Length);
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

    /// <summary>等待全部样本播放完。</summary>
    public async Task WaitUntilDrainedAsync(CancellationToken ct)
    {
        while (BufferedDuration() > TimeSpan.Zero)
        {
            await Task.Delay(DrainPollInterval, ct).ConfigureAwait(false);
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
