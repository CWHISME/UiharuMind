namespace UiharuMind.Core.AI.Audio;

/// <summary>一次流式听写会话（audio.cpp /v1/audio/transcriptions/live 或将来其它实现）</summary>
public interface IStreamingAsrSession : IAsyncDisposable
{
    /// <summary>追加 16 kHz 单声道 PCM16LE；取消即中止请求</summary>
    ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken);

    /// <summary>客户端关闭请求（发送终止 chunk）；之后 Updates 会给出 final 并结束</summary>
    ValueTask CompleteAsync(CancellationToken cancellationToken);

    /// <summary>partial 与 final（final 只有一个且带 IsFinal=true）</summary>
    IAsyncEnumerable<AudioTranscriptUpdate> Updates { get; }
}

/// <summary>能开流式听写会话的 provider 能力；不支持的实现抛 NotSupportedException 由调用方回退整段</summary>
public interface IStreamingTranscriber
{
    /// <summary>打开流式识别会话</summary>
    /// <exception cref="NotSupportedException">模型/配置不支持流式</exception>
    Task<IStreamingAsrSession> OpenAsync(StreamingAsrOptions options, CancellationToken cancellationToken);
}

/// <summary>流式逐包合成能力；每次调用返回一段 PCM，调用方边读边入队</summary>
public interface IStreamingAudioSynthesizer
{
    /// <summary>流式合成一段文本；不支持的模型抛 NotSupportedException 由调用方回退句子级</summary>
    /// <exception cref="NotSupportedException">模型/配置不支持流式</exception>
    Task<AudioSynthesisResult> SynthesizeStreamingAsync(
        AudioSynthesisRequest request, CancellationToken cancellationToken);
}

/// <summary>流式识别会话参数</summary>
/// <param name="Model">provider 自己的模型 id；空 = 实时默认模型</param>
/// <param name="SampleRateHz">上行 PCM 采样率</param>
/// <param name="Channels">上行声道数</param>
public sealed record StreamingAsrOptions(string? Model = null, int SampleRateHz = 16000, int Channels = 1);

/// <summary>一条识别更新：partial 或 final</summary>
/// <param name="Text">累计文本（partial 也投影成累计，便于字幕覆盖显示）</param>
/// <param name="IsFinal">是否最终结果</param>
/// <param name="Revision">序号，单调递增；旧序号的更新应丢弃</param>
public sealed record AudioTranscriptUpdate(string Text, bool IsFinal, int Revision);
