namespace UiharuMind.Core.AI.Audio;

/// <summary>VAD 事件类型</summary>
public enum EVadEventKind
{
    /// <summary>检测到语音开始</summary>
    SpeechStarted,

    /// <summary>检测到语音结束（静音边界）</summary>
    SpeechEnded
}

/// <summary>一次 VAD 事件</summary>
/// <param name="Kind">事件类型</param>
/// <param name="SampleIndex">16 kHz 采样下标（0 起点）；End 事件对应 VAD 的静音边界</param>
public sealed record VadEvent(EVadEventKind Kind, long SampleIndex);

/// <summary>一次流式 VAD 会话：喂 PCM16、收起止事件</summary>
public interface IVadSession : IAsyncDisposable
{
    /// <summary>追加 16 kHz 单声道 PCM16LE</summary>
    ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken);

    /// <summary>事件流</summary>
    IAsyncEnumerable<VadEvent> Events { get; }

    /// <summary>输入积压丢帧数（排障用 vad_overflow）；不实现的为 0</summary>
    long OverflowFrames => 0;

    /// <summary>会话内部状态诊断串（排障用，如门限/底噪/是否在说话）；不实现的返回 null</summary>
    string? DescribeState() => null;

    /// <summary>结束当前流（退出时用）：关闭输入、清理资源</summary>
    ValueTask CompleteAsync(CancellationToken cancellationToken);

    /// <summary>VAD 当前是否处于「说话中」（未发 SpeechEnded）；不实现的为 false</summary>
    bool IsSpeaking => false;
}

/// <summary>能开流式 VAD 会话的实现</summary>
public interface IVadDetector
{
    /// <summary>实现是否可用（CLI/模型存在，或纯 C# 实现恒 true）</summary>
    bool IsAvailable { get; }

    /// <summary>打开一个 VAD 会话</summary>
    Task<IVadSession> OpenAsync(VadOptions options, CancellationToken cancellationToken);
}

/// <summary>VAD 与判停参数起点</summary>
/// <param name="ResumeSpeechMs">说话中需连续这么久的语音才算真的重新开口（能量 VAD 用）</param>
public sealed record VadOptions(
    float Threshold = 0.5f, int SmoothWindowMs = 50, int MinSpeechMs = 150,
    int MinSilenceMs = 300, int MaxSpeechMs = 30_000, int SpeechStartPadMs = 50, int PreRollMs = 300,
    int ResumeSpeechMs = 350);
