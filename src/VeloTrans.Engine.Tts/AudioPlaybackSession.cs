using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VeloTrans.Engine.Tts;

/// <summary>
/// 一段朗读专用的播放会话：WASAPI 共享模式 + 内存缓冲 + 纯托管高质量重采样（匹配系统混音采样率）。
/// 所有成员线程安全；停止之后 <see cref="Add"/> 变为空操作，保证打断后不会再出声。
/// 通过 100 ms WASAPI 缓冲、软限幅（tanh）、首尾静音修剪与 5 ms 余弦淡入淡出，消除偶发电流杂音与拼接爆音。
/// </summary>
internal sealed class AudioPlaybackSession : IAsyncDisposable
{
    internal static readonly TimeSpan DefaultLeadingSilence = TimeSpan.FromMilliseconds(280);
    internal static readonly TimeSpan MinSafetyLead = TimeSpan.FromMilliseconds(30);
    internal static readonly TimeSpan DefaultTrailingDrain = TimeSpan.FromMilliseconds(200);
    internal const float MaxGain = 2.0f;

    private const int WasapiLatencyMs = 100;
    private const int EdgeFadeMs = 5;
    private const int KeepLeadSilenceMs = 15;
    private const int KeepTailSilenceMs = 35;
    private const float SilenceAmplitudeThreshold = 0.002f;
    private const float SoftLimitKnee = 0.85f;
    private const float SoftLimitHeadroom = 0.12f;

    internal static readonly TimeSpan DefaultBufferDuration = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(10);

    private static readonly Func<float> DefaultVolumeProvider = static () => 1f;

    private readonly TimeSpan _refillThreshold;
    private readonly TimeSpan _leadingSilence;
    private readonly TimeSpan _trailingDrain;
    private readonly TimeSpan _bufferDuration;
    private readonly Func<float> _volumeProvider;
    private readonly object _sync = new();
    private MMDevice? _endpoint;
    private WasapiOut? _out;
    private BufferedWaveProvider? _buffer;
    private int _sampleRate;
    private long _playStartTimestamp;
    private bool _firstClipAdded;
    private bool _stopped;

    internal TimeSpan BufferDuration => _bufferDuration;

    public AudioPlaybackSession(
        TimeSpan refillThreshold,
        TimeSpan? leadingSilence = null,
        TimeSpan? trailingDrain = null,
        Func<float>? volumeProvider = null,
        TimeSpan? bufferDuration = null)
    {
        _refillThreshold = refillThreshold;
        _leadingSilence = leadingSilence ?? DefaultLeadingSilence;
        _trailingDrain = trailingDrain ?? DefaultTrailingDrain;
        _volumeProvider = volumeProvider ?? DefaultVolumeProvider;
        _bufferDuration = bufferDuration is { } d && d > TimeSpan.Zero ? d : DefaultBufferDuration;
    }

    /// <summary>实时音量增益节点：每块读取最新音量并在块内做线性斜坡过渡，消除拖动滑块时的拉链噪声。</summary>
    internal sealed class LiveGainSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly Func<float> _volumeProvider;
        private float _currentGain;
        private bool _initialized;

        public LiveGainSampleProvider(ISampleProvider source, Func<float> volumeProvider)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _volumeProvider = volumeProvider ?? throw new ArgumentNullException(nameof(volumeProvider));
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        private static float ApplyGain(float sample, float gain)
            => gain > 1f ? SoftLimitSample(sample * gain) : sample * gain;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            if (read <= 0)
            {
                return read;
            }

            float rawTarget = _volumeProvider();
            float targetGain = float.IsFinite(rawTarget) ? Math.Clamp(rawTarget, 0f, MaxGain) : 1f;

            if (!_initialized)
            {
                _currentGain = targetGain;
                _initialized = true;
            }

