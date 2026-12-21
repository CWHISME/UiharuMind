using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 一条 live 转录连接（audio.cpp /v1/audio/transcriptions/live）。请求体是 chunked 流，边写 PCM 边读 SSE；
/// M0 实测响应头在请求体写完前就返回（ResponseHeadersRead），qwen3-asr 无 partial、文本只在 done 一次性给出。
/// </summary>
internal sealed class AudioCppLiveTranscriptionConnection : IStreamingAsrSession
{
    private static readonly TimeSpan PumpShutdownTimeout = TimeSpan.FromSeconds(2); // 等 SSE 读任务收尾的上限

    private readonly HttpResponseMessage _response;
    private readonly ProducerConsumerStream _requestBody;
    private readonly Channel<AudioTranscriptUpdate> _updates = Channel.CreateUnbounded<AudioTranscriptUpdate>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _pump;
    private int _revision;
    private bool _completed;
    private bool _disposed;

    /// <summary></summary>
    public AudioCppLiveTranscriptionConnection(HttpResponseMessage response, ProducerConsumerStream requestBody,
        CancellationToken cancellationToken)
    {
        _response = response;
        _requestBody = requestBody;
        _pump = Task.Run(async () => await PumpSseAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>partial 与 final 更新</summary>
    public IAsyncEnumerable<AudioTranscriptUpdate> Updates => _updates.Reader.ReadAllAsync();

    /// <summary>追加 PCM16LE（写入请求体流）</summary>
    public async ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        if (_completed || _disposed) return;
        await _requestBody.WriteAsync(pcm16Le, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>关闭请求体，等 SSE 给出 final 后结束</summary>
    public ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        if (_completed) return ValueTask.CompletedTask;
        _completed = true;
        _requestBody.Complete();
        return ValueTask.CompletedTask;
    }

    /// <summary>释放：中止请求体、等后台读取结束（有上限，SSE 卡住也照样释放响应）、释放响应</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _requestBody.Fail(new OperationCanceledException());
        _updates.Writer.TryComplete();
        try { await _pump.WaitAsync(PumpShutdownTimeout).ConfigureAwait(false); }
        catch (TimeoutException) { Log.Warning("Live transcription pump did not stop in time."); }
        catch (OperationCanceledException) { }
        catch (Exception) { /* 断开连接属正常收尾 */ }
        _response.Dispose();
        _requestBody.Dispose();
    }

    private async Task PumpSseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using Stream input = await _response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using StreamReader reader = new(input, Encoding.UTF8);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line["data:".Length..].Trim();
                if (payload == "[DONE]") break;

                using JsonDocument doc = JsonDocument.Parse(payload);
                JsonElement root = doc.RootElement;
                string type = root.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "";
                if (type == "error")
                {
                    string message = root.TryGetProperty("error", out JsonElement err) && err.ValueKind == JsonValueKind.Object &&
                                     err.TryGetProperty("message", out JsonElement m)
                        ? m.GetString() ?? ""
                        : payload;
                    throw new InvalidOperationException($"Live transcription error: {message}");
                }
                if (type is not ("transcript.text.delta" or "transcript.text.done")) continue;

                // M0：qwen3-asr 的 delta 为空、文本只在 done；两种都投影成累计文本，只有 done 进提交
                string text = root.TryGetProperty("text", out JsonElement textEl) ? textEl.GetString() ?? "" : "";
                bool isFinal = type == "transcript.text.done";
                _updates.Writer.TryWrite(new AudioTranscriptUpdate(text, isFinal, ++_revision));
                if (isFinal) break;
            }
        }
        finally
        {
            _updates.Writer.TryComplete();
        }
    }
}

/// <summary>
/// 把 <see cref="ProducerConsumerStream"/> 作为请求体的 HttpContent：HttpClient 从流里读，会话往流里写。
/// 长度未知，HttpClient 自动用 chunked。
/// </summary>
internal sealed class PumpHttpContent(Stream source) : HttpContent
{
    private readonly Stream _source = source;

    /// <summary>请求体类型</summary>
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        _source.CopyToAsync(stream);

    /// <summary>请求体类型</summary>
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context,
        CancellationToken cancellationToken) => _source.CopyToAsync(stream, cancellationToken);

    /// <summary>长度未知（chunked）</summary>
    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
