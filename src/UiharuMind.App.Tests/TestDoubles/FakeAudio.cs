using UiharuMind.Core.AI.Audio;

namespace UiharuMind.App.Tests.TestDoubles;

/// <summary>
/// 不出声的合成：记下请求，回一小段静音 WAV；设了 <see cref="Error"/> 就抛它
/// </summary>
internal sealed class FakeAudioProvider : IAudioProvider
{
    public List<AudioSynthesisRequest> Requests { get; } = [];

    /// <summary>听写过的音频（字节）</summary>
    public List<byte[]> Transcriptions { get; } = [];

    /// <summary>听写回的文字</summary>
    public string TranscribedText { get; set; } = "";

    public Exception? Error { get; set; }

    /// <summary>不为 null 时听写会卡在这里，直到取消（验证复核取消）</summary>
    public TaskCompletionSource? TranscriptionGate { get; set; }

    private int _transcriptionCancelled;

    /// <summary>听写被取消的次数</summary>
    public int TranscriptionCancelledCount => System.Threading.Volatile.Read(ref _transcriptionCancelled);

    public string Id => "fake";

    public string DisplayName => "fake";

    public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;

    public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability> { EAudioCapability.Tts };

    public bool IsLocal { get; set; } = true;

    public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (Error != null) return Task.FromException<AudioSynthesisResult>(Error);
        return Task.FromResult(new AudioSynthesisResult(new MemoryStream(WavEncoder.Encode(new float[160], 16000, 1)),
            EAudioFormat.Wav));
    }

    public async Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        await request.Audio.CopyToAsync(buffer, cancellationToken);
        lock (Transcriptions) Transcriptions.Add(buffer.ToArray());
        if (TranscriptionGate != null)
        {
            try { await TranscriptionGate.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                System.Threading.Interlocked.Increment(ref _transcriptionCancelled);
                throw;
            }
        }
        if (Error != null) throw Error;
        return new AudioTranscriptionResult(TranscribedText);
    }
}

/// <summary>
/// 不碰麦克风的录音：停下时交出给定的那段；可设成打不开麦克风
/// </summary>
internal sealed class FakeAudioRecorder : IAudioRecorder
{
    public AudioRecording Recording { get; set; } = Speech(TimeSpan.FromSeconds(1));

    public bool FailToStart { get; set; }

    public bool IsRecording { get; private set; }

    public event Action<float>? LevelChanged;

    public int SampleRate { get; private set; }

    public void Start(int sampleRate = IAudioRecorder.SpeechSampleRate)
    {
        if (FailToStart) throw new AudioDeviceException("no microphone");
        SampleRate = sampleRate;
        IsRecording = true;
        LevelChanged?.Invoke(0.5f);
    }

    public AudioRecording? Stop()
    {
        if (!IsRecording) return null;
        IsRecording = false;
        return Recording;
    }

    public void Cancel() => IsRecording = false;

    /// <summary>一段有声音的录音</summary>
    public static AudioRecording Speech(TimeSpan duration, float peak = 0.4f) =>
        new(WavEncoder.Encode(new float[(int)(16000 * duration.TotalSeconds)], 16000, 1), duration, peak);
}

/// <summary>
/// 不出声的播放：记下放过的格式与字节数，立刻放完
/// </summary>
internal sealed class RecordingAudioPlayer : IAudioPlayer
{
    public List<(EAudioFormat Format, long Bytes)> Played { get; } = [];

    public bool IsPlaying => false;

    public async Task<bool> PlayAsync(AudioSynthesisResult audio, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        await audio.Audio.CopyToAsync(buffer, cancellationToken);
        Played.Add((audio.Format, buffer.Length));
        return true;
    }

    public void Stop()
    {
    }
}

/// <summary>
/// 不碰麦克风的持续采集：测试推帧触发 SamplesAvailable
/// </summary>
internal sealed class FakeAudioCapture : IAudioCapture
{
    public bool IsCapturing { get; private set; }

    public event PcmSamplesHandler? SamplesAvailable;

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    /// <summary>为 true 时 Start 抛异常（模拟启动半途失败）</summary>
    public bool FailOnStart { get; set; }

    /// <summary>为 true 时 Stop 抛异常（模拟停止时设备释放失败）</summary>
    public bool FailOnStop { get; set; }

    public void Start(int sampleRateHz = IAudioRecorder.SpeechSampleRate)
    {
        if (FailOnStart) throw new AudioDeviceException("capture start failed");
        IsCapturing = true;
        StartCount++;
    }

    public void Stop()
    {
        if (FailOnStop) throw new AudioDeviceException("capture stop failed");
        IsCapturing = false;
        StopCount++;
    }

    public void Dispose() => IsCapturing = false;

