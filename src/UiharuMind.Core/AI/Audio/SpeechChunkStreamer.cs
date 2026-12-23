using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>一句文字合成出的一块音频：单声道 float 样本 + 采样率</summary>
/// <param name="Samples">单声道 float 采样（-1..1）</param>
/// <param name="SampleRateHz">采样率</param>
/// <param name="Streamed">是否来自流式合成；false = 整段回退（WAV/MP3 解码出来的一块）</param>
/// <param name="PlaybackSpeed">残差语速（模型没变速时播放端要补的倍率）；模型自己会变速的为 1</param>
public readonly record struct AudioChunk(float[] Samples, int SampleRateHz, bool Streamed = false,
    float PlaybackSpeed = 1f);

/// <summary>
/// 合成出口的参数：流式开关、流式能力从 provider 怎么取、首包/空闲超时、回退通知
/// </summary>
public sealed record SpeechChunkOptions
{
    /// <summary>能否用流式 TTS（如实时语音设置里的 TtsStreamingEnabled）；null 一律允许</summary>
    public Func<bool>? StreamingEnabled { get; init; }

    /// <summary>provider → 它的流式合成能力；null 用默认（provider 本身实现 IStreamingAudioSynthesizer 才算）</summary>
    public Func<IAudioProvider, IStreamingAudioSynthesizer?>? StreamingOf { get; init; }

    /// <summary>流式首包超时（毫秒）：超时回退整段；null 或 0 不限</summary>
    public Func<int>? FirstPacketTimeoutMs { get; init; }

    /// <summary>流式相邻包空闲超时（毫秒）：超时放弃本句剩余、不回退重播；null 或 0 不限</summary>
    public Func<int>? IdleTimeoutMs { get; init; }

    /// <summary>流式真的试过但没成（回退整段）时回调；要不要提示用户由调用方定</summary>
    public Action? OnStreamFallback { get; init; }
}

/// <summary>
/// 句子 → 音频块 的合成出口（实时语音与朗读共用）：流式优先，逐包 PCM 按结果里的声道数/采样率转单声道 float；
/// 不支持、失败或首包超时回退整段（WAV/MP3 解码成同形状的一块）。
/// 语速不在这里补：结果里的 PlaybackSpeed 原样带到块上，由播放端 WSOLA 变速不变调
/// 确定性不支持（NotSupportedException）按 provider 实例 + 模型 + 语种记下，之后不再试流式
/// </summary>
public sealed class SpeechChunkStreamer
{
    private const int StreamingFallbackSampleRateHz = 48000; //流式结果没带采样率时的兜底
    private const int SentenceFallbackSampleRateHz = 16000; //整段裸 PCM16 没带采样率时的兜底

    private static readonly ConditionalWeakTable<IAudioProvider, ConcurrentDictionary<string, byte>> Unsupported = new(); //确定性不支持流式的 provider：按模型与语种记，跨 streamer 共享

    private readonly SpeechChunkOptions _options;

