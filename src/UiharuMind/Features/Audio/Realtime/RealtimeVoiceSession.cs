using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 一次实时语音会话：状态机、generation 代际、话轮取消源、唯一提交点。
/// Listen/Speak/Interrupt/Transcript/Asr 按概念拆到同名 partial 文件；VAD/ASR/TTS 任一实现缺失时按回退链降级。
/// 线程模型：泵任务独占话轮状态（外部请求持同一把 <see cref="_turnGate"/>），
/// 泵里只做本地队列与按块计时，不做任何网络/Agent/TTS 等待——那些都在后台任务里。
/// </summary>
internal sealed partial class RealtimeVoiceSession : IAsyncDisposable
{
    private const int BlockMs = 20; // 泵的块时长（320 采样 @16 kHz）
    private const int VadDiagIntervalMs = 5000; // 无 VAD 事件时的诊断打点间隔

    private readonly IAudioCapture _capture;
    private readonly IStreamingAudioPlayer _player;
    private readonly IFullDuplexAudioFactory _fullDuplex;
    private readonly AudioRouter _router;
    private readonly Func<IVadDetector> _vadFactory;
    private readonly Func<IStreamingTranscriber?> _transcriberFactory;
    private readonly SpeechChunkStreamer _speechChunks; //句子 → 音频块的合成出口（流式优先、整段回退）
    private readonly RealtimeVoiceSettingConfig _settings;
    private readonly Func<float>? _speed; //全局朗读语速；角色没设语速时跟它（SpeechStyle.Speed 的契约）
    private readonly RealtimeVoiceMetrics _metrics;
    private readonly IRealtimeVoiceBinding _binding;
    private readonly Action<Action> _post;
    private readonly Action<ERealtimeVoiceState> _onState;
    private readonly Action<double> _onLevel;
    private readonly Action<string> _onTranscript;
    private readonly Func<ISemanticTurnDetector?>? _semanticFactory; //语义判停检测器工厂（无模型时返回 null）
    private ISemanticTurnDetector? _semantic; //会话启动时取的检测器

    private readonly Channel<float[]> _pcmQueue; // 采集线程写、泵读；满了丢弃，由丢弃回调记一次日志
    // VAD 事件由后台任务转投到这里，只在泵线程（持 _turnGate）消费：话轮状态单线程独占
    private readonly Channel<VadEvent> _vadQueue;
    private readonly Lock _turnGate = new();
    private readonly PcmTurnBuffer _turnBuffer;
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private int _generation; // 提交/打断/退出时自增，任何在途回调回来先比对
    private long _sessionStartTick; // 会话启动时刻（起音日志的 elapsed_ms 用）
    private long _lastVadEventTick; // 最近一次 VAD 事件时刻（泵独占）
    private long _lastVadDiagTick; // 最近一次 vad_state 诊断打点（泵独占）
    private CancellationTokenSource? _turnCts; // 持 _turnGate 访问
    private volatile ERealtimeVoiceState _state = ERealtimeVoiceState.Idle;
    private IAudioOutput? _output;
    private IFullDuplexAudio? _duplex; // 全双工 + AEC 路径；null 表示走分离的采集/播放（含回退）
    private bool _aecActive; // 全双工 + APM 是否真的起来了（打开成功）；回退时为 false
    private long _aecWarmupPlayedMs; // AEC 生效后累计已入队的播报音频时长（收敛预热用）
    private float _currentLevel; // 泵独占写入：最近一块采集电平（后台回声探针只读）
    private IVadSession? _vad;
    private Task? _pumpTask; // 后台消费任务（PCM + VAD），Stop/Dispose 时收齐
    private bool _disposed;

    private int _vadFallbackNoted;
    private int _asrFallbackNoted;
    private int _ttsFallbackNoted;
    private int _vadLostNoted;
    private int _captureOverflowNoted;
    private int _aecFallbackNoted;

