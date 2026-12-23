using System.Buffers.Binary;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// 句子合成出口（实时与朗读共用）：流式优先并按声道数/采样率换算成单声道 float 块；
/// 确定性不支持（NotSupportedException）才在本会话停用流式并回退整段；其它失败/首包超时只回退本句；
/// 后续包空闲超时放弃本句剩余、不回退重播；开关关闭或不允许流式时直接整段
/// </summary>
public class SpeechChunkStreamerTests
{
    [Fact]
    public async Task StreamingPreferred_ConvertsStereoPcmToMonoChunks()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 4, channels: 2, value: 16384)), EAudioFormat.Pcm16, 48000, Channels: 2)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        List<AudioChunk> chunks = await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None));

        AudioChunk chunk = Assert.Single(chunks);
        Assert.True(chunk.Streamed);
        Assert.Equal(48000, chunk.SampleRateHz);
        Assert.Equal(4, chunk.Samples.Length); // 双声道 4 帧 → 单声道 4 采样
        Assert.Equal(16384 / (float)short.MaxValue, chunk.Samples[0], 3);
        Assert.Equal(1, provider.StreamingCalls);
        Assert.Equal(0, provider.SentenceCalls);
    }

    [Fact]
    public async Task StreamingPcm_Mono16k_KeepsRateAndSampleCount()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 6, channels: 1, value: 1000)), EAudioFormat.Pcm16, 16000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        List<AudioChunk> chunks = await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None));

        AudioChunk chunk = Assert.Single(chunks);
        Assert.Equal(16000, chunk.SampleRateHz);
        Assert.Equal(6, chunk.Samples.Length);
    }

    [Fact]
    public async Task NotSupported_FallsBackToSentence_AndStopsTryingInThisSession()
    {
        int fallbackNotified = 0;
        FakeSynthesisProvider provider = new()
        {
            StreamingError = () => new NotSupportedException("no streaming"),
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[8], 16000, 1)), EAudioFormat.Wav)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions { OnStreamFallback = () => fallbackNotified++ });

        for (int i = 0; i < 2; i++)
        {
            List<AudioChunk> chunks = await Collect(streamer.SynthesizeAsync(
                provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None));
            AudioChunk chunk = Assert.Single(chunks);
            Assert.False(chunk.Streamed);
            Assert.Equal(16000, chunk.SampleRateHz);
            Assert.Equal(8, chunk.Samples.Length);
        }

        Assert.Equal(1, provider.StreamingCalls); // 确定性不支持后不再试
        Assert.Equal(2, provider.SentenceCalls);
        Assert.Equal(1, fallbackNotified);

        // 新建的 streamer（如朗读重新开一段）对同一 provider、同一模型与语种也不再试
        SpeechChunkStreamer next = new(new SpeechChunkOptions { OnStreamFallback = () => fallbackNotified++ });
        await Collect(next.SynthesizeAsync(provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None));
        Assert.Equal(1, provider.StreamingCalls);
        Assert.Equal(3, provider.SentenceCalls);
        Assert.Equal(1, fallbackNotified);
    }

    [Fact]
    public async Task NotSupported_IsRememberedAcrossStreamers_ButNotForAnotherModel()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingError = () => new NotSupportedException("no streaming"),
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[8], 16000, 1)), EAudioFormat.Wav)
        };
        AudioSynthesisRequest request = new("hi", Model: "model-a", Language: "zh");

        for (int i = 0; i < 2; i++)
            await Collect(new SpeechChunkStreamer(new SpeechChunkOptions())
                .SynthesizeAsync(provider, request, true, CancellationToken.None));
        Assert.Equal(1, provider.StreamingCalls);

        await Collect(new SpeechChunkStreamer(new SpeechChunkOptions())
            .SynthesizeAsync(provider, request with { Model = "model-b" }, true, CancellationToken.None));
        Assert.Equal(2, provider.StreamingCalls); // 换了模型要重新试流式
    }

    [Fact]
    public async Task OtherFailure_FallsBackForThatSentenceOnly_AndKeepsStreamingNextTime()
    {
        int fallbackNotified = 0;
        FakeSynthesisProvider provider = new()
        {
            StreamingError = () => new InvalidOperationException("boom"),
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[8], 16000, 1)), EAudioFormat.Wav)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions { OnStreamFallback = () => fallbackNotified++ });

        AudioChunk fallback = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("one"), true, CancellationToken.None)));
        Assert.False(fallback.Streamed);

        provider.StreamingError = null;
        provider.StreamingResult = () => new AudioSynthesisResult(
            new MemoryStream(Pcm16(frames: 3, channels: 1, value: 500)), EAudioFormat.Pcm16, 16000);
        AudioChunk streamed = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("two"), true, CancellationToken.None)));

        Assert.True(streamed.Streamed);
        Assert.Equal(2, provider.StreamingCalls);
        Assert.Equal(1, provider.SentenceCalls);
        Assert.Equal(1, fallbackNotified);
    }

    [Fact]
    public async Task FirstPacketTimeout_FallsBackToSentence()
    {
        int fallbackNotified = 0;
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(new GatedStream([], blockAfterFirst: true),
                EAudioFormat.Pcm16, 16000),
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[8], 16000, 1)), EAudioFormat.Wav)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions
        {
            FirstPacketTimeoutMs = () => 50,
            OnStreamFallback = () => fallbackNotified++
        });

        AudioChunk chunk = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None)));

        Assert.False(chunk.Streamed);
        Assert.Equal(1, provider.SentenceCalls);
        Assert.Equal(1, fallbackNotified);
    }

    [Fact]
    public async Task IdleTimeoutAfterFirstChunk_KeepsWhatArrived_AndDoesNotReplayWholeSentence()
    {
        int fallbackNotified = 0;
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new GatedStream(Pcm16(frames: 2, channels: 1, value: 800), blockAfterFirst: true),
                EAudioFormat.Pcm16, 16000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions
        {
            IdleTimeoutMs = () => 50,
            OnStreamFallback = () => fallbackNotified++
        });

        List<AudioChunk> chunks = await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None));

        AudioChunk chunk = Assert.Single(chunks);
        Assert.True(chunk.Streamed);
        Assert.Equal(2, chunk.Samples.Length);
        Assert.Equal(0, provider.SentenceCalls);
        Assert.Equal(0, fallbackNotified);
    }

    [Fact]
    public async Task PlaybackSpeed_NonUnit_StillStreams_AndCarriesResidual()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 4, channels: 1, value: 1000)), EAudioFormat.Pcm16, 16000,
                PlaybackSpeed: 2f)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        AudioChunk chunk = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi", Speed: 2f), true, CancellationToken.None)));

        Assert.True(chunk.Streamed);
        Assert.Equal(1, provider.StreamingCalls); // 非原速照样流式，首响不受影响
        Assert.Equal(2f, chunk.PlaybackSpeed); // 残差带到块上，播放端 WSOLA 补
        Assert.Equal(4, chunk.Samples.Length); // 块内不拉伸
    }

    [Fact]
    public async Task PlaybackSpeed_SentenceFallback_CarriesResidual_WithoutStretching()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingError = () => new NotSupportedException("no streaming"),
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[16000], 16000, 1)), EAudioFormat.Wav, PlaybackSpeed: 2f)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        AudioChunk chunk = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi", Speed: 2f), true, CancellationToken.None)));

        Assert.False(chunk.Streamed);
        Assert.Equal(16000, chunk.Samples.Length); // 不在合成出口拉伸，播放端补
        Assert.Equal(2f, chunk.PlaybackSpeed);
    }

    [Fact]
    public async Task PlaybackSpeed_Unit_StillStreams()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 4, channels: 1, value: 1000)), EAudioFormat.Pcm16, 16000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        AudioChunk chunk = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi", Speed: 1f), true, CancellationToken.None)));

        Assert.True(chunk.Streamed);
        Assert.Equal(1, provider.StreamingCalls);
        Assert.Equal(1f, chunk.PlaybackSpeed);
    }

    [Fact]
    public async Task SentencePcm16_GetsHeader_AndKeepsItsSampleRate()
    {
        FakeSynthesisProvider provider = new()
        {
            SentenceResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 5, channels: 1, value: 1200)), EAudioFormat.Pcm16, 24000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        AudioChunk chunk = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None)));

        Assert.False(chunk.Streamed);
        Assert.Equal(24000, chunk.SampleRateHz);
        Assert.Equal(5, chunk.Samples.Length);
    }

    [Fact]
    public async Task StreamingNotAllowedOrDisabled_GoesStraightToSentence()
    {
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(
                new MemoryStream(Pcm16(frames: 2, channels: 1, value: 100)), EAudioFormat.Pcm16, 16000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        AudioChunk disallowed = Assert.Single(await Collect(streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), false, CancellationToken.None)));
        Assert.False(disallowed.Streamed);
        Assert.Equal(0, provider.StreamingCalls);

        SpeechChunkStreamer disabled = new(new SpeechChunkOptions { StreamingEnabled = () => false });
        AudioChunk off = Assert.Single(await Collect(disabled.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None)));
        Assert.False(off.Streamed);
        Assert.Equal(0, provider.StreamingCalls);
        Assert.Equal(2, provider.SentenceCalls);
    }

    [Fact]
    public async Task ConsumerStopsEarly_CancelsBackgroundStreaming()
    {
        GatedStream stream = new(Pcm16(frames: 2, channels: 1, value: 800), blockAfterFirst: true);
        FakeSynthesisProvider provider = new()
        {
            StreamingResult = () => new AudioSynthesisResult(stream, EAudioFormat.Pcm16, 16000)
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions());

        await foreach (AudioChunk chunk in streamer.SynthesizeAsync(
            provider, new AudioSynthesisRequest("hi"), true, CancellationToken.None))
        {
            Assert.True(chunk.Streamed);
            break;
        }

        await stream.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Cancellation_PropagatesInsteadOfFallingBack()
    {
        CancellationTokenSource cancel = new();
        int fallbackNotified = 0;
        FakeSynthesisProvider provider = new()
        {
            StreamingError = () => new OperationCanceledException(cancel.Token),
            SentenceResult = () => throw new InvalidOperationException("must not fall back")
        };
        SpeechChunkStreamer streamer = new(new SpeechChunkOptions { OnStreamFallback = () => fallbackNotified++ });
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collect(
            streamer.SynthesizeAsync(provider, new AudioSynthesisRequest("hi"), true, cancel.Token)));

        Assert.Equal(0, provider.SentenceCalls);
        Assert.Equal(0, fallbackNotified);
    }

    private static async Task<List<AudioChunk>> Collect(IAsyncEnumerable<AudioChunk> chunks)
    {
        List<AudioChunk> list = [];
        await foreach (AudioChunk chunk in chunks) list.Add(chunk);
        return list;
    }

    private static byte[] Pcm16(int frames, int channels, short value)
    {
        byte[] bytes = new byte[frames * 2 * channels];
        for (int i = 0; i < bytes.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), value);
        return bytes;
    }

    /// <summary>可选：先给一段字节，之后要么结束、要么卡住直到取消（模拟流不来了）</summary>
    private sealed class GatedStream(byte[] first, bool blockAfterFirst) : Stream
    {
        private int _sent;

        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => first.Length;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < first.Length)
            {
                int take = Math.Min(buffer.Length, first.Length - _sent);
                first.AsSpan(_sent, take).CopyTo(buffer.Span);
                _sent += take;
                return take;
            }
            if (blockAfterFirst)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Canceled.TrySetResult();
                    throw;
                }
            }

            return 0;
        }
    }

    private sealed class FakeSynthesisProvider : IAudioProvider, IStreamingAudioSynthesizer
    {
        public Func<AudioSynthesisResult>? SentenceResult { get; set; }

        public Func<AudioSynthesisResult>? StreamingResult { get; set; }

        public Func<Exception>? StreamingError { get; set; }

        public int StreamingCalls { get; private set; }

        public int SentenceCalls { get; private set; }

        public string Id => "fake";
        public string DisplayName => "fake";
        public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;
        public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability> { EAudioCapability.Tts };
        public bool IsLocal => true;

        public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request, CancellationToken cancellationToken)
        {
            SentenceCalls++;
            return Task.FromResult(SentenceResult?.Invoke() ?? new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[8], 16000, 1)), EAudioFormat.Wav));
        }

        public Task<AudioSynthesisResult> SynthesizeStreamingAsync(AudioSynthesisRequest request,
            CancellationToken cancellationToken)
        {
            StreamingCalls++;
            if (StreamingError != null) return Task.FromException<AudioSynthesisResult>(StreamingError());
            return Task.FromResult(StreamingResult!.Invoke());
        }

        public Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
