using SoundFlow.Abstracts.Devices;
using SoundFlow.Enums;
using SoundFlow.Extensions.WebRtc.Apm.Modifiers;
using SoundFlow.Structs;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 打开一个全双工设备（48 kHz 单声道：一个 format 同给采集与播放，保住播放带宽），采集侧挂 WebRTC APM 做回声消除。
/// 采集、播放、APM 任一步失败都抛 <see cref="FullDuplexAudioException"/>，由会话回退到分离路径。
/// </summary>
public sealed class SoundFlowFullDuplexAudioFactory : IFullDuplexAudioFactory
{
    private static readonly AudioFormat DeviceFormat = SoundFlowRuntime.FloatFormat(48000, 1);

    /// <summary>打开全双工设备并挂上回声消除</summary>
    public Task<IFullDuplexAudio> OpenAsync(FullDuplexAudioOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FullDuplexDevice device;
        try
        {
            device = SoundFlowRuntime.Engine.InitializeFullDuplexDevice(null, null, DeviceFormat);
        }
        catch (Exception e)
        {
            throw new FullDuplexAudioException("device_unavailable", $"No full-duplex device: {e.Message}", e);
        }

        // NS/AGC 对双讲不友好，默认关闭；高通只在无回声路径上削 80 Hz 以下，留着
        WebRtcApmModifier apm;
        try
        {
            apm = new WebRtcApmModifier(device, aecEnabled: true, aecMobileMode: false,
                aecLatencyMs: options.AecLatencyMs, nsEnabled: false, agc1Enabled: false, agc2Enabled: false,
                hpfEnabled: true);
        }
        catch (Exception e)
        {
            device.Dispose();
            throw new FullDuplexAudioException("apm_unavailable", $"Echo cancellation unavailable: {e.Message}", e);
        }

        try
        {
            return Task.FromResult<IFullDuplexAudio>(new SoundFlowFullDuplexAudio(device, DeviceFormat, apm));
        }
        catch (Exception e)
        {
            apm.Dispose();
            device.Dispose();
            throw new FullDuplexAudioException("device_unavailable", $"Full-duplex output unavailable: {e.Message}", e);
        }
    }
}

/// <summary>
/// 全双工会话：采集帧经 <see cref="WebRtcApmModifier"/> 处理后从 48 kHz 降到 16 kHz，
/// 攒成 20 ms / 320 采样块经 <see cref="SamplesAvailable"/> 发给会话；播放走挂在 MasterMixer 上的队列播放器。
/// 远端（参考信号）由 modifier 自己订阅设备播放帧获取，这里只处理采集帧。
/// 音频线程回调里只做拷贝/换算，不做任何等待。
/// </summary>
internal sealed class SoundFlowFullDuplexAudio : IFullDuplexAudio
{
    private const int CaptureSampleRate = 16000; // 会话泵期望的采样率
    private const int BlockSamples = 320; // 20 ms @16 kHz
    private const long DiagIntervalMs = 2000; // ERLE 诊断打点间隔
    private const double MinRmsForErle = 1e-9; // 低于它视为近零，ERLE 记 0

    private readonly FullDuplexDevice _device;
    private readonly WebRtcApmModifier _apm;
    private readonly SoundFlowAudioOutput _output;
    private readonly int _downsampleFactor; // 48 kHz → 16 kHz = 3
    private readonly float[] _block = new float[BlockSamples]; // 攒块缓冲，回调后即可复用
    private readonly float[] _carry; // 不足一组降采样的残留设备帧
    private readonly Lock _gate = new();
    private int _blockCount; // 已攒的 16 kHz 采样数
    private int _carryCount; // 已存的残留设备帧数
    private float[] _downScratch = []; // 拼齐一组的源帧（免每帧分配）
    private float[] _downOut = [];
    private bool _capturing;
    private bool _playing; // 上一块看到的播报状态（起播/停播切换打点用）
    private long _lastDiagTick;
    private long _diagInSamples;
    private long _diagOutSamples;
    private double _diagInSumSq; // 最近一个诊断窗内 AEC 处理前的平方和
    private double _diagOutSumSq; // 最近一个诊断窗内 AEC 处理后的平方和
    private readonly Lock _erleGate = new();
    private double? _lastErleDb; // 最近一次诊断窗实测的 ERLE

    /// <summary></summary>
    public SoundFlowFullDuplexAudio(FullDuplexDevice device, AudioFormat format, WebRtcApmModifier apm)
    {
        if (format.Channels != 1 || format.SampleRate % CaptureSampleRate != 0)
            throw new ArgumentException($"Unsupported full-duplex format: {format.SampleRate} Hz / {format.Channels} ch.");
        _device = device;
        _apm = apm;
        _downsampleFactor = format.SampleRate / CaptureSampleRate;
        _carry = new float[_downsampleFactor];
        _output = new SoundFlowAudioOutput(device, device.MasterMixer, format); // 构造即启动设备与播放器
    }

    /// <summary>播放输出</summary>
    public IAudioOutput Output => _output;

    /// <summary>是否正在采集</summary>
    public bool IsCapturing
    {
        get
        {
            lock (_gate) return _capturing;
        }
    }

