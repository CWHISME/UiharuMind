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
/// Listen/Speak/Interrupt/Transcript 按概念拆到同名 partial 文件；VAD/ASR/TTS 任一实现缺失时按回退链降级。
/// </summary>
internal sealed partial class RealtimeVoiceSession : IAsyncDisposable
{
    private readonly IAudioCapture _capture;
    private readonly IStreamingAudioPlayer _player;
    private readonly AudioRouter _router;
    private readonly Func<IVadDetector> _vadFactory;
    private readonly Func<IStreamingTranscriber?> _transcriberFactory;
    private readonly Func<IStreamingAudioSynthesizer?> _synthesizerFactory;
    private readonly RealtimeVoiceSettingConfig _settings;
    private readonly RealtimeVoiceMetrics _metrics;
    private readonly IRealtimeVoiceBinding _binding;
    private readonly Action<Action> _post;
    private readonly Action<ERealtimeVoiceState> _onState;
    private readonly Action<double> _onLevel;
    private readonly Action<string> _onTranscript;

    private readonly Channel<float[]> _pcmQueue = Channel.CreateBounded<float[]>(
        new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly PcmTurnBuffer _turnBuffer;
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private int _generation; // 提交/打断/退出时自增，任何在途回调回来先比对
    private CancellationTokenSource? _turnCts;
    private ERealtimeVoiceState _state = ERealtimeVoiceState.Idle;
    private IAudioOutput? _output;
    private IVadSession? _vad;
    private Task? _pumpTask; // 后台消费任务（PCM + VAD），Stop/Dispose 时收齐
    private bool _disposed;
    private bool _captureOverflowLogged;

    /// <summary>首次降级时的轻提示（VAD/ASR/TTS 回退），只告知不改变状态</summary>
    public event Action<string>? Notice;

    private void NotifyOnce(ref bool flag, string message)
    {
        if (flag) return;
        flag = true;
        _post(() => Notice?.Invoke(message));
    }

    private bool _vadFallbackNoted;
    private bool _asrFallbackNoted;
    private bool _ttsFallbackNoted;

    /// <summary></summary>
    public RealtimeVoiceSession(
        IAudioCapture capture, IStreamingAudioPlayer player, AudioRouter router,
        Func<IVadDetector> vadFactory, Func<IStreamingTranscriber?> transcriberFactory,
        Func<IStreamingAudioSynthesizer?> synthesizerFactory, RealtimeVoiceSettingConfig settings,
        IRealtimeVoiceBinding binding, Action<Action> post,
        Action<ERealtimeVoiceState> onState, Action<double> onLevel, Action<string> onTranscript)
    {
        _capture = capture;
        _player = player;
        _router = router;
        _vadFactory = vadFactory;
        _transcriberFactory = transcriberFactory;
        _synthesizerFactory = synthesizerFactory;
        _settings = settings;
        _metrics = new RealtimeVoiceMetrics();
        _binding = binding;
        _post = post;
        _onState = onState;
        _onLevel = onLevel;
        _onTranscript = onTranscript;
        _turnBuffer = new PcmTurnBuffer(preRollMs: settings.PreRollMs, maxUtteranceMs: settings.VadMaxSpeechMs);
    }

    /// <summary>启动会话：开设备、开 VAD、开始消费 PCM</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _output = await _player.OpenAsync(cancellationToken).ConfigureAwait(false);
        IVadDetector detector = _vadFactory();
        if (detector is EnergyVadDetector)
            NotifyOnce(ref _vadFallbackNoted, Loc.Text(LangKey.RealtimeVoiceVadFallback));
        _vad = await detector.OpenAsync(new VadOptions(
            Threshold: _settings.VadThreshold, SmoothWindowMs: _settings.VadSmoothWindowMs,
            MinSpeechMs: _settings.VadMinSpeechMs, MinSilenceMs: _settings.VadMinSilenceMs,
            MaxSpeechMs: _settings.VadMaxSpeechMs, PreRollMs: _settings.PreRollMs), cancellationToken).ConfigureAwait(false);
        _binding.FirstTokenArrived += OnFirstTokenArrived;
        _capture.SamplesAvailable += OnSamples;
        _capture.Start();
        Task pcm = Task.Run(() => ConsumePcmAsync(_sessionCts.Token));
        Task vad = Task.Run(() => ConsumeVadAsync(_sessionCts.Token));
        _pumpTask = Task.WhenAll(pcm, vad);
        SetState(ERealtimeVoiceState.Idle);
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
            _turnCts?.Cancel();
            _capture.SamplesAvailable -= OnSamples;
            _binding.FirstTokenArrived -= OnFirstTokenArrived;
            _capture.Stop();
            // 先收齐后台消费任务，再释放 CTS/设备，避免它们访问已释放的资源
            if (_pumpTask != null)
            {
                try { await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (TimeoutException) { Log.Warning("Realtime pumps did not stop in time."); }
                catch (OperationCanceledException) { }
            }
            if (_output != null) await _output.DisposeAsync().ConfigureAwait(false);
            if (_vad != null)
            {
                long overflow = _vad.OverflowFrames;
                if (overflow > 0) Log.Warning($"Realtime VAD overflow: dropped {overflow} frames (vad_overflow).");
                await _vad.DisposeAsync().ConfigureAwait(false);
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
        _turnCts?.Dispose();
        _lifecycle.Dispose();
    }

    // 助手首 token 到达：ttft = 提交 → LLM 首 token（与 TTS 首包分开，能分辨 LLM 慢还是 TTS 慢）
    private void OnFirstTokenArrived()
    {
        _metrics.Note(m => m.TtftMs = Environment.TickCount64 - _turnStartTick);
    }

    // 音频线程：只拷贝入队，丢弃溢出块
    private void OnSamples(ReadOnlySpan<float> samples)
    {
        if (!_pcmQueue.Writer.TryWrite(samples.ToArray()) && !_captureOverflowLogged)
        {
            _captureOverflowLogged = true;
            Log.Warning("Realtime voice capture overflow; dropping audio frames.");
        }
    }

    // 单消费者：转 PCM16、算电平、写 VAD、喂话轮缓冲与 ASR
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
                    _turnBuffer.Append(pcm16);
                    if (_vad != null) await _vad.PushAsync(pcm16, cancellationToken).ConfigureAwait(false);
                    if (_inTurn) await EnsureAsrSessionAsync(cancellationToken).ConfigureAwait(false);
                    await PushAsrAsync(pcm16, cancellationToken).ConfigureAwait(false);
                    await TickTurnEndingAsync(cancellationToken).ConfigureAwait(false);

                    long now = Environment.TickCount64;
                    if (now - lastLevelPost > 50)
                    {
                        lastLevelPost = now;
                        double level = Math.Min(1, PcmCodec.Rms(pcmBuffer) * 4);
                        _post(() => _onLevel(level));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime PCM consume failed: {e.Message}");
        }
    }

    private void SetState(ERealtimeVoiceState state)
    {
        _state = state;
        _post(() => _onState(state));
    }
}