    /// <summary>从测试推一帧</summary>
    public void Push(params float[] samples) => SamplesAvailable?.Invoke(samples);
}

/// <summary>
/// 记录入队采样与清空次数的输出
/// </summary>
internal sealed class FakeAudioOutput : IAudioOutput
{
    public bool IsOpen { get; private set; } = true;

    public TimeSpan Backlog { get; set; } = TimeSpan.Zero;

    /// <summary>不为 null 时 WaitDrainedAsync 会卡在这里（模拟设备还在排空，钉住播报尾段）</summary>
    public TaskCompletionSource? DrainGate { get; set; }

    public long PlayedSamples { get; private set; }

    public int EnqueueCount { get; private set; }

    public int ClearCount { get; private set; }

    public bool WaitDrainedCalled { get; private set; }

    public int TotalSamplesEnqueued { get; private set; }

    /// <summary>最近一次入队的残差语速</summary>
    public float LastPlaybackSpeed { get; private set; } = 1f;

    public void Enqueue(ReadOnlySpan<float> mono, int sampleRateHz, float playbackSpeed = 1f)
    {
        EnqueueCount++;
        TotalSamplesEnqueued += mono.Length;
        LastPlaybackSpeed = playbackSpeed;
    }

    public async Task WaitDrainedAsync(CancellationToken cancellationToken)
    {
        WaitDrainedCalled = true;
        if (DrainGate != null) await DrainGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>当前是否被临时静音（抢话探针）</summary>
    public bool Muted { get; private set; }

    /// <summary>SetMuted(true) 的累计次数（验证文本复核前不会提前静音播放）</summary>
    public int MuteOnCount { get; private set; }

    public void SetMuted(bool muted)
    {
        if (muted) MuteOnCount++;
        Muted = muted;
    }

    /// <summary>当前是否暂停（延迟打断：起音只暂停朗读）</summary>
    public bool Paused { get; private set; }

    /// <summary>Pause 调用次数</summary>
    public int PauseCount { get; private set; }

    /// <summary>Resume 调用次数</summary>
    public int ResumeCount { get; private set; }

    public void Pause()
    {
        if (Paused) return;
        Paused = true;
        PauseCount++;
    }

    public void Resume()
    {
        if (!Paused) return;
        Paused = false;
        ResumeCount++;
    }

    public void Clear()
    {
        ClearCount++;
        Paused = false;
    }

    public ValueTask DisposeAsync()
    {
        IsOpen = false;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 打开即返回固定输出的播放器
/// </summary>
internal sealed class FakeStreamingAudioPlayer(IAudioOutput output) : IStreamingAudioPlayer
{
    public IAudioOutput Output { get; } = output;

    public int OpenCount { get; private set; }

    public Task<IAudioOutput> OpenAsync(CancellationToken cancellationToken)
    {
        OpenCount++;
        return Task.FromResult(Output);
    }
}

/// <summary>
/// 不碰设备的全双工会话：采集推帧走 <see cref="FakeAudioCapture"/>，播放走 <see cref="FakeAudioOutput"/>
/// </summary>
internal sealed class FakeFullDuplexAudio : IFullDuplexAudio
{
    public FakeAudioCapture Capture { get; } = new();

    public FakeAudioOutput Output { get; } = new();

    public int DisposeCount { get; private set; }

    IAudioOutput IFullDuplexAudio.Output => Output;

    public bool IsCapturing => Capture.IsCapturing;

    /// <summary>最近一次诊断窗的 AEC 衰减（dB）；null 表示还没量到（按泄漏处理）</summary>
    public double? EchoReturnLossDb { get; set; }

    public event PcmSamplesHandler? SamplesAvailable
    {
        add => Capture.SamplesAvailable += value;
        remove => Capture.SamplesAvailable -= value;
    }

    public void Start() => Capture.Start();

    public void Stop() => Capture.Stop();

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        return Output.DisposeAsync();
    }
}

/// <summary>
/// 可设成打不开的全双工工厂：默认失败（让老用例继续走分离的回退路径），<see cref="Fail"/> 置 false 后返回固定会话
/// </summary>
internal sealed class FakeFullDuplexAudioFactory : IFullDuplexAudioFactory
{
    public FakeFullDuplexAudio Duplex { get; } = new();

    public bool Fail { get; set; } = true;

    public string FailReason { get; set; } = "device_unavailable";

    public int OpenCount { get; private set; }

    public FullDuplexAudioOptions? LastOptions { get; private set; }

    public Task<IFullDuplexAudio> OpenAsync(FullDuplexAudioOptions options, CancellationToken cancellationToken)
    {
        OpenCount++;
        LastOptions = options;
        if (Fail) throw new FullDuplexAudioException(FailReason, "fake full-duplex failure");
        return Task.FromResult<IFullDuplexAudio>(Duplex);
    }
}

/// <summary>
/// 按脚本推 VAD 事件的检测：脚本项 true=SpeechStarted，false=SpeechEnded
/// </summary>
internal sealed class FakeVadDetector : IVadDetector
{
    private readonly Queue<bool> _script;

    public FakeVadDetector(params bool[] script) => _script = new Queue<bool>(script);

    public bool IsAvailable { get; set; } = true;

    public FakeVadSession? LastSession { get; private set; }

    public Task<IVadSession> OpenAsync(VadOptions options, CancellationToken cancellationToken)
    {
        LastSession = new FakeVadSession(_script);
        return Task.FromResult<IVadSession>(LastSession);
    }
}

/// <summary>
/// 推一块 PCM 就按脚本吐一个事件；脚本空则不吐
/// </summary>
internal sealed class FakeVadSession(Queue<bool> script) : IVadSession
{
    private readonly System.Threading.Channels.Channel<VadEvent> _events =
        System.Threading.Channels.Channel.CreateUnbounded<VadEvent>();
    private long _index;

    public IAsyncEnumerable<VadEvent> Events => _events.Reader.ReadAllAsync();

    public int PushCount { get; private set; }

    /// <summary>VAD 当前是否在说话（EmitSpeech/PushAsync 脚本同步维护）</summary>
    public bool IsSpeaking { get; private set; }

    /// <summary>按调用时序手动发一个 VAD 事件，用于精确控制多轮对话的起音/静音边界</summary>
    public void EmitSpeech(bool started)
    {
        IsSpeaking = started;
        _events.Writer.TryWrite(new VadEvent(
            started ? EVadEventKind.SpeechStarted : EVadEventKind.SpeechEnded, _index));
    }

    public ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        PushCount++;
        if (script.Count > 0)
        {
            bool started = script.Dequeue();
            IsSpeaking = started;
            _events.Writer.TryWrite(new VadEvent(
                started ? EVadEventKind.SpeechStarted : EVadEventKind.SpeechEnded, _index));
        }
        _index += pcm16Le.Length / 2;
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 可控的流式 ASR：CompleteAsync 后按 FinalText 产出 final
/// </summary>
internal sealed class FakeStreamingTranscriber : IStreamingTranscriber
{
    public string FinalText { get; set; } = "测试识别";

    public FakeStreamingAsrSession? LastSession { get; private set; }

    public Task<IStreamingAsrSession> OpenAsync(StreamingAsrOptions options, CancellationToken cancellationToken)
    {
        LastSession = new FakeStreamingAsrSession(FinalText);
        return Task.FromResult<IStreamingAsrSession>(LastSession);
    }
}

/// <summary>
/// 记录推入字节；CompleteAsync 时吐 final
/// </summary>
internal sealed class FakeStreamingAsrSession(string finalText) : IStreamingAsrSession
{
    private readonly System.Threading.Channels.Channel<AudioTranscriptUpdate> _updates =
        System.Threading.Channels.Channel.CreateUnbounded<AudioTranscriptUpdate>();
    private int _revision;

    public IAsyncEnumerable<AudioTranscriptUpdate> Updates => _updates.Reader.ReadAllAsync();

    public int PushedBytes { get; private set; }

    public int CompleteCount { get; private set; }

    public int DisposeCount { get; private set; }

    public ValueTask PushAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        PushedBytes += pcm16Le.Length;
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        CompleteCount++;
        _updates.Writer.TryWrite(new AudioTranscriptUpdate(finalText, true, ++_revision));
        _updates.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        _updates.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 可控的流式合成：默认回一段 PCM16；可设成抛错/卡住（验证取消不污染能力缓存、首包未到不切 Speaking）
/// </summary>
internal sealed class FakeStreamingAudioSynthesizer : IStreamingAudioSynthesizer
{
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int CallCount { get; private set; }

    public List<AudioSynthesisRequest> Requests { get; } = [];

    public int Channels { get; set; } = 1;

    /// <summary>为 true 时 SynthesizeStreamingAsync 卡住，直到取消（模拟抢话/打断取消）</summary>
    public bool Hold { get; set; }

    /// <summary>为 true 时首包读出后卡住，直到 <see cref="ReleaseFirstChunk"/>（模拟单句还未读完）</summary>
    public bool HoldAfterFirstChunk { get; set; }

    public Exception? Error { get; set; }

    public void ReleaseFirstChunk() => _gate.TrySetResult();

    public async Task<AudioSynthesisResult> SynthesizeStreamingAsync(
        AudioSynthesisRequest request, CancellationToken cancellationToken)
    {
        CallCount++;
        Requests.Add(request);
        if (Hold) await _gate.Task.WaitAsync(cancellationToken);
        if (Error != null) throw Error;
        byte[] pcm = new byte[640 * Channels];
        Stream stream = HoldAfterFirstChunk ? new GateAfterFirstReadStream(pcm, _gate.Task) : new MemoryStream(pcm);
        // 假模型不会原生变速：语速留作残差交播放端补（PlaybackSpeed 契约）
        return await Task.FromResult(new AudioSynthesisResult(stream, EAudioFormat.Pcm16, 16000,
            PlaybackSpeed: request.Speed ?? 1f, Channels: Channels));
    }

    // 第一次读出数据后，后续读取等闸门
    private sealed class GateAfterFirstReadStream(byte[] data, Task gate) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_position > 0) await gate.WaitAsync(cancellationToken);
            if (_position >= data.Length) return 0;
            int take = Math.Min(count, data.Length - _position);
            Array.Copy(data, _position, buffer, offset, take);
            _position += take;
            return take;
        }
    }
}

/// <summary>
/// 实时会话绑定替身：记录提交、可控制回复句段与打断
/// </summary>
internal sealed class FakeRealtimeBinding : UiharuMind.Features.Audio.IRealtimeVoiceBinding
{
    private readonly TaskCompletionSource _submitted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> SubmittedTexts { get; } = [];

