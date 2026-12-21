using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 一个话轮的 live 识别：后台打开流式会话（首次要拉起 audio.cpp server 并加载模型，可能几十秒）、
/// 按 <see cref="TryPush"/> 收 PCM、判停后关请求等 final。全程在后台任务里，调用方（会话泵）只做不阻塞投递。
/// </summary>
internal sealed class RealtimeLiveAsrTurn
{
    private const int PcmQueueCapacity = 256; // 20 ms/块 ≈ 5.1 s：打开期间攒得下，满了丢并告警

    private readonly Channel<byte[]> _pcm;
    private readonly CancellationTokenSource _cts;
    private readonly Task<string?> _pipeline; // 打开 → 推 pre-roll 与 PCM → 关请求 → 等 final
    private int _droppedFrames;

    /// <summary>开始一轮 live 识别（立即在后台打开，不等它）</summary>
    /// <param name="transcriber">流式识别能力</param>
    /// <param name="preRoll">起音前保留的音频，打开成功后先补这一段</param>
    /// <param name="onPartial">partial 文本（只用于字幕）</param>
    /// <param name="sessionToken">会话级取消源</param>
    public RealtimeLiveAsrTurn(IStreamingTranscriber transcriber, ReadOnlyMemory<byte> preRoll,
        Action<string> onPartial, CancellationToken sessionToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        _pcm = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(PcmQueueCapacity)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite
            },
            _ => OnFrameDropped());
        _pipeline = Task.Run(() => RunAsync(transcriber, preRoll, onPartial, _cts.Token));
    }

    /// <summary>投一块 20 ms PCM：不等打开、不阻塞，队列满则丢并计数</summary>
    public bool TryPush(byte[] pcm16) => _pcm.Writer.TryWrite(pcm16);

    /// <summary>关闭请求体并等 final；超时/失败/取消返回 null，由调用方回退整段识别</summary>
    public async Task<string?> CompleteAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        _pcm.Writer.TryComplete();
        try
        {
            return await _pipeline.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.Warning($"Realtime live ASR final timed out after {(int)timeout.TotalMilliseconds} ms.");
            Abort();
            return null;
        }
        catch (OperationCanceledException)
        {
            Abort();
            return null;
        }
    }

    /// <summary>放弃本轮：取消后台打开/推送（已打开的会话随任务结束释放），不等待</summary>
    public void Abort()
    {
        _pcm.Writer.TryComplete();
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>释放：同 <see cref="Abort"/></summary>
    public ValueTask DisposeAsync()
    {
        Abort();
        return ValueTask.CompletedTask;
    }

    // 整条流水都在后台：失败按「没拿到 final」处理（返回 null → 上层整段回退），不向外抛
    private async Task<string?> RunAsync(IStreamingTranscriber transcriber, ReadOnlyMemory<byte> preRoll,
        Action<string> onPartial, CancellationToken cancellationToken)
    {
        try
        {
            await using IStreamingAsrSession session = await transcriber.OpenAsync(
                    new StreamingAsrOptions(Model: null, SampleRateHz: 16000, Channels: 1), cancellationToken)
                .ConfigureAwait(false);
            // 打开成功后先补 pre-roll，再补发打开期间攒在通道里的 PCM（顺序不能反）
            if (!preRoll.IsEmpty) await session.PushAsync(preRoll, cancellationToken).ConfigureAwait(false);
            await foreach (byte[] block in _pcm.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await session.PushAsync(block, cancellationToken).ConfigureAwait(false);
            await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            await foreach (AudioTranscriptUpdate update in session.Updates.WithCancellation(cancellationToken)
                               .ConfigureAwait(false))
            {
                if (update.IsFinal) return update.Text;
                if (!string.IsNullOrEmpty(update.Text)) onPartial(update.Text);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime live ASR failed: {e.Message}");
            return null;
        }
    }

    private void OnFrameDropped()
    {
        if (Interlocked.Increment(ref _droppedFrames) == 1)
            Log.Warning("Realtime live ASR PCM queue overflow; dropping audio frames.");
    }
}
