namespace UiharuMind.Core.AI.Audio;

/// <summary>持续采集到的一帧采样（16 kHz 单声道 float，回调在音频线程）</summary>
public delegate void PcmSamplesHandler(ReadOnlySpan<float> samples);

/// <summary>
/// 持续 PCM 采集，供实时语音对话用。与 <see cref="IAudioRecorder"/> 不同：这里只吐帧流，不攒整段、不算电平。
/// </summary>
public interface IAudioCapture : IDisposable
{
    /// <summary>是否正在采集</summary>
    bool IsCapturing { get; }

    /// <summary>每帧采样到达时触发；订阅方必须只做拷贝，不得在回调里等待或做耗时操作</summary>
    event PcmSamplesHandler? SamplesAvailable;

    /// <summary>开始采集</summary>
    /// <param name="sampleRateHz">目标采样率；由设备层重采样到它</param>
    void Start(int sampleRateHz = IAudioRecorder.SpeechSampleRate);

    /// <summary>停止采集</summary>
    void Stop();
}
