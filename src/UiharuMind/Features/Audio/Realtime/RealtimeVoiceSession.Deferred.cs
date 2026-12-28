using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 延迟打断（<see cref="ERealtimeBargeInTiming.AfterRecognition"/>）：思考/播报期间检测到起音只暂停朗读与后续合成，
/// 不取消 Agent 轮；起一个正常 Listening 话轮，整句识别确认有效后才取消旧轮并提交，
/// 误触（回声/噪声/附和/空识别）则从暂停点恢复播放与原状态。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private bool _speakPaused; // 持 _turnGate：旧轮朗读被暂停（延迟打断期间）
    private TaskCompletionSource? _speakResumeTcs; // 持 _turnGate：恢复朗读的闸门
    private long _speakPausedAtTick; // 持 _turnGate：暂停时刻（恢复时平移播报参考时间轴）
    private bool _deferredTurn; // 持 _turnGate：延迟打断起的 Listening 话轮进行中
    private bool _deferredOldTurnFinished; // 持 _turnGate：延迟听讲期间旧轮已自然播完
    private ERealtimeVoiceState _deferredPrevState; // 持 _turnGate：误触时要恢复的状态（Thinking/Speaking）
    private string _deferredReferenceText = ""; // 持 _turnGate：起音时快照的在播文本（回声判定参考）

    // 延迟打断是否启用：显式开了语音打断（耳机档）且时机选了「识别完成后」
    private bool DeferredBargeInEnabled =>
        _settings.BargeInTiming == ERealtimeBargeInTiming.AfterRecognition &&
        _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;

    // 自动触发是否放行：AEC 生效且播报期未过收敛预热时不自动触发（同立即打断的预热口径）
    private bool DeferredBargeInArmed =>
        DeferredBargeInEnabled &&
        (_state != ERealtimeVoiceState.Speaking || !_aecActive || AecWarmupDone || WakeWordBargeInActive);

    // 泵线程（持 _turnGate）：忙态起音转延迟打断——暂停朗读并起正常 Listening 话轮
    private bool TryStartDeferredBargeIn()
    {
        if (!DeferredBargeInArmed) return false;
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return false;
        if (_deferredTurn) return false;

        long now = Environment.TickCount64;
        string reference = CurrentReferenceText(now - 2000, now);
        ERealtimeVoiceState prev = _state;
        ResetTurnState(resetReferenceText: false); // 清旧判停/预览状态，保留播报参考句给回声判定
        _deferredTurn = true;
        _deferredOldTurnFinished = false;
        _deferredPrevState = prev;
        _deferredReferenceText = reference;
        PauseSpeakForDeferred();

        _turnBuffer.BeginTurn(); // pre-roll 作为新话轮开头
        _inTurn = true;
        _commitPending = false;
        _silenceBlocks = 0;
        _speechBlocks = 0;
        _watchdogSilenceBlocks = 0;
        _previewBlocks = 0;
        _previewCts ??= new CancellationTokenSource();
        StartLiveAsr();
        _post(() => _onTranscript("")); // 新话轮先清掉上一句字幕
        SetState(ERealtimeVoiceState.Listening);
        Log.Debug($"realtime deferred_bargein_start prev={prev} ref_chars={reference.Length}");
        return true;
    }

    // 持 _turnGate：冻结旧轮朗读与后续合成（不取消读句游标，也不取消 Agent 轮）
    private void PauseSpeakForDeferred()
    {
        _speakPaused = true;
        _speakResumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _speakPausedAtTick = Environment.TickCount64;
        try { _output?.Pause(); }
        catch (Exception e) { Log.Warning($"Realtime output pause failed: {e.Message}"); }
    }

    // 持 _turnGate：解除暂停闸门并放行合成（不碰输出设备）
    private void ResetSpeakPauseLocked()
    {
        _speakPaused = false;
        TaskCompletionSource? tcs = _speakResumeTcs;
        _speakResumeTcs = null;
        tcs?.TrySetResult();
    }

    // 持 _turnGate：误触恢复——播报参考时间轴先平移，再让输出从暂停位置继续，最后放行合成
    private void ResumeSpeakOutputLocked()
    {
        long pausedFor = _speakPausedAtTick > 0 ? Environment.TickCount64 - _speakPausedAtTick : 0;
        if (pausedFor > 0) ShiftSpokenLines(pausedFor);
        try { _output?.Resume(); }
        catch (Exception e) { Log.Warning($"Realtime output resume failed: {e.Message}"); }
        ResetSpeakPauseLocked();
    }

    // 持 _turnGate：清掉延迟打断相关状态（ResetTurnState 与提交收尾用）
    private void ClearDeferredStateLocked()
    {
        _deferredTurn = false;
        _deferredOldTurnFinished = false;
        _deferredReferenceText = "";
    }

    // 合成/读句的暂停闸门：暂停时等恢复；代际已变直接放行，由调用方按代际退出
    private async Task WaitWhileSpeakPausedAsync(int gen, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? wait;
            lock (_turnGate)
            {
                if (!_speakPaused || gen != Volatile.Read(ref _generation)) return;
                wait = _speakResumeTcs?.Task;
            }
            if (wait == null) return;
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // 后台（判停识别完成）：延迟打断时对整句识别结果做唤醒词/回声/噪声判定。
    // 返回 true = 已判为误触并恢复旧轮（或仅唤醒词已单独打断），调用方直接返回；false = 文本有效可继续提交
    private bool TryHandleDeferredFinalText(ref string? text)
    {
        bool deferred;
        string reference;
        lock (_turnGate)
        {
            deferred = _deferredTurn;
            reference = _deferredReferenceText;
        }
        if (!deferred) return false;

        string? candidate = text;
        bool wakeMatched = !string.IsNullOrWhiteSpace(candidate) && WakeWordBargeInActive &&
                           SpeechOverlap.ContainsWakeWord(candidate, _wakeWords);
        if (wakeMatched)
        {
            candidate = SpeechOverlap.StripWakeWords(candidate!, _wakeWords);
            if (string.IsNullOrWhiteSpace(candidate))
            {
                Log.Debug("realtime deferred_wake_word_only");
                _ = Task.Run(InterruptDeferredOnlyAsync);
                return true;
            }
            text = candidate;
            Log.Debug($"realtime deferred_wake_word_matched chars={candidate.Length}");
            return false;
        }

        string reason;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            reason = "empty";
        }
        else
        {
            reason = ClassifyBargeInText(candidate, reference, out double overlap, out double similarity,
                out double lcs, out bool leaky, wakeWordMatched: false, probeDecides: false);
            if (reason.Length > 0)
                Log.Debug($"realtime deferred_bargein_classify reason={reason} overlap={overlap:F2} " +
                          $"sim={similarity:F2} lcs={lcs:F2} leaky={leaky} heard={candidate}");
        }
        if (reason.Length == 0) return false;
        RejectDeferredTurn(reason);
        return true;
    }

    // 后台：延迟打断判为误触（回声/噪声/附和/空）→ 不取消旧轮，恢复朗读与原状态
    private void RejectDeferredTurn(string reason)
    {
        bool oldFinished;
        lock (_turnGate)
        {
            if (!_deferredTurn) return; // 已被手动打断/强发等路径收走
            _deferredTurn = false;
            oldFinished = _deferredOldTurnFinished;
            SetState(oldFinished ? ERealtimeVoiceState.Idle : _deferredPrevState); // 先切态再放行合成
            ResetTurnState(resetReferenceText: false, releaseSpeakPause: false);
            if (!oldFinished) ResumeSpeakOutputLocked();
            else ResetSpeakPauseLocked();
        }
        Log.Debug($"realtime deferred_bargein_ignored reason={reason} old_finished={oldFinished}");
        if (oldFinished)
        {
            try { _output?.Resume(); }
            catch (Exception e) { Log.Warning($"Realtime output resume failed: {e.Message}"); }
        }
        _post(() => _onTranscript(""));
    }

    // 后台：仅喊了唤醒词（无其他内容）——等同立即打断，取消旧轮并回 Idle，不提交消息
    private async Task InterruptDeferredOnlyAsync()
    {
        int newGen = await InterruptForCleanupAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _generation) != newGen || _sessionCts.IsCancellationRequested) return;
        await FinishPureInterruptAsync(newGen).ConfigureAwait(false);
    }
}
