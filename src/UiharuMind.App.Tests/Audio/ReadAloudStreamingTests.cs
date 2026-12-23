using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Audio;

namespace UiharuMind.App.Tests.Audio;

/// <summary>
/// 朗读走共享合成出口 + 常驻流式输出：流式逐块入队、停止立刻静音且不再往下念、
/// 开关关闭或 provider 不支持流式时整段回退（仍经常驻输出）；PlayFileAsync 那份一次性播放器不受影响
/// </summary>
public class ReadAloudStreamingTests
{
    private readonly RecordingMessageService _messages = new();

    [Fact]
    public async Task StreamingProvider_EnqueuesChunksIntoStreamingOutput_ThenGoesIdle()
    {
        FakeAudioOutput output = new();
        FakeStreamingAudioPlayer player = new(output);
        StreamingTtsProvider tts = new() { Channels = 2 };
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages, streaming: player);
        List<EReadAloudState> states = [];
        service.StateChanged += () => states.Add(service.State);

        bool ok = await service.ToggleAsync(new object(), "你好。");

        Assert.True(ok);
        Assert.Equal(1, player.OpenCount);
        Assert.Equal(1, tts.StreamingCalls);
        Assert.Equal(0, tts.SentenceCalls);
        Assert.Equal(320, output.TotalSamplesEnqueued); // 640 字节双声道 PCM → 320 个单声道帧
        Assert.True(output.WaitDrainedCalled);
        Assert.Equal([EReadAloudState.Preparing, EReadAloudState.Speaking, EReadAloudState.Idle], states.Distinct());
        Assert.Equal(EReadAloudState.Idle, service.State);
        Assert.False(output.IsOpen); // 会话结束释放常驻输出
    }

    [Fact]
    public async Task Stop_SilencesStreamingOutput_AndReadingReturnsFalse()
    {
        FakeAudioOutput output = new()
        {
            DrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        FakeStreamingAudioPlayer player = new(output);
        StreamingTtsProvider tts = new();
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages, streaming: player);
        object owner = new();

        Task<bool> reading = service.ToggleAsync(owner, "第一句。第二句。");
        await WaitUntilAsync(() => output.EnqueueCount > 0 && output.WaitDrainedCalled, "朗读未进入流式播放");
        service.Stop();

        Assert.Equal(EReadAloudState.Idle, service.State);
        Assert.True(output.ClearCount >= 1, "停止时没有立刻静音常驻输出");
        Assert.False(await reading.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.False(output.IsOpen);
    }

    [Fact]
    public async Task NonStreamingProvider_FallsBackToSentenceLevel_StillThroughStreamingOutput()
    {
        FakeAudioOutput output = new();
        FakeStreamingAudioPlayer player = new(output);
        FakeAudioProvider tts = new(); // 只回 WAV，不支持流式
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages, streaming: player);

        bool ok = await service.ToggleAsync(new object(), "你好。");

        Assert.True(ok);
        Assert.Single(tts.Requests);
        Assert.Equal(160, output.TotalSamplesEnqueued);
        Assert.True(output.WaitDrainedCalled);
        Assert.Equal(1, player.OpenCount);
    }

    [Fact]
    public async Task StreamingDisabled_UsesSentenceSynthesis()
    {
        FakeAudioOutput output = new();
        FakeStreamingAudioPlayer player = new(output);
        StreamingTtsProvider tts = new();
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages, streaming: player,
            streamingSettings: new RealtimeVoiceSettingConfig { TtsStreamingEnabled = false });

        Assert.True(await service.ToggleAsync(new object(), "你好。"));

        Assert.Equal(0, tts.StreamingCalls);
        Assert.Equal(1, tts.SentenceCalls);
        Assert.Equal(160, output.TotalSamplesEnqueued);
    }

    [Fact]
    public async Task StreamingFailure_FallsBackToSentenceSynthesis()
    {
        FakeAudioOutput output = new();
        FakeStreamingAudioPlayer player = new(output);
        StreamingTtsProvider tts = new() { StreamingError = new InvalidOperationException("stream broken") };
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages, streaming: player);

        Assert.True(await service.ToggleAsync(new object(), "你好。"));

        Assert.Equal(1, tts.StreamingCalls);
        Assert.Equal(1, tts.SentenceCalls);
        Assert.Equal(160, output.TotalSamplesEnqueued);
        Assert.Empty(_messages.Notifications); // 朗读为流式失败静默回退，不额外提示
    }

    [Fact]
    public async Task ResidualPlaybackSpeed_PassesThroughToOutput()
    {
        FakeAudioOutput output = new();
        FakeStreamingAudioPlayer player = new(output);
        StreamingTtsProvider tts = new() { PlaybackSpeed = 1.5f }; // 模型自己不会变速
        ReadAloudService service = new(_ => tts, new RecordingAudioPlayer(), _messages,
            speed: () => 1.5f, streaming: player);

        Assert.True(await service.ToggleAsync(new object(), "你好。"));

        Assert.Equal(1, tts.StreamingCalls); // 非原速照样流式，不退回整段
        Assert.Equal(1.5f, output.LastPlaybackSpeed); // 残差语速交给播放端
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(message);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>既是 IAudioProvider（整段回 16 kHz 单声道 WAV）又会流式（回 PCM16）的假 provider</summary>
    private sealed class StreamingTtsProvider : IAudioProvider, IStreamingAudioSynthesizer
    {
        public int Channels { get; set; } = 1;

        /// <summary>结果里带回的残差语速（模型自己不会变速时的口径）</summary>
        public float PlaybackSpeed { get; set; } = 1f;

        public Exception? StreamingError { get; set; }

        public int StreamingCalls { get; private set; }

        public int SentenceCalls { get; private set; }

        public string Id => "local-fake";
        public string DisplayName => "local-fake";
        public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;
        public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability> { EAudioCapability.Tts };
        public bool IsLocal => true;

        public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request, CancellationToken cancellationToken)
        {
            SentenceCalls++;
            return Task.FromResult(new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[160], 16000, 1)), EAudioFormat.Wav,
                PlaybackSpeed: PlaybackSpeed));
        }

        public Task<AudioSynthesisResult> SynthesizeStreamingAsync(AudioSynthesisRequest request,
            CancellationToken cancellationToken)
        {
            StreamingCalls++;
            if (StreamingError != null) return Task.FromException<AudioSynthesisResult>(StreamingError);
            byte[] pcm = new byte[640 * Channels];
            return Task.FromResult(new AudioSynthesisResult(new MemoryStream(pcm), EAudioFormat.Pcm16, 16000,
                PlaybackSpeed: PlaybackSpeed, Channels: Channels));
        }

        public Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