            float startGain = _currentGain;
            if (MathF.Abs(targetGain - startGain) < 0.0001f)
            {
                if (MathF.Abs(targetGain - 1f) < 0.0001f)
                {
                    _currentGain = 1f;
                    return read;
                }

                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] = ApplyGain(buffer[offset + i], targetGain);
                }

                _currentGain = targetGain;
                return read;
            }

            int channels = Math.Max(1, WaveFormat.Channels);
            int frames = read / channels;
            if (frames <= 1)
            {
                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] = ApplyGain(buffer[offset + i], targetGain);
                }

                _currentGain = targetGain;
                return read;
            }

            float delta = targetGain - startGain;
            for (int f = 0; f < frames; f++)
            {
                float gain = startGain + delta * (f + 1) / frames;
                int baseIndex = offset + f * channels;
                for (int ch = 0; ch < channels; ch++)
                {
                    buffer[baseIndex + ch] = ApplyGain(buffer[baseIndex + ch], gain);
                }
            }

            int tailStart = offset + frames * channels;
            for (int i = tailStart; i < offset + read; i++)
            {
                buffer[i] = ApplyGain(buffer[i], targetGain);
            }

            _currentGain = targetGain;
            return read;
        }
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

    /// <summary>平滑软限幅：阈值内线性无损，超过 0.85 使用 tanh 渐近压至 0.97，避免硬削波高频杂音。</summary>
    internal static float SoftLimitSample(float sample)
    {
        if (!float.IsFinite(sample))
        {
            return 0f;
        }

        float abs = MathF.Abs(sample);
        if (abs <= SoftLimitKnee)
        {
            return sample;
        }

        float limited = SoftLimitKnee + SoftLimitHeadroom * MathF.Tanh((abs - SoftLimitKnee) / SoftLimitHeadroom);
        return MathF.CopySign(limited, sample);
    }

    /// <summary>裁去首尾过长静音（保留短呼吸余量），让句间衔接更紧凑自然。</summary>
    internal static ReadOnlySpan<float> TrimEdgeSilence(
        ReadOnlySpan<float> samples,
        int sampleRate,
        int keepLeadMs = KeepLeadSilenceMs,
        int keepTailMs = KeepTailSilenceMs,
        float threshold = SilenceAmplitudeThreshold)
    {
        if (samples.IsEmpty || sampleRate <= 0)
        {
            return samples;
        }

        int first = -1;
        for (int i = 0; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) >= threshold)
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return samples;
        }

        int last = first;
        for (int i = samples.Length - 1; i > first; i--)
        {
            if (MathF.Abs(samples[i]) >= threshold)
            {
                last = i;
                break;
            }
        }

        int keepLead = Math.Max(0, sampleRate * keepLeadMs / 1000);
        int keepTail = Math.Max(0, sampleRate * keepTailMs / 1000);
        int start = Math.Max(0, first - keepLead);
        int end = Math.Min(samples.Length, last + 1 + keepTail);
        return samples[start..end];
    }

    /// <summary>分配并填充 PCM float 字节缓冲（前置静音 + 软限幅样本 + 首尾余弦淡入淡出 + 句间静音）。</summary>
    internal static byte[] BuildPcmBytes(
        ReadOnlySpan<float> samples,
        int leadingSilenceSamples,
        int trailingSilenceSamples = 0,
        int fadeSamples = 0)
    {
        int lead = Math.Max(0, leadingSilenceSamples);
        int trail = Math.Max(0, trailingSilenceSamples);
        byte[] bytes = new byte[(lead + samples.Length + trail) * sizeof(float)];
        Span<float> dst = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());

        for (int i = 0; i < samples.Length; i++)
        {
            dst[lead + i] = SoftLimitSample(samples[i]);
        }

        if (fadeSamples > 0 && samples.Length >= 2)
        {
            int fade = Math.Min(fadeSamples, samples.Length / 2);
            for (int i = 0; i < fade; i++)
            {
                float gain = 0.5f * (1f - MathF.Cos(MathF.PI * i / fade));
                dst[lead + i] *= gain;
                dst[lead + samples.Length - 1 - i] *= gain;
            }
        }

        return bytes;
    }

    /// <summary>
    /// 流式 PCM 分块编码（不裁静音、不做逐块淡出），仅在首块可选淡入、末块可选淡出，
    /// 避免 80 ms 流式分块产生周期性点击或音量起伏。
    /// </summary>
    internal static byte[] BuildStreamChunkPcmBytes(
        ReadOnlySpan<float> samples,
        int leadingSilenceSamples,
        int fadeInSamples = 0,
        int fadeOutSamples = 0)
    {
        int lead = Math.Max(0, leadingSilenceSamples);
        byte[] bytes = new byte[(lead + samples.Length) * sizeof(float)];
        Span<float> dst = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());

        for (int i = 0; i < samples.Length; i++)
        {
            dst[lead + i] = SoftLimitSample(samples[i]);
        }

        if (fadeInSamples > 0 && samples.Length >= 2)
        {
            int fade = Math.Min(fadeInSamples, samples.Length);
            for (int i = 0; i < fade; i++)
            {
                float gain = 0.5f * (1f - MathF.Cos(MathF.PI * i / fade));
                dst[lead + i] *= gain;
            }
        }

        if (fadeOutSamples > 0 && samples.Length >= 2)
        {
            int fade = Math.Min(fadeOutSamples, samples.Length);
            for (int i = 0; i < fade; i++)
            {
                float gain = 0.5f * (1f - MathF.Cos(MathF.PI * i / fade));
                dst[lead + samples.Length - 1 - i] *= gain;
            }
        }

        return bytes;
    }

    /// <summary>
    /// 写入连续流式 PCM 采样块（如 Qwen3-TTS 24 kHz 流式输出）。
    /// 仅在首段可听块补足前置静音并施加 5 ms 余弦淡入，后续块无缝拼接。
    /// </summary>
    public void AddRawStreamChunk(
        ReadOnlySpan<float> samples,
        int sampleRate,
        bool isFirstAudibleChunk = false,
        bool isFinalChunk = false)
    {
        WasapiOut? staleDevice = null;
        MMDevice? staleEndpoint = null;
        lock (_sync)
        {
            if (_stopped || samples.IsEmpty || sampleRate <= 0)
            {
                return;
            }

            if (_buffer is not null && _sampleRate != sampleRate)
            {
                staleDevice = _out;
                staleEndpoint = _endpoint;
                _out = null;
                _endpoint = null;
                _buffer.ClearBuffer();
                _buffer = null;
                _sampleRate = 0;
                _playStartTimestamp = 0;
                _firstClipAdded = false;
            }

            int fadeIn = isFirstAudibleChunk ? Math.Min(sampleRate * EdgeFadeMs / 1000, samples.Length / 2) : 0;
            int fadeOut = isFinalChunk ? Math.Min(sampleRate * EdgeFadeMs / 1000, samples.Length / 2) : 0;

            if (_buffer is null)
            {
                int leadSamples = ComputeLeadingSilenceSamples(
                    sampleRate, _leadingSilence, TimeSpan.Zero, MinSafetyLead);
                byte[] bytes = BuildStreamChunkPcmBytes(samples, leadSamples, fadeIn, fadeOut);

                BufferedWaveProvider buffer = CreateBuffer(sampleRate);
                buffer.AddSamples(bytes, 0, bytes.Length);
                WasapiOut device = CreateAndStartDevice(buffer, out MMDevice? endpoint);

                _buffer = buffer;
                _out = device;
                _endpoint = endpoint;
                _sampleRate = sampleRate;
                _playStartTimestamp = Stopwatch.GetTimestamp();
                _firstClipAdded = true;
            }
            else if (!_firstClipAdded)
            {
                TimeSpan elapsed = _playStartTimestamp != 0
                    ? Stopwatch.GetElapsedTime(_playStartTimestamp)
                    : TimeSpan.Zero;
                int leadSamples = ComputeLeadingSilenceSamples(
                    sampleRate, _leadingSilence, elapsed, MinSafetyLead);
                byte[] bytes = BuildStreamChunkPcmBytes(samples, leadSamples, fadeIn, fadeOut);

                _buffer.AddSamples(bytes, 0, bytes.Length);
                _firstClipAdded = true;
            }
            else
            {
                byte[] bytes = BuildStreamChunkPcmBytes(samples, 0, fadeIn, fadeOut);
                _buffer.AddSamples(bytes, 0, bytes.Length);
            }
        }

        if (staleDevice is not null || staleEndpoint is not null)
        {
            _ = Task.Run(() => DisposeDevice(staleDevice, staleEndpoint));
        }
    }

    /// <summary>在连续流式段落之间追加一小段静音。</summary>
    public void AddTrailingSilence(TimeSpan duration, int sampleRate)
    {
        if (duration <= TimeSpan.Zero || sampleRate <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_stopped || _buffer is null || _sampleRate != sampleRate)
            {
                return;
            }

            int count = (int)Math.Round(duration.TotalSeconds * sampleRate);
            if (count <= 0)
            {
                return;
            }

            byte[] silence = new byte[count * sizeof(float)];
            _buffer.AddSamples(silence, 0, silence.Length);
        }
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
            WasapiOut device = CreateAndStartDevice(buffer, out MMDevice? endpoint);
            _buffer = buffer;
            _out = device;
            _endpoint = endpoint;
            _sampleRate = sampleRate;
            _playStartTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>兼容旧调用入口：转发至 <see cref="PreWarm"/>。</summary>
    public void EnsureDevice(int sampleRate) => PreWarm(sampleRate);

    public void Add(TtsAudioClip clip, TimeSpan trailingPause = default)
    {
        WasapiOut? staleDevice = null;
        MMDevice? staleEndpoint = null;
        lock (_sync)
        {
            if (_stopped || clip.Samples.Length == 0 || clip.SampleRate <= 0)
            {
                return;
            }

            if (_buffer is not null && _sampleRate != clip.SampleRate)
            {
                staleDevice = _out;
                staleEndpoint = _endpoint;
                _out = null;
                _endpoint = null;
                _buffer.ClearBuffer();
                _buffer = null;
                _sampleRate = 0;
                _playStartTimestamp = 0;
                _firstClipAdded = false;
            }

            ReadOnlySpan<float> trimmed = TrimEdgeSilence(clip.Samples, clip.SampleRate);
            if (trimmed.IsEmpty)
            {
                trimmed = clip.Samples;
            }

            int fadeSamples = Math.Min(clip.SampleRate * EdgeFadeMs / 1000, trimmed.Length / 4);
            int trailSamples = trailingPause > TimeSpan.Zero
                ? (int)Math.Round(trailingPause.TotalSeconds * clip.SampleRate)
                : 0;

            if (_buffer is null)
            {
                int leadSamples = ComputeLeadingSilenceSamples(
                    clip.SampleRate, _leadingSilence, TimeSpan.Zero, MinSafetyLead);
                byte[] bytes = BuildPcmBytes(trimmed, leadSamples, trailSamples, fadeSamples);

                BufferedWaveProvider buffer = CreateBuffer(clip.SampleRate);
                buffer.AddSamples(bytes, 0, bytes.Length);
                WasapiOut device = CreateAndStartDevice(buffer, out MMDevice? endpoint);

                _buffer = buffer;
                _out = device;
                _endpoint = endpoint;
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
                byte[] bytes = BuildPcmBytes(trimmed, leadSamples, trailSamples, fadeSamples);

                _buffer.AddSamples(bytes, 0, bytes.Length);
                _firstClipAdded = true;
            }
            else
            {
                byte[] bytes = BuildPcmBytes(trimmed, 0, trailSamples, fadeSamples);
                _buffer.AddSamples(bytes, 0, bytes.Length);
            }
        }

        if (staleDevice is not null || staleEndpoint is not null)
        {
            _ = Task.Run(() => DisposeDevice(staleDevice, staleEndpoint));
        }
    }

    private BufferedWaveProvider CreateBuffer(int sampleRate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        return new BufferedWaveProvider(format)
        {
            BufferDuration = _bufferDuration,
            DiscardOnBufferOverflow = true,
            ReadFully = true, // 缓冲见底时输出静音而不是让渲染线程退出，后续句子可无缝续上
        };
    }

    private WasapiOut CreateAndStartDevice(BufferedWaveProvider buffer, out MMDevice? endpoint)
    {
        endpoint = null;
        MMDevice? mmDevice = null;
        WasapiOut? device = null;
        try
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                mmDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                WaveFormat mixFormat = mmDevice.AudioClient.MixFormat;

                if (mixFormat.Channels is 1 or 2)
                {
                    ISampleProvider provider = buffer.ToSampleProvider();
                    if (mixFormat.SampleRate > 0 && mixFormat.SampleRate != buffer.WaveFormat.SampleRate)
                    {
                        provider = new WdlResamplingSampleProvider(provider, mixFormat.SampleRate);
                    }

                    if (mixFormat.Channels == 2)
                    {
                        provider = new MonoToStereoSampleProvider(provider);
                    }

                    provider = new LiveGainSampleProvider(provider, _volumeProvider);

                    device = new WasapiOut(mmDevice, AudioClientShareMode.Shared, true, WasapiLatencyMs);
                    device.Init(provider.ToWaveProvider());
                    device.Play();
                    endpoint = mmDevice;
                    return device;
                }

                mmDevice.Dispose();
                mmDevice = null;
            }
            catch (Exception ex)
            {
                device?.Dispose();
                device = null;
                mmDevice?.Dispose();
                mmDevice = null;
                Trace.WriteLine($"[VeloTrans] 托管重采样初始化失败，回退默认 WASAPI：{ex.Message}");
            }

            ISampleProvider fallback = new LiveGainSampleProvider(buffer.ToSampleProvider(), _volumeProvider);
            device = new WasapiOut(AudioClientShareMode.Shared, true, WasapiLatencyMs);
            device.Init(fallback.ToWaveProvider());
            device.Play();
            return device;
        }
        catch (Exception ex)
        {
            device?.Dispose();
            mmDevice?.Dispose();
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

    /// <summary>当前缓冲区中尚未播放的音频时长。</summary>
    public TimeSpan CurrentBufferedDuration => BufferedDuration();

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
        MMDevice? endpoint;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            device = _out;
            endpoint = _endpoint;
            _out = null;
            _endpoint = null;
            _buffer?.ClearBuffer();
            _buffer = null;
            _sampleRate = 0;
            _playStartTimestamp = 0;
        }

        if (device is not null || endpoint is not null)
        {
            // Stop 会等待渲染线程退出，放到线程池，避免在调用方线程上同步阻塞。
            await Task.Run(() => DisposeDevice(device, endpoint)).ConfigureAwait(false);
        }
    }

    private static void DisposeDevice(WasapiOut? device, MMDevice? endpoint)
    {
        if (device is not null)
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

        if (endpoint is not null)
        {
            try
            {
                endpoint.Dispose();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 释放音频终端异常（忽略）：{ex.Message}");
            }
        }
    }
}
