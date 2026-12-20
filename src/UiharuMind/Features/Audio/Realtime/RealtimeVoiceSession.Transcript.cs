using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

internal sealed partial class RealtimeVoiceSession
{
    private IStreamingAsrSession? _asrSession;
    private IAsyncEnumerator<AudioTranscriptUpdate>? _asrUpdates;
    private Task? _asrFinalTask;
    private bool _inTurn; // 当前是否有进行中的话轮
    private int _silenceBlocks; // CommitPending 累计的静音块（20 ms/块）
    private bool _commitPending; // 已过 VAD 静音边界，等客户端追加静音
    private int _speechBlocks; // 当前话轮的语音块数（硬超时用）
    private string _lastPartial = "";

    // 消费 VAD 事件：SpeechStarted/SpeechEnded 驱动判停
    private async Task ConsumeVadAsync(CancellationToken cancellationToken)
    {
        if (_vad == null) return;
        try
        {
            await foreach (VadEvent ev in _vad.Events.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (ev.Kind == EVadEventKind.SpeechStarted) OnSpeechStarted();
                else OnSpeechEnded();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime VAD event failed: {e.Message}");
        }
    }

    private void OnSpeechStarted()
    {
        // 半双工门控：识别收尾、思考、播报、打断清理期间都不起新话轮
        if (_state is ERealtimeVoiceState.Transcribing or ERealtimeVoiceState.Thinking or
            ERealtimeVoiceState.Speaking or ERealtimeVoiceState.Interrupted)
        {
            // 思考/播报期用户开口记为过早提交候选，供 M2 调参（本轮不提交）
            if (_state is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)
            {
                _metrics.Note(m => m.PrematureCommit = true);
                Log.Debug($"realtime premature commit observed in {_state}");
            }
            return;
        }
        if (!_inTurn)
        {
            _inTurn = true;
            _turnBuffer.BeginTurn();
            _speechBlocks = 0;
            _lastPartial = "";
            SetState(ERealtimeVoiceState.Listening);
        }
        // 静音后回升：取消提交计时，继续同一话轮
        _commitPending = false;
        _silenceBlocks = 0;
    }

    private void OnSpeechEnded()
    {
        if (!_inTurn || _state != ERealtimeVoiceState.Listening) return;
        _commitPending = true;
        _silenceBlocks = 0;
    }

    // 由消费循环在每块后推进：判停计时与硬超时（按 20 ms 块计数，不用墙钟 Task.Delay）
    private async Task TickTurnEndingAsync(CancellationToken cancellationToken)
    {
        if (!_inTurn) return;
        _speechBlocks++;
        if (_speechBlocks * 20 >= _settings.VadMaxSpeechMs)
        {
            await CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!_commitPending) return;
        // VAD 发 SpeechEnded 前已等过 VadMinSilenceMs，这里只计边界之后的追加静音，
        // 不再重复加 VadMinSilenceMs（否则 Fast/Balanced 都是第一块就提交，三档失效）
        _silenceBlocks++;
        if (_silenceBlocks * 20 >= _settings.CommitAfterSilenceMs)
            await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>手动立刻提交</summary>
    public async Task RequestCommitAsync()
    {
        if (_state != ERealtimeVoiceState.Listening || !_inTurn) return;
        try { await CommitAsync(_sessionCts.Token).ConfigureAwait(false); }
        catch (Exception e) { Log.Warning($"Realtime commit failed: {e.Message}"); }
    }

    // ASR 会话：SpeechStarted 时打开，提交时 CompleteAsync 拿 final
    private async Task PushAsrAsync(byte[] pcm16, CancellationToken cancellationToken)
    {
        if (_asrSession == null) return;
        try { await _asrSession.PushAsync(pcm16, cancellationToken).ConfigureAwait(false); }
        catch (Exception) { /* live 失败由提交时回退整段 */ }
    }

    private async Task EnsureAsrSessionAsync(CancellationToken cancellationToken)
    {
        if (_asrSession != null || _settings.AsrMode == ERealtimeAsrMode.Segment) return;
        IStreamingTranscriber? transcriber = _transcriberFactory();
        if (transcriber == null) return;
        try
        {
            _asrSession = await transcriber.OpenAsync(
                new StreamingAsrOptions(SampleRateHz: 16000, Channels: 1), cancellationToken).ConfigureAwait(false);
            _asrUpdates = _asrSession.Updates.GetAsyncEnumerator(cancellationToken);
            _asrFinalTask = Task.Run(() => PumpAsrUpdatesAsync(_sessionCts.Token));
            // 补发 pre-roll
            ReadOnlyMemory<byte> preroll = _turnBuffer.CurrentTurnPcm;
            if (!preroll.IsEmpty) await _asrSession.PushAsync(preroll, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _asrSession = null; // 走整段回退
            _asrUpdates = null;
        }
    }

    private async Task PumpAsrUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (_asrUpdates != null && await _asrUpdates.MoveNextAsync().ConfigureAwait(false))
            {
                AudioTranscriptUpdate update = _asrUpdates.Current;
                int gen = Volatile.Read(ref _generation);
                if (gen != _generation) break;
                if (update.IsFinal)
                {
                    _finalText = update.Text;
                    break;
                }
                if (!string.IsNullOrEmpty(update.Text))
                {
                    _lastPartial = update.Text;
                    _post(() => _onTranscript(_lastPartial));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime ASR pump failed: {e.Message}");
        }
    }

    private string? _finalText;

    // 唯一提交点：关 ASR 请求拿 final（或整段回退），非空才提交
    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        int gen = Volatile.Read(ref _generation);
        if (_state != ERealtimeVoiceState.Listening || !_inTurn) return;

        _inTurn = false;
        _commitPending = false;
        SetState(ERealtimeVoiceState.Transcribing);
        _finalText = null;

        // 指标：VAD 静音边界后到真正提交的等待（边界后累计的静音块 × 20 ms）
        long commitWaitMs = _silenceBlocks * 20L;
        long asrStart = Environment.TickCount64;
        string? text = await ResolveFinalAsync(gen, cancellationToken).ConfigureAwait(false);
        long asrFinalMs = Environment.TickCount64 - asrStart;
        await CloseAsrAsync().ConfigureAwait(false);
        _turnBuffer.EndTurn();

        if (gen != Volatile.Read(ref _generation)) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            _post(() => _onTranscript(Loc.Text(LangKey.RealtimeNotHeard)));
            _turnBuffer.Reset();
            // 空识别也是一轮：开一轮记下等待指标并打日志，否则这批数据被下一轮吞掉
            _metrics.BeginTurn(gen);
            _metrics.Note(m => { m.CommitWaitMs = commitWaitMs; m.AsrFinalMs = asrFinalMs; });
            _metrics.LogTurn();
            SetState(ERealtimeVoiceState.Idle);
            return;
        }

        // ADR 0117：提交也自增 generation——让上一轮在途的 ASR/TTS/读句回调过期，
        // 防止两轮回复串音。本轮用新 gen 跑读句，旧轮会因 gen 不等而退出。
        int speakGen = Interlocked.Increment(ref _generation);
        // BeginTurn 会重置本轮指标，必须在下面 Note 之前；顺序颠倒会清空刚记的分项
        _metrics.BeginTurn(speakGen);
        _metrics.Note(m =>
        {
            m.CommitWaitMs = commitWaitMs;
            m.AsrFinalMs = asrFinalMs;
        });
        _ttsFirstPacketNoted = false;
        _turnStartTick = Environment.TickCount64;
        _turnCts?.Cancel(); // 上一轮若还在读句/播放，先撤掉
        _turnCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        SetState(ERealtimeVoiceState.Thinking);
        _post(() => _onTranscript(Loc.Text(LangKey.RealtimeSent, text!)));
        try
        {
            await _binding.SubmitAsync(text!, _turnCts.Token).ConfigureAwait(false);
            _ = Task.Run(() => SpeakAsync(speakGen, _turnCts!.Token));
        }
        catch (OperationCanceledException) { SetState(ERealtimeVoiceState.Idle); }
        catch (Exception e)
        {
            Log.Warning($"Realtime submit failed: {e.Message}");
            SetState(ERealtimeVoiceState.Idle);
        }
    }

    // live 优先拿 final；失败/超时/空走整段回退
    private async Task<string?> ResolveFinalAsync(int gen, CancellationToken cancellationToken)
    {
        if (_asrSession != null && _settings.AsrMode != ERealtimeAsrMode.Segment)
        {
            try
            {
                await _asrSession.CompleteAsync(cancellationToken).ConfigureAwait(false);
                if (_asrFinalTask != null)
                    await _asrFinalTask.WaitAsync(TimeSpan.FromMilliseconds(_settings.FinalTimeoutMs), cancellationToken)
                        .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(_finalText)) return _finalText;
            }
            catch (Exception) { /* 回退整段 */ }
        }
        // 流式不可用/超时/空 → 整段回退，只提示一次
        NotifyOnce(ref _asrFallbackNoted, Loc.Text(LangKey.RealtimeVoiceAsrFallback));
        return await TranscribeSegmentAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> TranscribeSegmentAsync(CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> pcm = _turnBuffer.CurrentTurnPcm;
        if (pcm.IsEmpty) return null;
        try
        {
            using MemoryStream wav = new();
            // 用 provider 的整段能力：WavEncoder 在 Core
            byte[] wavBytes = WavEncoder.WrapPcm16(pcm.Span, 16000, 1);
            await wav.WriteAsync(wavBytes, cancellationToken).ConfigureAwait(false);
            wav.Position = 0;
            // 本地优先；本地缺 ASR 且允许远程回退时，用默认（可能是在线）provider
            IAudioProvider asr = _settings.ProviderScope == ERealtimeProviderScope.Local
                ? _router.Resolve(EAudioCapability.Asr, AudioCppProvider.LocalId)
                : _router.Resolve(EAudioCapability.Asr);
            AudioTranscriptionResult result = await asr.TranscribeAsync(
                new AudioTranscriptionRequest(wav, EAudioFormat.Wav), cancellationToken).ConfigureAwait(false);
            // 可选：整段回退先把识别文本推到字幕（只提示，不额外提交）
            if (_settings.PreviewTranscribeEnabled && !string.IsNullOrWhiteSpace(result.Text))
                _post(() => _onTranscript(result.Text));
            return string.IsNullOrWhiteSpace(result.Text) ? null : result.Text;
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime segment ASR failed: {e.Message}");
            return null;
        }
    }

    private async Task CloseAsrAsync()
    {
        if (_asrUpdates != null)
        {
            await _asrUpdates.DisposeAsync().ConfigureAwait(false);
            _asrUpdates = null;
        }
        if (_asrSession != null)
        {
            await _asrSession.DisposeAsync().ConfigureAwait(false);
        }
        _asrSession = null;
        _asrUpdates = null;
        _asrFinalTask = null;
    }
}