    /// <summary>AEC 后 16 kHz 单声道采样按 20 ms 块到达</summary>
    public event PcmSamplesHandler? SamplesAvailable;

    /// <summary>最近一次诊断窗实测的回声衰减（ERLE，dB）；没在播放或尚未量到为 null</summary>
    public double? EchoReturnLossDb
    {
        get
        {
            lock (_erleGate) return _lastErleDb;
        }
    }

    /// <summary>开始采集</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_capturing) return;
            _capturing = true;
            _lastDiagTick = Environment.TickCount64;
            _device.OnAudioProcessed += OnAudioProcessed;
        }
    }

    /// <summary>停止采集</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!_capturing) return;
            _capturing = false;
        }
        _device.OnAudioProcessed -= OnAudioProcessed;
    }

    /// <summary>释放：停采集、释放 APM、弃播放会话并关设备</summary>
    public async ValueTask DisposeAsync()
    {
        Stop();
        _apm.Dispose();
        await _output.DisposeAsync().ConfigureAwait(false);
    }

    // 音频线程（采集线程）：近端 AEC 处理 + 降采样 + 攒块转发；播放帧（Capability.Playback）由 modifier 自己订阅
    private void OnAudioProcessed(Span<float> samples, Capability capability)
    {
        if (capability == Capability.Playback) return;
        if (samples.IsEmpty || !IsCapturing) return;

        double inSumSq = 0;
        for (int i = 0; i < samples.Length; i++) inSumSq += (double)samples[i] * samples[i];

        _apm.Process(samples, 1); // 原地处理

        double outSumSq = 0;
        for (int i = 0; i < samples.Length; i++) outSumSq += (double)samples[i] * samples[i];
        AccumulateDiagnostics(inSumSq, outSumSq, samples.Length);
        TickDiagnostics();

        DownsampleAndEmit(samples);
    }

    // 把上一轮的残留与本次采集拼成整数倍的组，逐组降采样后送进 20 ms 块；余数留到下一轮
    private void DownsampleAndEmit(ReadOnlySpan<float> samples)
    {
        int emitCount = (_carryCount + samples.Length) / _downsampleFactor;
        int consumed = 0;
        if (emitCount > 0)
        {
            int needed = emitCount * _downsampleFactor;
            if (_downScratch.Length < needed) _downScratch = new float[needed];
            if (_carryCount > 0) _carry.AsSpan(0, _carryCount).CopyTo(_downScratch);
            int fromNew = needed - _carryCount;
            samples[..fromNew].CopyTo(_downScratch.AsSpan(_carryCount));
            consumed = fromNew;
            if (_downOut.Length < emitCount) _downOut = new float[emitCount];
            int written = PcmFormatConverter.DownsampleMono(_downScratch.AsSpan(0, needed), _downsampleFactor, _downOut);
            _carryCount = 0;
            for (int i = 0; i < written; i++) AppendSample(_downOut[i]);
        }
        for (int i = consumed; i < samples.Length; i++) _carry[_carryCount++] = samples[i];
    }

    private void AppendSample(float sample)
    {
        _block[_blockCount++] = sample;
        if (_blockCount < BlockSamples) return;
        _blockCount = 0;
        SamplesAvailable?.Invoke(_block); // 订阅方只拷贝；返回后本缓冲即可复用
    }

    private void AccumulateDiagnostics(double inSumSq, double outSumSq, int count)
    {
        _diagInSumSq += inSumSq;
        _diagOutSumSq += outSumSq;
        _diagInSamples += count;
        _diagOutSamples += count;
    }

    // 诊断：in/out 是 AEC 处理前后的滚动 RMS（48 kHz 单声道，窗口约 2 s），
    // ERLE = 20*log10(in_rms / out_rms)；只在播报期间打点，任一侧近零时 ERLE 记 0（仍打出两侧 RMS）
    private void TickDiagnostics()
    {
        bool playing = _output.IsPlaying;
        if (playing != _playing)
        {
            _playing = playing;
            Log.Debug(playing ? "realtime aec play_start" : "realtime aec play_stop");
            if (!playing) lock (_erleGate) _lastErleDb = null; // 停播后旧值不再有代表性
        }

        long now = Environment.TickCount64;
        if (now - _lastDiagTick < DiagIntervalMs) return;
        _lastDiagTick = now;
        if (_playing && _diagInSamples > 0 && _diagOutSamples > 0)
        {
            double inRms = Math.Sqrt(_diagInSumSq / _diagInSamples);
            double outRms = Math.Sqrt(_diagOutSumSq / _diagOutSamples);
            double erle = inRms > MinRmsForErle && outRms > MinRmsForErle ? 20 * Math.Log10(inRms / outRms) : 0;
            lock (_erleGate) _lastErleDb = erle;
            Log.Debug($"realtime aec erle_db={erle:F1} in_rms={inRms:F5} out_rms={outRms:F5} playing={_playing}");
        }
        _diagInSumSq = 0;
        _diagOutSumSq = 0;
        _diagInSamples = 0;
        _diagOutSamples = 0;
    }
}