    /// <param name="options">流式开关与超时等口径</param>
    public SpeechChunkStreamer(SpeechChunkOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// 合成一句：流式优先、不支持或失败回退整段。块按到达顺序给出，异常在枚举时抛出
    /// </summary>
    /// <param name="provider">这次用哪个 provider（已按 provider id / 本地优先解析好）</param>
    /// <param name="request">合成请求（语种、音色、语速、模型、语气）</param>
    /// <param name="allowStreaming">这次要不要允许流式（如角色指定了非本地 provider 时不许）</param>
    /// <param name="cancellationToken">取消：停下本次合成；消费方提前退出也会停掉后台合成</param>
    /// <returns>音频块序列</returns>
    public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(IAudioProvider provider, AudioSynthesisRequest request,
        bool allowStreaming, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using CancellationTokenSource pumpToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Channel<AudioChunk> channel = Channel.CreateUnbounded<AudioChunk>();
        _ = PumpAsync(provider, request, allowStreaming, channel.Writer, pumpToken.Token);
        try
        {
            await foreach (AudioChunk chunk in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }
        finally
        {
            await pumpToken.CancelAsync().ConfigureAwait(false);
        }
    }

    // 生产端：流式（可能回退）→ 整段；异常经 channel 交给消费端
    private async Task PumpAsync(IAudioProvider provider, AudioSynthesisRequest request, bool allowStreaming,
        ChannelWriter<AudioChunk> writer, CancellationToken cancellationToken)
    {
        try
        {
            bool streamTried = false;
            if (allowStreaming && CanStream(provider, request, out IStreamingAudioSynthesizer? synth))
            {
                streamTried = true;
                if (!await TryStreamAsync(provider, synth!, request, writer, cancellationToken).ConfigureAwait(false))
                {
                    writer.TryComplete();
                    return;
                }
            }

            // 句子级回退（流式真的尝试过后失败/不支持时通知一次）
            if (streamTried) _options.OnStreamFallback?.Invoke();
            AudioChunk chunk = await SynthesizeSentenceAsync(provider, request, cancellationToken).ConfigureAwait(false);
            writer.TryWrite(chunk);
            writer.TryComplete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            writer.TryComplete(); // 取消是用户停下，不算错
        }
        catch (Exception e)
        {
            writer.TryComplete(e);
        }
    }

    private bool CanStream(IAudioProvider provider, AudioSynthesisRequest request,
        out IStreamingAudioSynthesizer? synth)
    {
        synth = null;
        if (_options.StreamingEnabled?.Invoke() == false) return false;
        if (IsKnownUnsupported(provider, request)) return false;
        synth = _options.StreamingOf is { } streamingOf ? streamingOf(provider) : provider as IStreamingAudioSynthesizer;
        return synth != null;
    }

    // 确定性不支持按 provider 实例 + 模型 + 语种记：换模型后要能重新试流式
    private static bool IsKnownUnsupported(IAudioProvider provider, AudioSynthesisRequest request) =>
        Unsupported.TryGetValue(provider, out ConcurrentDictionary<string, byte>? keys) &&
        keys.ContainsKey(StreamingKey(request));

    private static void MarkUnsupported(IAudioProvider provider, AudioSynthesisRequest request) =>
        Unsupported.GetValue(provider, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))
            .TryAdd(StreamingKey(request), 0);

    private static string StreamingKey(AudioSynthesisRequest request) => $"{request.Model}|{request.Language}";

    // 返回 true = 流式没成，要回退整段；false = 流式已处理完（含后续包空闲超时丢尾），不回退重播
    private async Task<bool> TryStreamAsync(IAudioProvider provider, IStreamingAudioSynthesizer synth,
        AudioSynthesisRequest request, ChannelWriter<AudioChunk> writer, CancellationToken cancellationToken)
    {
        AudioSynthesisResult audio;
        try
        {
            audio = await synth.SynthesizeStreamingAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            MarkUnsupported(provider, request); // 确定性「不支持」：之后同模型不再试流式
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // 其它异常只回退本句，下次仍可用流式
            Log.Warning($"Speech streaming TTS failed, fallback to sentence: {e.Message}");
            return true;
        }

        await using Stream audioStream = audio.Audio;
        byte[] buffer = new byte[4096];
        byte[] carry = []; // 跨块残留的不完整 PCM 帧
        int channels = audio.Channels == 2 ? 2 : 1;
        int frameBytes = 2 * channels;
        int sampleRate = audio.SampleRateHz ?? StreamingFallbackSampleRateHz;
        bool firstPacket = true;
        try
        {
            while (true)
            {
                int read = await ReadChunkAsync(audioStream, buffer, firstPacket, cancellationToken).ConfigureAwait(false);
                if (read <= 0) return false; // 读完，或后续包空闲超时放弃本句剩余
                firstPacket = false;
                byte[] chunkBytes = new byte[carry.Length + read];
                if (carry.Length > 0) Buffer.BlockCopy(carry, 0, chunkBytes, 0, carry.Length);
                Buffer.BlockCopy(buffer, 0, chunkBytes, carry.Length, read);
                int frames = chunkBytes.Length / frameBytes;
                if (frames > 0)
                {
                    float[] samples = new float[frames];
                    PcmCodec.Pcm16LeToMono(chunkBytes.AsSpan(0, frames * frameBytes), samples, channels);
                    writer.TryWrite(new AudioChunk(samples, sampleRate, Streamed: true, audio.PlaybackSpeed));
                }

                int leftover = chunkBytes.Length - frames * frameBytes;
                carry = leftover == 0 ? [] : chunkBytes.AsSpan(frames * frameBytes, leftover).ToArray();
            }
        }
        catch (TimeoutException)
        {
            // 首包超时：回退整段（由调用方合成整句）
            Log.Warning("Speech streaming TTS first packet timeout, fallback to sentence.");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Warning($"Speech streaming TTS failed, fallback to sentence: {e.Message}");
            return true;
        }
    }

    // 读一块；首包超时抛 TimeoutException（落回整段），后续包超时返回 -1（放弃本句剩余）
    private async Task<int> ReadChunkAsync(Stream stream, byte[] buffer, bool firstPacket,
        CancellationToken cancellationToken)
    {
        int timeoutMs = firstPacket
            ? _options.FirstPacketTimeoutMs?.Invoke() ?? 0
            : _options.IdleTimeoutMs?.Invoke() ?? 0;
        ValueTask<int> readTask = stream.ReadAsync(buffer, cancellationToken);
        try
        {
            return timeoutMs > 0
                ? await readTask.AsTask().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken)
                    .ConfigureAwait(false)
                : await readTask.ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (firstPacket) throw;
            Log.Warning("Speech streaming TTS idle timeout, dropping rest of sentence.");
            return -1;
        }
    }

    // 整段合成：WAV/MP3 解码成单声道 float（裸 PCM16 先补文件头）
    private static async Task<AudioChunk> SynthesizeSentenceAsync(IAudioProvider provider,
        AudioSynthesisRequest request, CancellationToken cancellationToken)
    {
        AudioSynthesisResult result = await provider.SynthesizeAsync(request, cancellationToken).ConfigureAwait(false);
        await using Stream audioStream = result.Audio;
        using MemoryStream buffer = new();
        await audioStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        byte[] bytes = buffer.ToArray();
        if (result.Format == EAudioFormat.Pcm16)
            bytes = WavEncoder.WrapPcm16(bytes, result.SampleRateHz ?? SentenceFallbackSampleRateHz, 1);
        if (!WavDecoder.TryDecodeToFloat(bytes, out float[] mono, out int sampleRate))
            throw new NotSupportedException("Unsupported audio format from TTS provider.");
        return new AudioChunk(mono, sampleRate, PlaybackSpeed: result.PlaybackSpeed);
    }
}
