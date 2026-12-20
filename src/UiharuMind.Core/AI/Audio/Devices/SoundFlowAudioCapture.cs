using SoundFlow.Abstracts.Devices;
using SoundFlow.Enums;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 持续 PCM 采集：设备直接开成 16 kHz 单声道 float，回调里只转发采样，不攒段、不算电平。
/// 订阅方必须只做拷贝，不得在回调里等待或做耗时操作（音频线程）。
/// </summary>
public sealed class SoundFlowAudioCapture : IAudioCapture
{
    private readonly Lock _gate = new();
    private AudioCaptureDevice? _device;

    /// <summary>是否正在采集</summary>
    public bool IsCapturing
    {
        get
        {
            lock (_gate) return _device != null;
        }
    }

    /// <summary>每帧采样到达</summary>
    public event PcmSamplesHandler? SamplesAvailable;

    /// <summary>开始采集</summary>
    /// <param name="sampleRateHz">目标采样率</param>
    public void Start(int sampleRateHz = IAudioRecorder.SpeechSampleRate)
    {
        AudioCaptureDevice device;
        try
        {
            device = SoundFlowRuntime.Engine.InitializeCaptureDevice(null, SoundFlowRuntime.FloatFormat(sampleRateHz, 1));
        }
        catch (Exception e) when (e is not AudioDeviceException)
        {
            throw new AudioDeviceException($"No capture device: {e.Message}", e);
        }

        lock (_gate)
        {
            if (_device != null)
            {
                device.Dispose();
                throw new InvalidOperationException("Already capturing.");
            }
            _device = device;
        }

        device.OnAudioProcessed += OnSamples;
        device.Start();
    }

    /// <summary>停止采集</summary>
    public void Stop() => CloseDevice();

    /// <summary>释放</summary>
    public void Dispose() => CloseDevice();

    // 音频线程：只转发，不做任何耗时操作
    private void OnSamples(Span<float> samples, Capability capability) =>
        SamplesAvailable?.Invoke(samples);

    // 先在锁里摘下设备，再在锁外停（停会等音频线程退出，回调不拿锁）
    private void CloseDevice()
    {
        AudioCaptureDevice? device;
        lock (_gate)
        {
            device = _device;
            _device = null;
        }
        if (device == null) return;
        device.OnAudioProcessed -= OnSamples;
        device.Stop();
        device.Dispose();
    }
}
