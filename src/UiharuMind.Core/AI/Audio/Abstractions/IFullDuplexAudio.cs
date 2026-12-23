namespace UiharuMind.Core.AI.Audio;

/// <summary>全双工音频参数</summary>
/// <param name="AecLatencyMs">回声消除的估计处理延迟（毫秒），用于对齐近端与远端信号</param>
public readonly record struct FullDuplexAudioOptions(int AecLatencyMs = 40);

/// <summary>
/// 全双工音频：同一设备同时担起采集与播放，采集侧经回声消除后按 20 ms 块送给会话。
/// 与 <see cref="IAudioCapture"/> + <see cref="IStreamingAudioPlayer"/> 的分离路径并列，实时语音优先用它。
/// </summary>
public interface IFullDuplexAudio : IAsyncDisposable
{
    /// <summary>播放输出（语义同 <see cref="IAudioOutput"/>）</summary>
    IAudioOutput Output { get; }

    /// <summary>是否正在采集</summary>
    bool IsCapturing { get; }

    /// <summary>最近一次诊断窗实测的回声衰减（ERLE，dB）；未知或当前没在播放时可为 null</summary>
    double? EchoReturnLossDb => null;

    /// <summary>AEC 处理后的 16 kHz 单声道采样按 20 ms / 320 采样块到达；订阅方必须只做拷贝，不得在回调里等待</summary>
    event PcmSamplesHandler? SamplesAvailable;

    /// <summary>开始采集（播放已在打开时就绪）</summary>
    void Start();

    /// <summary>停止采集</summary>
    void Stop();
}

/// <summary>打开一个全双工音频会话</summary>
public interface IFullDuplexAudioFactory
{
    /// <summary>打开设备并启动播放会话；设备不可用或回声消除模块加载失败时抛 <see cref="FullDuplexAudioException"/></summary>
    /// <param name="options">全双工音频参数</param>
    /// <param name="cancellationToken">取消</param>
    Task<IFullDuplexAudio> OpenAsync(FullDuplexAudioOptions options, CancellationToken cancellationToken);
}

/// <summary>全双工音频打不开：<see cref="Reason"/> 是给回退日志用的稳定短标识（device_unavailable / apm_unavailable）</summary>
public sealed class FullDuplexAudioException(string reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>失败原因标识</summary>
    public string Reason { get; } = reason;
}
