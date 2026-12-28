using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 话轮与判停：VAD 事件、判停计时与看门狗都只在泵线程（持 _turnGate）推进；
/// 判停到点只做同步切换 + 快照 PCM，final/回退/关 ASR/提交整条流水甩给后台任务。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private bool _inTurn; // 泵独占：当前有进行中的话轮
    private int _silenceBlocks; // 泵独占：判停已累计的静音块（20 ms/块）
    private bool _commitPending; // 泵独占：已过 VAD 静音边界，等客户端追加静音
    private int _speechBlocks; // 泵独占：当前话轮块数（硬超时用）
    private int _watchdogSilenceBlocks; // 泵独占：连续低于电平阈值的块数（VAD 不上报时兜底）
    // 话语组装（未闭合文本进 join 窗口）：泵独占
    private bool _joinWaiting; // 正在等用户续说/窗口到点
    private int _joinSilenceBlocks; // 窗口已等块数
    private int _joinWaitMs; // 本次续说等待窗（策略给出，已经 UtteranceJoinGapMs 夹紧）
    private string? _pendingText; // 已识别但未闭合的文本
    private long _pendingCommitWaitMs; // 该段判停已等静音
    private long _pendingAsrFinalMs; // 该段识别耗时
    private long _pendingAsrFallbackMs;
    private CancellationTokenSource? _semanticCts; // 泵独占：当前话轮的语义判停取消源

    // 后台读 VAD 事件流并转投 _vadQueue：事件处理留在泵线程，两侧不同时改话轮状态
    private async Task ConsumeVadAsync(CancellationToken cancellationToken)
    {
        if (_vad == null) return;
        try
        {
            await foreach (VadEvent ev in _vad.Events.WithCancellation(cancellationToken).ConfigureAwait(false))
                _vadQueue.Writer.TryWrite(ev);
            if (!cancellationToken.IsCancellationRequested)
                NotifyOnce(ref _vadLostNoted, Loc.Text(LangKey.RealtimeVoiceVadProcessLost));
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime VAD event failed: {e.Message}");
            NotifyOnce(ref _vadLostNoted, Loc.Text(LangKey.RealtimeVoiceVadProcessLost));
        }
    }

    // 泵线程（持 _turnGate）：按到达顺序处理队列里的 VAD 事件
    private void DrainVadEvents()
    {
        while (_vadQueue.Reader.TryRead(out VadEvent? ev))
        {
            if (ev == null) continue;
            _lastVadEventTick = Environment.TickCount64;
            if (ev.Kind == EVadEventKind.SpeechStarted) OnSpeechStarted();
            else OnSpeechEnded();
        }
    }

    private void OnSpeechStarted()
    {
        // 半双工门控：识别收尾、思考、播报、打断清理期间都不起新话轮
        if (_state is ERealtimeVoiceState.Transcribing or ERealtimeVoiceState.Thinking or
            ERealtimeVoiceState.Speaking or ERealtimeVoiceState.Interrupted)
        {
            ObserveSpeechWhileTurnBusy();
            if (TryStartDeferredBargeIn()) return;
            OnBargeInSpeechStarted();
            return;
        }
        if (_joinWaiting) ClearJoinWindow(); // 窗口内再开口：拼成同一话轮
        if (!_inTurn)
        {
            _inTurn = true;
            _turnBuffer.BeginTurn();
            _speechBlocks = 0;
            _watchdogSilenceBlocks = 0;
            _previewBlocks = 0;
            _previewCts ??= new CancellationTokenSource();
            // elapsed_ms 接近 0 就是开流瞬态起了一轮（真机上报过：没人说话就发了一句 Yeah. Yeah.）
            Log.Debug($"realtime vad_started elapsed_ms={Environment.TickCount64 - _sessionStartTick} {_vad?.DescribeState() ?? "n/a"}");
            StartLiveAsr(); // BeginTurn 后此刻的内容正好是本轮的 pre-roll
            _post(() => _onTranscript("")); // 新话轮先清掉上一句的「已发送：…」字幕
            SetState(ERealtimeVoiceState.Listening);
        }
        // 静音后回升：取消提交计时，继续同一话轮
        _commitPending = false;
        _silenceBlocks = 0;
        _watchdogSilenceBlocks = 0;
    }

    // 判停通过后又见起音（VAD 已确认 ≥ MinSpeechMs 的持续语音）：Thinking 期间即「首块音频入队前」，
    // 记一次过早提交并打出观察时刻（方案 7.6/13.2）；Speaking 期间属 M3 抢话的度量范围；
    // Transcribing/Interrupted 也被忙态吐掉，留一条 speech_while_busy 别让「被吞」无声无息
    private void ObserveSpeechWhileTurnBusy()
    {
        long sinceSubmitMs = Environment.TickCount64 - _turnStartTick;
        if (_state == ERealtimeVoiceState.Thinking)
        {
            _metrics.Note(m => m.PrematureCommit = true);
            Log.Debug($"realtime premature_commit state={_state} since_submit_ms={sinceSubmitMs}");
            return;
        }
        if (_state == ERealtimeVoiceState.Speaking)
            Log.Debug($"realtime speech_while_speaking state={_state} since_submit_ms={sinceSubmitMs}");
        else
            Log.Debug($"realtime speech_while_busy state={_state} since_submit_ms={sinceSubmitMs}");
    }

    private void OnSpeechEnded()
    {
        OnBargeInSpeechEnded();
        if (!_inTurn || _state != ERealtimeVoiceState.Listening) return;
        _commitPending = true;
        _silenceBlocks = 0;
    }

    // 泵线程（持 _turnGate）：按 20 ms 块推进判停（边界后追加静音 + 最长话轮 + 静音看门狗），不 await 任何网络
    private void TickTurnEnding(float level)
    {
        if (!_inTurn) return;
        _speechBlocks++;
        if (_speechBlocks * BlockMs >= _settings.VadMaxSpeechMs)
        {
            if (_joinWaiting) CommitJoinWindow(_silenceBlocks * (long)BlockMs);
            else BeginCommit(_silenceBlocks * (long)BlockMs, forceSubmit: true);
            return;
        }
        if (_joinWaiting)
        {
            // 组装窗口：等用户续说；到点仍无语音就提交已有文本（不走看门狗）
            _joinSilenceBlocks++;
            if (_joinSilenceBlocks * BlockMs >= _joinWaitMs)
                CommitJoinWindow(_pendingCommitWaitMs + _joinSilenceBlocks * (long)BlockMs);
            return;
        }
        if (_commitPending)
        {
            // VAD 发 SpeechEnded 前已等过 VadMinSilenceMs，这里只计边界之后的追加静音，
            // 不再重复加 VadMinSilenceMs（否则 Fast/Balanced 都是第一块就提交，三档失效）
            _silenceBlocks++;
            if (_silenceBlocks * BlockMs >= _settings.CommitAfterSilenceMs)
                BeginCommit(_silenceBlocks * (long)BlockMs);
            return;
        }
        // 静音看门狗：VAD 不出 SpeechEnded 时按连续低电平兜底判停，不必等最长话轮硬超时
        if (level >= _settings.VadWatchdogSilenceLevel)
        {
            _watchdogSilenceBlocks = 0;
            TickPreview();
            return;
        }
        _watchdogSilenceBlocks++;
        if (_watchdogSilenceBlocks * BlockMs < _settings.VadWatchdogSilenceMs)
        {
            TickPreview();
            return;
        }
        int silenceMs = _watchdogSilenceBlocks * BlockMs;
        Log.Debug($"realtime vad_watchdog commit silence_ms={silenceMs}");
        BeginCommit(silenceMs);
    }

    /// <summary>手动立刻提交</summary>
    public Task RequestCommitAsync()
    {
        lock (_turnGate)
        {
            if (_state != ERealtimeVoiceState.Listening || !_inTurn) return Task.CompletedTask;
            if (_joinWaiting) CommitJoinWindow(_pendingCommitWaitMs + _joinSilenceBlocks * (long)BlockMs);
            else BeginCommit(_silenceBlocks * (long)BlockMs, forceSubmit: true);
        }
        return Task.CompletedTask;
    }

    // 唯一提交入口（持 _turnGate）：只做同步状态切换与 PCM 快照，其余全交后台
    private void BeginCommit(long commitWaitMs, bool forceSubmit = false)
    {
        if (!_inTurn) return;
        int gen = Volatile.Read(ref _generation);
        bool stripWakeWord = _wakeWordStripPending;
        _wakeWordStripPending = false;
        _inTurn = false;
        _commitPending = false;
        _silenceBlocks = 0;
        _speechBlocks = 0;
        _watchdogSilenceBlocks = 0;
        _joinWaiting = false;
        _joinSilenceBlocks = 0;
        _joinWaitMs = 0;
        _pendingText = null;
        Task? preview = CancelPreview(); // 预览与最终识别串行，先把它撤掉
        // PcmTurnBuffer 不是线程安全的：整段回退用这里快照下来的 PCM，后台不再读它
        ReadOnlyMemory<byte> turnPcm = _turnBuffer.CurrentTurnPcm;
        _turnBuffer.EndTurn();
        // 语义判停与 ASR 并行跑，结果只用来复核是否要再多等一小段续说
        (Task<SemanticTurnResult> Task, CancellationTokenSource Cts)? semantic = StartSemanticProbe(turnPcm);
        // turn_ms / rms 是判「这条音频里到底有没有人声」的直接依据（几乎静音的段就是 ASR 幻觉的温床）
        Log.Debug($"realtime commit wait_ms={commitWaitMs} turn_ms={turnPcm.Length / Pcm16BytesPerMs} " +
                  $"rms={PcmCodec.RmsPcm16(turnPcm.Span):F0}");
        RealtimeLiveAsrTurn? asrTurn = _asrTurn;
        _asrTurn = null;
        SetState(ERealtimeVoiceState.Transcribing);
        _ = Task.Run(() => CompleteTurnAsync(gen, commitWaitMs, turnPcm, asrTurn, preview, forceSubmit, semantic,
            stripWakeWord));
    }

    // 后台：等预览退出 → 等 final（或整段回退）→ 文字判定（噪声/闭合/进 join 窗口）→ 提交或回听
    private async Task CompleteTurnAsync(int gen, long commitWaitMs, ReadOnlyMemory<byte> turnPcm,
        RealtimeLiveAsrTurn? asrTurn, Task? preview, bool forceSubmit,
        (Task<SemanticTurnResult> Task, CancellationTokenSource Cts)? semantic, bool stripWakeWord)
    {
        await AwaitPreviewAsync(preview).ConfigureAwait(false);
        string? text;
        long asrFallbackMs; // 整段回退耗时（-1 = 没走回退）；在 BeginTurn 之后才能写，否则被清掉
        long asrStart = Environment.TickCount64;
        try
        {
            (text, asrFallbackMs) = await ResolveFinalAsync(asrTurn, turnPcm, _sessionCts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (asrTurn != null) await asrTurn.DisposeAsync().ConfigureAwait(false);
        }
        long asrFinalMs = Environment.TickCount64 - asrStart;

        if (gen != Volatile.Read(ref _generation)) return;
        Log.Debug($"realtime asr_text chars={text?.Length ?? 0} text={text}");
        if (TryHandleDeferredFinalText(ref text)) return;
        if (stripWakeWord && !string.IsNullOrWhiteSpace(text))
        {
            // 唤醒词打断起头的新话轮：提交前去掉角色名，避免"小晴，帮我查…"整句连名一起发给模型
            text = SpeechOverlap.StripWakeWords(text, _wakeWords);
            if (string.IsNullOrWhiteSpace(text))
            {
                CancelSemantic(semantic);
                Log.Debug("realtime dropped wake_word_only");
                _metrics.BeginTurn(gen);
                _metrics.Note(m =>
                {
                    m.CommitWaitMs = commitWaitMs;
                    m.AsrFinalMs = asrFinalMs;
                    m.AsrFallbackMs = asrFallbackMs;
                });
                _metrics.LogTurn();
                SetState(ERealtimeVoiceState.Idle);
                return;
            }
            Log.Debug($"realtime wake_word_stripped chars={text.Length}");
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            CancelSemantic(semantic);
            _post(() => _onTranscript(Loc.Text(LangKey.RealtimeNotHeard)));
            // 空识别也是一轮：开一轮记下等待指标并打日志，否则这批数据被下一轮吞掉
            _metrics.BeginTurn(gen);
            _metrics.Note(m =>
            {
                m.CommitWaitMs = commitWaitMs;
                m.AsrFinalMs = asrFinalMs;
                m.AsrFallbackMs = asrFallbackMs;
            });
            _metrics.LogTurn();
            SetState(ERealtimeVoiceState.Idle);
            return;
        }
        if (UtteranceText.IsNoiseOrAck(text))
        {
            CancelSemantic(semantic);
            // 以文字为准：噪声/附和词不提交、不提示（空文本仍走上面的「没听清」）
            Log.Debug($"realtime dropped noise_or_ack chars={text.Length}");
            _metrics.BeginTurn(gen);
            _metrics.Note(m =>
            {
                m.CommitWaitMs = commitWaitMs;
                m.AsrFinalMs = asrFinalMs;
                m.AsrFallbackMs = asrFallbackMs;
            });
            _metrics.LogTurn();
            SetState(ERealtimeVoiceState.Idle);
            return;
        }
        SemanticTurnResult? semanticResult = await AwaitSemanticAsync(semantic).ConfigureAwait(false);
        TurnEndingDecision decision = TurnEndingPolicy.Decide(text, semanticResult, BuildTurnEndingOptions());
        int waitMs = _settings.UtteranceJoinGapMs > 0 ? Math.Min(decision.WaitMs, _settings.UtteranceJoinGapMs) : 0;
        bool needsJoin = !forceSubmit && waitMs > 0;
        Log.Debug($"realtime turn_end gen={gen} action={(needsJoin ? "wait" : "submit")} reason={decision.Reason} " +
                  $"wait_ms={waitMs} semantic={DescribeSemantic(semanticResult)}");
        if (needsJoin)
        {
            EnterJoinWindow(gen, text, commitWaitMs, asrFinalMs, asrFallbackMs, turnPcm, waitMs, decision.Reason);
            return;
        }
        await SubmitRecognizedTextAsync(gen, text, commitWaitMs, asrFinalMs, asrFallbackMs).ConfigureAwait(false);
    }

    // 未闭合文本进 join 窗口（后台任务调用，状态切换与缓冲操作持 _turnGate）
    private void EnterJoinWindow(int gen, string text, long commitWaitMs, long asrFinalMs, long asrFallbackMs,
        ReadOnlyMemory<byte> turnPcm, int waitMs, ETurnEndReason reason)
    {
        lock (_turnGate)
        {
            if (gen != Volatile.Read(ref _generation)) return;
            if (_state is ERealtimeVoiceState.Interrupted or ERealtimeVoiceState.Idle) return;
            _inTurn = true;
            _turnBuffer.Reset(turnPcm.ToArray()); // 保留上一段 PCM，新语音继续在其后累积
            _commitPending = false;
            _silenceBlocks = 0;
            _speechBlocks = (int)(turnPcm.Length / Pcm16BytesPerMs / BlockMs); // 合并后仍受 30 s 硬上限约束
            _watchdogSilenceBlocks = 0;
            _previewBlocks = 0;
            _previewCts ??= new CancellationTokenSource();
            _joinWaiting = true;
            _joinSilenceBlocks = 0;
            _joinWaitMs = waitMs;
            _pendingText = text;
            _pendingCommitWaitMs = commitWaitMs;
            _pendingAsrFinalMs = asrFinalMs;
            _pendingAsrFallbackMs = asrFallbackMs;
            StartLiveAsr();
            _post(() => _onTranscript("")); // join 窗口新一段先清掉上一句字幕
            SetState(ERealtimeVoiceState.Listening);
        }
        Log.Debug($"realtime join_window open gap_ms={waitMs} reason={reason} chars={text.Length} text={text}");
    }

    // 持 _turnGate：窗口内再开口，清掉等待状态（缓冲里的旧 PCM 保留，继续拼）
    private void ClearJoinWindow()
    {
        if (!_joinWaiting) return;
        _joinWaiting = false;
        _joinSilenceBlocks = 0;
        _pendingText = null;
        Log.Debug("realtime join_window merged");
    }

    // 持 _turnGate：join 窗口到点/手动提交，把已有文本交后台提交，不再重识别
    private void CommitJoinWindow(long commitWaitMs)
    {
        if (!_joinWaiting) return;
        int gen = Volatile.Read(ref _generation);
        string text = _pendingText ?? "";
        long asrFinalMs = _pendingAsrFinalMs;
        long asrFallbackMs = _pendingAsrFallbackMs;
        _joinWaiting = false;
        _joinSilenceBlocks = 0;
        _joinWaitMs = 0;
        _pendingText = null;
        _inTurn = false;
        _commitPending = false;
        _silenceBlocks = 0;
        _speechBlocks = 0;
        _watchdogSilenceBlocks = 0;
        CancelPreview();
        _turnBuffer.EndTurn();
        _turnBuffer.Reset();
        RealtimeLiveAsrTurn? asrTurn = _asrTurn;
        _asrTurn = null;
        asrTurn?.Abort();
        if (string.IsNullOrWhiteSpace(text))
        {
            SetState(ERealtimeVoiceState.Idle);
            return;
        }
        Log.Debug($"realtime join_window timeout commit_wait_ms={commitWaitMs} chars={text.Length} text={text}");
        SetState(ERealtimeVoiceState.Transcribing);
        _ = Task.Run(() => SubmitRecognizedTextAsync(gen, text, commitWaitMs, asrFinalMs, asrFallbackMs));
    }

    // 后台：把已确定的提交文本送进会话（唯一提交点），起读句与 Agent 并发跑
    private async Task SubmitRecognizedTextAsync(int gen, string text, long commitWaitMs, long asrFinalMs,
        long asrFallbackMs)
    {
        if (gen != Volatile.Read(ref _generation)) return;
        bool deferred;
        lock (_turnGate) deferred = _deferredTurn;
        if (deferred)
        {
            // 延迟打断：整句识别有效才真正停掉暂停的朗读、取消仍在跑的 Agent 轮并等它收尾
            int newGen = await InterruptForCleanupAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _generation) != newGen || _sessionCts.IsCancellationRequested) return;
            lock (_turnGate)
            {
                ResetSpeakPauseLocked();
                ClearDeferredStateLocked();
            }
            Log.Debug($"realtime deferred_bargein_submit interrupt_gen={newGen}");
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
            m.AsrFallbackMs = asrFallbackMs;
        });
        _ttsFirstPacketNoted = false;
        _turnStartTick = Environment.TickCount64;
        ResetReferenceText();
        Volatile.Write(ref _replyChunksDone, false);
        CancellationToken turnToken = StartTurnCancellation();
        SetState(ERealtimeVoiceState.Thinking);
        _post(() => _onTranscript(Loc.Text(LangKey.RealtimeSent, text)));
        try
        {
            // 先取读句枚举（这一刻给现有气泡记账：它们算旧消息），再发起提交；
            // SubmitAsync 只发起不等整轮，读句与 Agent 轮并发跑
            IAsyncEnumerable<string> chunks = _binding.ReadSpokenChunksAsync(turnToken);
            _ = Task.Run(() => SpeakAsync(speakGen, chunks, turnToken));
            await _binding.SubmitAsync(text, turnToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (speakGen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime submit failed: {e.Message}");
            if (speakGen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
        }
    }

    // 换一轮读句/播报的取消源：上一轮若还在读句/播放，先撤掉
    private CancellationToken StartTurnCancellation()
    {
        lock (_turnGate)
        {
            _turnCts?.Cancel();
            _turnCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            return _turnCts.Token;
        }
    }

    // 取消当前轮的读句/播报/合成（打断、退出时用）
    private void CancelTurn()
    {
        lock (_turnGate) _turnCts?.Cancel();
    }

    // 清话轮与判停状态、撤掉未收尾的 live 识别与预览（持 _turnGate）
    private void ResetTurnState(bool resetReferenceText = true, bool releaseSpeakPause = true)
    {
        _inTurn = false;
        _commitPending = false;
        _silenceBlocks = 0;
        _speechBlocks = 0;
        _watchdogSilenceBlocks = 0;
        _joinWaiting = false;
        _joinSilenceBlocks = 0;
        _joinWaitMs = 0;
        _pendingText = null;
        CancelPreview();
        CancelSemanticLocked();
        _turnBuffer.Reset();
        ResetBargeInState();
        if (releaseSpeakPause) ResetSpeakPauseLocked();
        if (resetReferenceText) ResetReferenceText();
        RealtimeLiveAsrTurn? asrTurn = _asrTurn;
        _asrTurn = null;
        asrTurn?.Abort();
    }

    // 持 _turnGate：撤掉在途语义判停（取消源由检测任务收尾后释放）
    private void CancelSemanticLocked()
    {
        CancellationTokenSource? cts = _semanticCts;
        _semanticCts = null;
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    // 持 _turnGate：启动一次语义判停（与 ASR 并行）；关闭或检测器不可用返回 null
    private (Task<SemanticTurnResult> Task, CancellationTokenSource Cts)? StartSemanticProbe(ReadOnlyMemory<byte> pcm)
    {
        if (!_settings.SemanticTurnEnabled || _semantic is not { IsAvailable: true } detector) return null;
        CancelSemanticLocked();
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        cts.CancelAfter(Math.Max(1, _settings.SemanticTurnTimeoutMs));
        _semanticCts = cts;
        return (Task.Run(() => detector.DetectAsync(pcm, cts.Token)), cts);
    }

    // 后台：只等有限追加时间（语义检测已与 ASR 并行跑），超时撤掉检测、按 Unknown 回到文本规则
    private async Task<SemanticTurnResult?> AwaitSemanticAsync(
        (Task<SemanticTurnResult> Task, CancellationTokenSource Cts)? probe)
    {
        if (probe is not { } p) return null;
        try
        {
            return await p.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, _settings.SemanticTurnGraceMs)),
                _sessionCts.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            CancelSemantic(probe);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime semantic turn detect failed: {e.Message}");
            return null;
        }
        finally
        {
            // 检测进程真正收尾后才释放取消源，避免与检测器内的令牌使用竞争
            _ = p.Task.ContinueWith(_ => p.Cts.Dispose(), TaskScheduler.Default);
        }
    }

    // 空识别/噪声等不走向量判定的分支：撤掉在途检测并安排释放取消源
    private static void CancelSemantic((Task<SemanticTurnResult> Task, CancellationTokenSource Cts)? probe)
    {
        if (probe is not { } p) return;
        try { p.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
        _ = p.Task.ContinueWith(_ => p.Cts.Dispose(), TaskScheduler.Default);
    }

    private TurnEndingOptions BuildTurnEndingOptions() => new()
    {
        ShortConfirmMs = _settings.TurnEndingShortConfirmMs,
        StrongContinuationWaitMs = _settings.TurnEndingContinuationWaitMs,
        SemanticIncompleteWaitMs = _settings.TurnEndingSemanticIncompleteWaitMs,
        SemanticThreshold = _settings.SemanticTurnThreshold
    };

    private static string DescribeSemantic(SemanticTurnResult? result) =>
        result is { Complete: bool complete } r
            ? $"{(complete ? "complete" : "incomplete")}:{r.Probability.ToString("0.00", CultureInfo.InvariantCulture)}"
            : "off";
}
