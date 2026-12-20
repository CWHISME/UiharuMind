using System.Buffers.Binary;
using System.Threading.Channels;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 纯 C# 能量 + 频段 VAD：自适应底噪、持续语音确认、静音边界、恢复阈值、最长话轮。
/// 无模型、无子进程、跨平台；作为 audio.cpp CLI VAD 不可用时的降级实现（参数蓝本见方案 4.7）。
/// </summary>
public sealed class EnergyVadDetector : IVadDetector
{
    /// <summary>纯 C# 实现恒可用</summary>
    public bool IsAvailable => true;

    /// <summary>开一个能量 VAD 会话</summary>
    public Task<IVadSession> OpenAsync(VadOptions options, CancellationToken cancellationToken) =>
        Task.FromResult<IVadSession>(new EnergyVadSession(options));
}

/// <summary>能量 VAD 会话：内部状态机输出 SpeechStarted/SpeechEnded</summary>
internal sealed class EnergyVadSession : IVadSession
{
    private const float AbsRmsThresholdPcm16 = 200f; // PCM16 量纲的绝对门限（RmsPcm16 返回的量纲）
    private const float VoiceRatioThreshold = 0.28f;
    private const float TailNoiseFactor = 0.10f;
    private const float MaxAbsoluteSilenceSeconds = 5f;

    private readonly VadOptions _options;
    private readonly Channel<VadEvent> _events = Channel.CreateUnbounded<VadEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly int _frameSamples;
    private float _noiseFloorPcm16; // 16-bit 量纲的底噪估计
    private float _peakSpeechRms;
    private long _sampleIndex; // 会话累计采样（仅事件时间戳用）
    private long _turnSamples; // 本话轮内采样（最长话轮计时用，起音时归零）
    private bool _speaking;
    private int _speechFrames;
    private int _silenceFrames;
    private bool _disposed;

    /// <summary></summary>
    public EnergyVadSession(VadOptions options)
    {
        _options = options;
        _frameSamples = 16000 / 50; // 20 ms 帧
    }

    /// <summary>事件流</summary>
    public IAsyncEnumerable<VadEvent> Events => _events.Reader.ReadAllAsync();

    /// <summary>喂一块 PCM16LE；按 20 ms 帧逐个判定</summary>
    public ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        if (_disposed) return ValueTask.CompletedTask;
        ReadOnlySpan<byte> data = pcm16Le.Span;
        int offset = 0;
        while (offset + _frameSamples * 2 <= data.Length)
        {
            ProcessFrame(data.Slice(offset, _frameSamples * 2));
            offset += _frameSamples * 2;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>结束流</summary>
    public ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        if (_speaking) Emit(EVadEventKind.SpeechEnded);
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    /// <summary>释放</summary>
    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    private void ProcessFrame(ReadOnlySpan<byte> frame)
    {
        float rms = PcmCodec.RmsPcm16(frame);
        float ratio = VoiceRatio(frame);
        float effective = Math.Max(AbsRmsThresholdPcm16, _noiseFloorPcm16 + Math.Max(350f, _noiseFloorPcm16 * 1.2f));
        bool voice = rms > effective && ratio > VoiceRatioThreshold &&
                     (!_speaking || rms >= _peakSpeechRms * TailNoiseFactor);

        if (voice)
        {
            _speechFrames++;
            _silenceFrames = 0;
            _peakSpeechRms = Math.Max(_peakSpeechRms, rms);
            if (!_speaking && _speechFrames * 20 >= _options.MinSpeechMs)
            {
                _speaking = true;
                _turnSamples = 0; // 话轮起点：最长话轮按本话轮计时，不用会话累计
                _peakSpeechRms = rms;
                Emit(EVadEventKind.SpeechStarted);
            }
        }
        else
        {
            _speechFrames = 0;
            if (!_speaking)
            {
                // 只在非语音帧学底噪
                _noiseFloorPcm16 = _noiseFloorPcm16 * 0.95f + rms * 0.05f;
            }
            else
            {
                // 恢复语音需连续 ResumeSpeechSeconds，否则按仍在静音计
                _silenceFrames++;
                if (_silenceFrames * 20 >= _options.MinSilenceMs)
                {
                    _speaking = false;
                    _peakSpeechRms = 0;
                    _noiseFloorPcm16 = _noiseFloorPcm16 * 0.95f + rms * 0.05f;
                    Emit(EVadEventKind.SpeechEnded);
                }
            }
        }

        // 绝对静音兜底：说话中长时间无有效语音也强制结束
        if (_speaking && _silenceFrames * 20 >= MaxAbsoluteSilenceSeconds * 1000)
        {
            _speaking = false;
            _peakSpeechRms = 0;
            Emit(EVadEventKind.SpeechEnded);
        }

        // 最长话轮强制结束：按本话轮采样计时，跑够 20 s 后新话轮仍能正常说话
        _turnSamples += _frameSamples;
        if (_speaking && _turnSamples * 1000 / 16000 >= _options.MaxSpeechMs)
        {
            _speaking = false;
            _peakSpeechRms = 0;
            Emit(EVadEventKind.SpeechEnded);
        }

        _sampleIndex += _frameSamples;
    }

    private void Emit(EVadEventKind kind) =>
        _events.Writer.TryWrite(new VadEvent(kind, _sampleIndex));

    /// <summary>300–3400 Hz 人声频段能量占比（Goertzel 近似的简化带通滤波）</summary>
    private static float VoiceRatio(ReadOnlySpan<byte> frame)
    {
        // 一阶高通 @300Hz + 一阶低通 @3400Hz，分别算滤波前后能量比
        const int rate = 16000;
        double hpAlpha = 1.0 / (1.0 + 2 * Math.PI * 300.0 / rate);
        double lpAlpha = 2 * Math.PI * 3400.0 / rate / (1.0 + 2 * Math.PI * 3400.0 / rate);
        double hpPrev = 0, hpOut = 0, lp = 0;
        double total = 0, band = 0;
        for (int i = 0; i < frame.Length / 2; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(frame.Slice(i * 2, 2));
            hpOut = hpAlpha * (hpOut + s - hpPrev);
            hpPrev = s;
            lp += lpAlpha * (hpOut - lp);
            total += s * s;
            band += lp * lp;
        }
        return total <= 0 ? 0 : (float)Math.Clamp(Math.Sqrt(band / total), 0, 1);
    }
}