    public bool IsApprovalPending { get; set; }

    public event Action? FirstTokenArrived;

    public SpeechStyle? ReplyStyle { get; set; }

    /// <summary>忙态插话唤醒词（默认 null：不启用唤醒词门控，走静音探针）</summary>
    public string? VoiceWakeWord { get; set; }

    /// <summary>宿主上下文是否允许进入实时（测禁用场景时置 false）</summary>
    public bool ContextAllowsStart { get; set; } = true;

    public string? ContextRejectReason { get; set; }

    public bool CanStartVoice(out string? reason)
    {
        reason = ContextAllowsStart ? null : ContextRejectReason;
        return ContextAllowsStart;
    }

    public int InterruptCount { get; private set; }

    /// <summary>为 true 时 InterruptTurnAsync 会卡住，直到 ReleaseInterrupt()（验证清理等待期间的 VAD 边界）</summary>
    public bool HoldInterrupt { get; set; }

    private readonly TaskCompletionSource _interruptGate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseInterrupt() => _interruptGate.TrySetResult();

    public IReadOnlyList<string> ReplyChunks { get; set; } = [];

    /// <summary>为 true 时 ReadSpokenChunksAsync 会卡住，直到 ReleaseReply()，用来把状态钉在 Thinking</summary>
    public bool HoldReply { get; set; }

