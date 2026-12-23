using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 朗读的出声目标：一句的音频块喂给播放。流式用常驻输出边到边播；没接常驻输出时退回一次性播放器
/// </summary>
internal interface IReadAloudSink : IAsyncDisposable
{
    /// <summary>放这一句（块按到达顺序）；返回 false 表示被别处的播放顶掉，别再往下念</summary>
    Task<bool> PlayAsync(IAsyncEnumerable<AudioChunk> chunks, CancellationToken cancellationToken);

    /// <summary>句子都投完了：等最后一句真的放完</summary>
    Task WaitFinishedAsync(CancellationToken cancellationToken);

    /// <summary>立刻静音（停下时用，不等播放循环收尾）</summary>
    void Silence();
}

/// <summary>
/// 常驻流式输出：块到即入队，设备在后台放；一条朗读会话只开一次设备，结束释放。
/// 没有「被别处顶掉」这回事：新的一段会先停掉旧会话（取消 + <see cref="Silence"/>）
/// </summary>
internal sealed class StreamingReadAloudSink : IReadAloudSink
{
    private readonly IAudioOutput _output;

    private StreamingReadAloudSink(IAudioOutput output)
    {
        _output = output;
    }

    /// <summary>打开常驻输出</summary>
    public static async Task<StreamingReadAloudSink> OpenAsync(IStreamingAudioPlayer player,
        CancellationToken cancellationToken) =>
        new(await player.OpenAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>底下的输出（停下时拿它立刻静音）</summary>
    public IAudioOutput Output => _output;

    /// <summary>入队这一句的块，不阻塞等播放</summary>
    public async Task<bool> PlayAsync(IAsyncEnumerable<AudioChunk> chunks, CancellationToken cancellationToken)
    {
        await foreach (AudioChunk chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
            _output.Enqueue(chunk.Samples, chunk.SampleRateHz, chunk.PlaybackSpeed);
        return true;
    }

    /// <summary>等队列播空</summary>
    public Task WaitFinishedAsync(CancellationToken cancellationToken) => _output.WaitDrainedAsync(cancellationToken);

    /// <summary>立刻静音并丢未播内容</summary>
    public void Silence()
    {
        try
        {
            _output.Clear();
        }
        catch (ObjectDisposedException)
        {
            // 已经收尾了
        }
    }

    public ValueTask DisposeAsync() => _output.DisposeAsync();
}

/// <summary>
/// 一次性播放器：每句的块拼成一个 WAV 再放（没有常驻输出时的退路）。
/// 被别处播放顶掉时 <see cref="IAudioPlayer.PlayAsync"/> 返回 false
/// </summary>
internal sealed class PlayerReadAloudSink : IReadAloudSink
{
    private readonly IAudioPlayer _player;

    public PlayerReadAloudSink(IAudioPlayer player)
    {
        _player = player;
    }

    /// <summary>拼成一段 WAV 交给播放器，等它放完</summary>
    public async Task<bool> PlayAsync(IAsyncEnumerable<AudioChunk> chunks, CancellationToken cancellationToken)
    {
        List<float> samples = [];
        int sampleRate = 0;
        float speed = 1f;
        await foreach (AudioChunk chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (sampleRate == 0)
            {
                sampleRate = chunk.SampleRateHz;
                speed = chunk.PlaybackSpeed;
            }

            if (chunk.SampleRateHz != sampleRate) continue; // 一句之内采样率不会变；变了就丢，免得变速
            samples.AddRange(chunk.Samples);
        }

        if (samples.Count == 0) return true;
        byte[] wav = WavEncoder.Encode(samples.ToArray(), sampleRate, 1);
        using MemoryStream stream = new(wav, false);
        return await _player.PlayAsync(new AudioSynthesisResult(stream, EAudioFormat.Wav, PlaybackSpeed: speed),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>每句都已等放完，没有尾巴要等</summary>
    public Task WaitFinishedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>停下靠取消 token，播放器自己会停</summary>
    public void Silence()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
