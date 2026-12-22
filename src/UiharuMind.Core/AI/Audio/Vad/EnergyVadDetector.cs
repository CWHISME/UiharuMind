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
    private const float AbsRmsThresholdPcm16 = 200f; // PCM16 量纲的绝对门限（PcmCodec.RmsPcm16 返回 0..32767）
    private const float StartupGateCeilingPcm16 = 400f; // 还没听过人声时的门限上限：低电平麦克风（实测轻说 rms 260–600）也得能起音
    private const float StartupGateHeadroomPcm16 = 200f; // 还没听过人声时在底噪上抬的最小余量（旧值 350 会把轻声全挡在外面）
    private const float VoiceRatioThreshold = 0.35f;
    private const float TailNoiseFactor = 0.18f; // 桌面值（macOS 0.18；iOS 0.10）
    private const float ActiveGateRatio = 0.65f; // 开口后门限折扣：句尾轻声不至于被切成静音
    private const float SpeechHeadroomRatio = 0.8f; // 自适应门限的封顶：不得高于听过的最轻声
    private const float NoiseFloorAlpha = 0.05f; // 底噪 EMA 系数（只学不够响的帧）
    private const float NoiseFloorMaxPcm16 = 0.02f * short.MaxValue; // 底噪上限：float 0.02 换算到 PCM16（655），大于阈值 2 倍（400）取大者
    private const float MaxAbsoluteSilenceSeconds = 5f;
    private const int FrameMs = 20;
    private const int WarmupMs = 300; // 开流预热：采集设备刚打开的头这段只学底噪、不判起音（开流瞬态不当人说话）

    private readonly VadOptions _options;
    private readonly Channel<VadEvent> _events = Channel.CreateUnbounded<VadEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly int _frameSamples;
    private float _noiseFloorPcm16; // 16-bit 量纲的底噪估计，开口期间冻结
    private float _turnMinSpeechRms; // 本话轮「被算作语音」的最轻一帧
    private float _quietestSpeechRms; // 跨话轮听过的最轻声（自适应门限封顶依据；0 = 还没听过人声）
    private float _peakSpeechRms;
    private long _sampleIndex; // 会话累计采样（仅事件时间戳用）
    private long _turnSamples; // 本话轮内采样（最长话轮计时用，起音时归零）
    private volatile bool _speaking;
    private bool _resumeConfirmed; // 说话中：是否已确认仍在说（连续语音够长）
    private int _speechFrames;
    private int _silenceFrames; // 说话中的累计非语音帧（含未确认重新开口的短促 voice）
    private int _resumeFrames; // 说话中连续 voice 的帧数（确认重新开口用）
    private int _softFrames; // 未确认起音期间的软语音帧数（诊断起音晚）
    private long _softStartSample = -1; // 第一帧软语音的采样下标
    private int _lastSoftLeadMs; // 上一话轮：第一帧软语音 → 确认起音（毫秒）
    private int _lastSoftFrames; // 上一话轮的软语音帧数
    private bool _disposed;

    /// <summary></summary>
    public EnergyVadSession(VadOptions options)
    {
        _options = options;
        _frameSamples = 16000 / 50; // 20 ms 帧
    }

    /// <summary>事件流</summary>
    public IAsyncEnumerable<VadEvent> Events => _events.Reader.ReadAllAsync();

    /// <summary>当前底噪估计（PCM16 量纲），排障与测试用</summary>
    internal float NoiseFloorPcm16 => _noiseFloorPcm16;

    /// <summary>当前是否在说话（排障、测试与 App 恢复听时用）</summary>
    public bool IsSpeaking => _speaking;

    /// <summary>会话内部状态诊断串（App 定期打点用）</summary>
    public string DescribeState() =>
        $"gate={BaseGate():F0} noise_floor={_noiseFloorPcm16:F0} speaking={_speaking} " +
        $"speech_frames={_speechFrames} silence_frames={_silenceFrames} resume_confirmed={_resumeConfirmed} " +
        $"resume_frames={_resumeFrames} quietest={QuietestHeardSpeech():F0} " +
        $"soft_ms={(CurrentSoftLeadMs())} soft_frames={(_softFrames > 0 ? _softFrames : _lastSoftFrames)}";

    private int CurrentSoftLeadMs() =>
        _softFrames > 0 && _softStartSample >= 0
            ? (int)((_sampleIndex - _softStartSample) * 1000 / 16000)
            : _lastSoftLeadMs;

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
        if (_sampleIndex < WarmupMs * 16)
        {
            // 预热期：只学底噪（底噪上限挡住 pop），一帧都不算语音——
            // 设备开流的瞬态就落在这里，没这段的话它会被当成起音、拿一段近乎静音的音频去识别
            LearnNoiseFloor(rms);
            _sampleIndex += _frameSamples;
            return;
        }
        float ratio = VoiceRatio(frame);
        float baseGate = BaseGate();
        float gate = _speaking ? baseGate * ActiveGateRatio : baseGate; // 开口后打折：句尾轻声不算静音
        bool voice = rms > gate && ratio > VoiceRatioThreshold &&
                     (!_speaking || _peakSpeechRms <= 0 || rms >= Math.Max(gate, _peakSpeechRms * TailNoiseFactor));
        if (!_speaking && !voice) LearnNoiseFloor(rms); // 人声不参与；非语音帧（含门限上的低频噪声）按上限学进底噪
        // 起音延迟统计：正式 voice 之外，够「软语音」门槛（开口后打折门限）的帧也记上，
        // 记录第一帧软语音到确认 SpeechStarted 的时长（不改判定）
        if (!_speaking)
        {
            bool soft = rms > gate * ActiveGateRatio && ratio > VoiceRatioThreshold;
            if (soft)
            {
                if (_softFrames == 0) _softStartSample = _sampleIndex;
                _softFrames++;
            }
            else if (!voice)
            {
                _softFrames = 0;
                _softStartSample = -1;
            }
        }

        if (voice)
        {
            _speechFrames++;
            _peakSpeechRms = Math.Max(_peakSpeechRms, rms);
            _turnMinSpeechRms = _turnMinSpeechRms <= 0 ? rms : Math.Min(_turnMinSpeechRms, rms);
            if (!_speaking)
            {
                if (_speechFrames * FrameMs >= _options.MinSpeechMs)
                {
                    _lastSoftFrames = _softFrames;
                    _lastSoftLeadMs = _softStartSample >= 0
                        ? (int)((_sampleIndex - _softStartSample) * 1000 / 16000)
                        : 0;
                    _softFrames = 0;
                    _softStartSample = -1;
                    _speaking = true;
                    _turnSamples = 0; // 话轮起点：最长话轮按本话轮计时，不用会话累计
                    _peakSpeechRms = rms;
                    _resumeConfirmed = true; // 刚起音，正处在说话中
                    _resumeFrames = 0;
                    _silenceFrames = 0;
                    Emit(EVadEventKind.SpeechStarted);
                }
            }
            else if (!_resumeConfirmed)
            {
                // 单帧 voice 不算重新开口：要连续 ResumeSpeechMs 才清静音计数；
                // 未确认的语音帧既不清零也不计入静音（低电平/频段比抖动时否则会提前收到 SpeechEnded）
                _resumeFrames++;
                if (_resumeFrames * FrameMs >= _options.ResumeSpeechMs)
                {
                    _resumeConfirmed = true;
                    _resumeFrames = 0;
                    _silenceFrames = 0;
                }
            }
        }
        else
        {
            _speechFrames = 0;
            _resumeConfirmed = false;
            _resumeFrames = 0;
            if (!_speaking)
            {
                _turnMinSpeechRms = 0; // 没起音的短促帧不算「听过人声」
            }
            else
            {
                _silenceFrames++;
                if (_silenceFrames * FrameMs >= _options.MinSilenceMs) EndSpeech();
            }
        }

        // 绝对静音兜底：说话中累计非语音时间够久就强制结束（短促 voice 不清零这个计数）
        if (_speaking && _silenceFrames * FrameMs >= MaxAbsoluteSilenceSeconds * 1000) EndSpeech();

        // 最长话轮强制结束：按本话轮采样计时，跑够 30 s 后新话轮仍能正常说话
        _turnSamples += _frameSamples;
        if (_speaking && _turnSamples * 1000 / 16000 >= _options.MaxSpeechMs) EndSpeech();

        _sampleIndex += _frameSamples;
    }

    // 基础门限：按底噪抬，封顶在「听过的最轻声 × 0.8」之下。
    // 还没听过人声时没有「最轻声」可作依据，改成底噪 + max(200, 1.2×底噪) 并封在 StartupGateCeilingPcm16：
    // 裸用绝对门限会被开流噪声/环境底噪点亮，完全照底噪抬又可能听不到低电平麦克风的轻声。
    private float BaseGate()
    {
        float noiseGate = Math.Max(AbsRmsThresholdPcm16,
            _noiseFloorPcm16 + Math.Max(StartupGateHeadroomPcm16, _noiseFloorPcm16 * 1.2f));
        float quietest = QuietestHeardSpeech();
        if (quietest <= 0) return Math.Min(noiseGate, StartupGateCeilingPcm16);
        return Math.Max(AbsRmsThresholdPcm16, Math.Min(noiseGate, quietest * SpeechHeadroomRatio));
    }

    // 听过的最轻声：本话轮参与统计，跨话轮保留
    private float QuietestHeardSpeech()
    {
        if (_quietestSpeechRms <= 0) return _turnMinSpeechRms;
        if (_turnMinSpeechRms <= 0) return _quietestSpeechRms;
        return Math.Min(_quietestSpeechRms, _turnMinSpeechRms);
    }

    // 只学非语音帧（人声不参与，否则门限被自己顶上去），并压在上限之内防一路漂高
    private void LearnNoiseFloor(float rms)
    {
        float capped = Math.Min(rms, NoiseFloorMaxPcm16);
        _noiseFloorPcm16 += NoiseFloorAlpha * (capped - _noiseFloorPcm16);
    }

    // 说话结束：清话轮状态、把本话轮最轻的语音记入跨话轮统计，并发 SpeechEnded
    private void EndSpeech()
    {
        if (_turnMinSpeechRms > 0)
        {
            _quietestSpeechRms = _quietestSpeechRms <= 0
                ? _turnMinSpeechRms
                : Math.Min(_quietestSpeechRms, _turnMinSpeechRms);
        }
        _turnMinSpeechRms = 0;
        _speaking = false;
        _resumeConfirmed = false;
        _resumeFrames = 0;
        _peakSpeechRms = 0;
        _silenceFrames = 0;
        Emit(EVadEventKind.SpeechEnded);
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