    /// <summary>为 true 时读完第一句后卡住，直到 ReleaseChunks()（钉在 Speaking 且句段未读完）</summary>
    public bool HoldChunksAfterFirst { get; set; }

    private readonly TaskCompletionSource _replyGate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _chunkGate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseReply() => _replyGate.TrySetResult();

    public void ReleaseChunks() => _chunkGate.TrySetResult();

    public Task Submitted => _submitted.Task;

    /// <summary>为 true 时 SubmitAsync 挂起不返回，直到 ReleaseSubmit()（模拟整轮 Agent 还没跑完）</summary>
    public bool HoldSubmit { get; set; }

    private readonly TaskCompletionSource _submitGate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseSubmit() => _submitGate.TrySetResult();

    public async Task SubmitAsync(string text, CancellationToken cancellationToken)
    {
        lock (SubmittedTexts) SubmittedTexts.Add(text);
        _submitted.TrySetResult();
        if (HoldSubmit) await _submitGate.Task.WaitAsync(cancellationToken);
    }

    public async IAsyncEnumerable<string> ReadSpokenChunksAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (HoldReply) await _replyGate.Task.WaitAsync(cancellationToken);
        int index = 0;
        foreach (string chunk in ReplyChunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return chunk;
            if (HoldChunksAfterFirst && index == 0) await _chunkGate.Task.WaitAsync(cancellationToken);
            index++;
        }
        await Task.CompletedTask;
    }

    public async Task InterruptTurnAsync()
    {
        InterruptCount++;
        if (HoldInterrupt) await _interruptGate.Task;
    }
}

/// <summary>语义判停假件：固定返回一个结果并记录调用次数（验证并发/早停判定）</summary>
internal sealed class FakeSemanticTurnDetector(SemanticTurnResult result) : ISemanticTurnDetector
{
    private int _calls;

    public bool IsAvailable { get; set; } = true;

    public int Calls => Volatile.Read(ref _calls);

    public Task<SemanticTurnResult> DetectAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(result);
    }
}