    /// <summary>首次降级时的轻提示（VAD/ASR/TTS 回退、VAD 丢失、管道中断），只告知不改变状态</summary>
    public event Action<string>? Notice;

    /// <summary>音频管道异常退出：宿主应结束本次会话，别留下「假装在听」的状态</summary>
    public event Action? Failed;

    private void NotifyOnce(ref int flag, string message)
    {
        if (Interlocked.Exchange(ref flag, 1) != 0) return;
        _post(() => Notice?.Invoke(message));
    }

    /// <summary></summary>
    public RealtimeVoiceSession(
        IAudioCapture capture, IStreamingAudioPlayer player, IFullDuplexAudioFactory fullDuplex, AudioRouter router,
        Func<IVadDetector> vadFactory, Func<IStreamingTranscriber?> transcriberFactory,
        Func<IAudioProvider, IStreamingAudioSynthesizer?> synthesizerFactory, RealtimeVoiceSettingConfig settings,
        Func<float>? speed, IRealtimeVoiceBinding binding, Action<Action> post,
        Action<ERealtimeVoiceState> onState, Action<double> onLevel, Action<string> onTranscript,
        Func<ISemanticTurnDetector?>? semanticFactory = null)
    {
        _capture = capture;
        _player = player;
        _fullDuplex = fullDuplex;
        _router = router;
        _vadFactory = vadFactory;
        _transcriberFactory = transcriberFactory;
        _settings = settings;
        _speed = speed;
        _speechChunks = new SpeechChunkStreamer(new SpeechChunkOptions
        {
            StreamingEnabled = () => _settings.TtsStreamingEnabled,
            StreamingOf = synthesizerFactory,
            FirstPacketTimeoutMs = () => _settings.TtsFirstPacketTimeoutMs,
            IdleTimeoutMs = () => _settings.TtsIdleTimeoutMs,
            OnStreamFallback = () => NotifyOnce(ref _ttsFallbackNoted, Loc.Text(LangKey.RealtimeVoiceTtsFallback))
        });
        _metrics = new RealtimeVoiceMetrics();
        _binding = binding;
        _post = post;
        _onState = onState;
        _onLevel = onLevel;
        _onTranscript = onTranscript;
        _semanticFactory = semanticFactory;
        _turnBuffer = new PcmTurnBuffer(preRollMs: settings.PreRollMs, maxUtteranceMs: settings.VadMaxSpeechMs);
        _bargeBuffer = new PcmTurnBuffer(preRollMs: BargeInPreRollMs,
            maxUtteranceMs: BargeInPreRollMs + Math.Max(settings.BargeInCandidateMaxMs, 1000));
        _pcmQueue = Channel.CreateBounded<float[]>(
            new BoundedChannelOptions(256)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite
            },
            _ => OnCaptureOverflow());
        _vadQueue = Channel.CreateUnbounded<VadEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    }

    /// <summary>启动会话：开设备、开 VAD、开始消费 PCM</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionStartTick = Environment.TickCount64;
        _lastVadEventTick = _sessionStartTick;
        _lastVadDiagTick = _sessionStartTick;
        await OpenAudioAsync(cancellationToken).ConfigureAwait(false);
        IVadDetector detector = _vadFactory();
        if (detector is EnergyVadDetector)
            NotifyOnce(ref _vadFallbackNoted, Loc.Text(LangKey.RealtimeVoiceVadFallback));
        _vad = await detector.OpenAsync(new VadOptions(
            Threshold: _settings.VadThreshold, SmoothWindowMs: _settings.VadSmoothWindowMs,
            MinSpeechMs: _settings.VadMinSpeechMs, MinSilenceMs: _settings.VadMinSilenceMs,
            MaxSpeechMs: _settings.VadMaxSpeechMs, PreRollMs: _settings.PreRollMs), cancellationToken).ConfigureAwait(false);
        _binding.FirstTokenArrived += OnFirstTokenArrived;
        ResolveWakeWords();
        _semantic = _semanticFactory?.Invoke();
        if (_semantic is { IsAvailable: false })
            Log.Debug("realtime semantic_turn unavailable; falling back to text turn-ending policy");
        if (_duplex != null) _duplex.Start();
        else _capture.Start();
        Task pcm = Task.Run(() => ConsumePcmAsync(_sessionCts.Token));
        Task vad = Task.Run(() => ConsumeVadAsync(_sessionCts.Token));
        _pumpTask = Task.WhenAll(pcm, vad);
        SetState(ERealtimeVoiceState.Idle);
    }

    // 音频底层：优先全双工 + AEC；配置关掉、设备开不起来或 APM 不可用时回退到分离的采集/播放路径
    private async Task OpenAudioAsync(CancellationToken cancellationToken)
    {
        if (!_settings.AecEnabled)
        {
            Log.Warning("realtime aec_fallback reason=disabled");
            NotifyOnce(ref _aecFallbackNoted, Loc.Text(LangKey.RealtimeVoiceAecFallback));
        }
        else
        {
            try
            {
                IFullDuplexAudio duplex = await _fullDuplex
                    .OpenAsync(new FullDuplexAudioOptions(_settings.AecLatencyMs), cancellationToken)
                    .ConfigureAwait(false);
                _duplex = duplex;
                _aecActive = true;
                _output = duplex.Output;
                duplex.SamplesAvailable += OnSamples;
                Log.Debug($"realtime aec_ready latency_ms={_settings.AecLatencyMs}");
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                string reason = (e as FullDuplexAudioException)?.Reason ?? "open_failed";
                Log.Warning($"realtime aec_fallback reason={reason} error={e.Message}");
                NotifyOnce(ref _aecFallbackNoted, Loc.Text(LangKey.RealtimeVoiceAecFallback));
            }
        }

        _output = await _player.OpenAsync(cancellationToken).ConfigureAwait(false);
        _capture.SamplesAvailable += OnSamples;
    }

    /// <summary>停止会话：generation++、取消会话、释放设备与 VAD；不取消 Agent 轮</summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            Interlocked.Increment(ref _generation);
            _sessionCts.Cancel();
            CancelTurn();
            _binding.FirstTokenArrived -= OnFirstTokenArrived;
            if (_duplex != null)
            {
                _duplex.SamplesAvailable -= OnSamples;
                _duplex.Stop();
            }
            else
            {
                _capture.SamplesAvailable -= OnSamples;
                _capture.Stop();
            }
            // 先收齐后台消费任务，再释放 CTS/设备，避免它们访问已释放的资源
            if (_pumpTask != null)
            {
                try { await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (TimeoutException) { Log.Warning("Realtime pumps did not stop in time."); }
                catch (OperationCanceledException) { }
            }
            lock (_turnGate) ResetTurnState(); // 收尾时撤掉未结束的 live 识别
            if (_duplex != null) await _duplex.DisposeAsync().ConfigureAwait(false); // 一并释放其播放输出
            else if (_output != null) await _output.DisposeAsync().ConfigureAwait(false);
            if (_vad != null)
            {
                long overflow = _vad.OverflowFrames;
                if (overflow > 0) Log.Warning($"Realtime VAD overflow: dropped {overflow} frames (vad_overflow).");
                await _vad.DisposeAsync().ConfigureAwait(false);
            }
            if (_semantic is IDisposable semantic)
            {
                _semantic = null;
                try { semantic.Dispose(); }
                catch (Exception e) { Log.Warning($"Realtime semantic detector dispose failed: {e.Message}"); }
            }
            _metrics.LogTurn();
        }
        finally
        {
            _disposed = true;
            _lifecycle.Release();
        }
    }

    /// <summary>释放：确保后台任务已收齐后才释放 CTS（正常路径 StopAsync 已收齐）</summary>
    public async ValueTask DisposeAsync()
    {
        if (_pumpTask != null)
        {
            try { await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { /* 取消/超时：Stop 已尽力 */ }
        }
        _sessionCts.Dispose();
        lock (_turnGate)
        {
            _turnCts?.Dispose();
            _previewCts?.Dispose();
        }
        _lifecycle.Dispose();
    }

    // 助手首 token 到达：ttft = 提交 → LLM 首 token（与 TTS 首包分开，能分辨 LLM 慢还是 TTS 慢）
    private void OnFirstTokenArrived()
    {
        _metrics.Note(m => m.TtftMs = Environment.TickCount64 - _turnStartTick);
    }

    // 音频线程：只拷贝入队，溢出块由通道丢弃回调记一次
    private void OnSamples(ReadOnlySpan<float> samples) => _pcmQueue.Writer.TryWrite(samples.ToArray());

    private void OnCaptureOverflow()
    {
        if (Interlocked.Exchange(ref _captureOverflowNoted, 1) != 0) return;
        Log.Warning("Realtime voice capture overflow; dropping audio frames.");
    }

    // 单消费者（泵）：转 PCM16、算电平、写 VAD、喂话轮缓冲与 live ASR 通道，再按块推进判停。
    // 这里不 await 网络/Agent/TTS：ASR final、整段回退、提交与读句都在后台任务里跑。
    private async Task ConsumePcmAsync(CancellationToken cancellationToken)
    {
        float[] pcmBuffer = new float[320]; // 20 ms
        byte[] pcm16 = new byte[640];
        long lastLevelPost = 0;
        try
        {
            await foreach (float[] block in _pcmQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                int offset = 0;
                while (offset < block.Length)
                {
                    int count = Math.Min(pcmBuffer.Length, block.Length - offset);
                    Array.Clear(pcmBuffer);
                    block.AsSpan(offset, count).CopyTo(pcmBuffer);
                    offset += count;

                    PcmCodec.FloatToPcm16Le(pcmBuffer, pcm16);
                    float level = PcmCodec.Rms(pcmBuffer);
                    Volatile.Write(ref _currentLevel, level);

                    lock (_turnGate)
                    {
                        DrainVadEvents(); // 事件先落到泵线程再处理
                        _turnBuffer.Append(pcm16);
                        AppendBargeInAudio(pcm16);
                        FeedLiveAsr(pcm16);
                    }
                    if (_vad != null) await _vad.PushAsync(pcm16, cancellationToken).ConfigureAwait(false);
                    lock (_turnGate)
                    {
                        DrainVadEvents(); // 同一块内到达的事件（VAD 可能同步写出）也及时处理
                        TickTurnEnding(level);
                        TickBargeIn(level);
                        TickVadDiagnostics();
                    }

                    long now = Environment.TickCount64;
                    if (now - lastLevelPost > 50)
                    {
                        lastLevelPost = now;
                        double display = Math.Min(1, level * 4);
                        _post(() => _onLevel(display));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // 泵死了不能一声不响：报错、撤掉话轮、告知宿主结束会话（不留「假装在听」的僵尸态）
            Log.Error($"Realtime audio pipeline stopped: {e.Message}");
            _post(() => Notice?.Invoke(Loc.Text(LangKey.RealtimeVoicePipelineStopped, e.Message)));
            lock (_turnGate) ResetTurnState();
            SetState(ERealtimeVoiceState.Idle);
            _post(() => Failed?.Invoke());
        }
    }

    private void SetState(ERealtimeVoiceState state)
    {
        _state = state;
        _post(() => _onState(state));
    }

    // 一段时间没有 VAD 事件时定期打一条内部状态（排障：是卡在 _speaking 还是门限抬太高）；持 _turnGate
    private void TickVadDiagnostics()
    {
        long now = Environment.TickCount64;
        if (now - _lastVadEventTick < VadDiagIntervalMs) return;
        if (now - _lastVadDiagTick < VadDiagIntervalMs) return;
        _lastVadDiagTick = now;
        Log.Debug($"realtime vad_state state={_state} in_turn={_inTurn} {_vad?.DescribeState() ?? "n/a"}");
    }
}
