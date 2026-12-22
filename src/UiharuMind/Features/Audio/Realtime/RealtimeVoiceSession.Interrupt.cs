using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

internal sealed partial class RealtimeVoiceSession
{
    /// <summary>手动打断：按固定顺序清理——过期 → 静音 → 停合成 → 取消 Agent 轮 → 回听</summary>
    public async Task RequestInterruptAsync()
    {
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        int gen = Volatile.Read(ref _generation);
        try
        {
            Interlocked.Increment(ref _generation); // 1. 先让在途回调过期
            SetState(ERealtimeVoiceState.Interrupted); // 2. 瞬时态

            CancelTurn(); // 3. 停合成/播放/读句
            _output?.Clear();
            lock (_turnGate) ResetTurnState(); // 4. 清话轮与判停（泵独占状态，同一把锁）

            await _binding.InterruptTurnAsync().ConfigureAwait(false); // 5. 取消仍在跑的 Agent 轮
            await Task.Delay(_settings.ResumeListeningDelayMs).ConfigureAwait(false); // 6. 回听保护窗
            SetState(ERealtimeVoiceState.Idle); // 7. 按钮打断不携带候选段
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime interrupt failed: {e.Message}");
            if (gen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
        }
    }

    /// <summary>
    /// 立刻发送当前话轮：Listening（含 join 窗口）跳过闭合判定直接提交；
    /// Thinking/Speaking 按 8.3 清理链打断，有忙态候选就以它开新话轮并立即强制提交，没候选则纯打断；Idle 空操作。
    /// </summary>
    public async Task RequestForceSendAsync()
    {
        ERealtimeVoiceState state = _state;
        if (state == ERealtimeVoiceState.Idle) return;
        if (state == ERealtimeVoiceState.Listening)
        {
            lock (_turnGate)
            {
                if (_state != ERealtimeVoiceState.Listening) return;
                if (_joinWaiting)
                    CommitJoinWindow(_pendingCommitWaitMs + _joinSilenceBlocks * (long)BlockMs);
                else if (_inTurn)
                    BeginCommit(_silenceBlocks * (long)BlockMs, forceSubmit: true);
            }
            return;
        }
        if (state is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)
            await ForceSendFromBusyAsync().ConfigureAwait(false);
    }

    // 忙态强制发送：ButtonOnly 只做纯打断（半双工，不收候选不复核）；VoiceWithHeadphones 有候选则复核后提交
    private async Task ForceSendFromBusyAsync()
    {
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        if (_settings.BargeInMode != ERealtimeBargeInMode.VoiceWithHeadphones)
        {
            Log.Debug($"realtime force_send_interrupt_only state={_state}");
            int interruptGen = await InterruptForCleanupAsync().ConfigureAwait(false);
            if (Volatile.Read(ref _generation) != interruptGen || _sessionCts.IsCancellationRequested) return;
            await FinishPureInterruptAsync(interruptGen).ConfigureAwait(false);
            return;
        }
        byte[]? seed = null;
        bool endedByVad = false;
        string reference = "";
        lock (_turnGate)
        {
            if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
            if (_bargeCandidateActive || _bargeConfirmed)
            {
                ReadOnlyMemory<byte> pcm = _bargeBuffer.CurrentTurnPcm;
                if (!pcm.IsEmpty)
                {
                    seed = pcm.ToArray();
                    endedByVad = _bargeEndedByVad;
                    reference = CurrentReferenceText();
                }
                _bargeCandidateActive = false;
                _bargeConfirmed = false;
                _bargeCandidateId++;
                CancelBargeReviewLocked();
            }
        }
        Log.Debug($"realtime force_send_busy has_seed={seed != null} seed_ms={(seed?.Length ?? 0) / Pcm16BytesPerMs}");
        int newGen = await InterruptForCleanupAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _generation) != newGen || _sessionCts.IsCancellationRequested) return;
        if (seed != null)
        {
            string? heard = await ReviewButtonCandidateAsync(seed).ConfigureAwait(false);
            if (Volatile.Read(ref _generation) != newGen || _sessionCts.IsCancellationRequested) return;
            string reason = ClassifyBargeInText(heard, reference, out double overlap);
            if (reason.Length > 0)
            {
                Log.Debug($"realtime force_send_echo_dropped reason={reason} overlap={overlap:F2}");
                await FinishPureInterruptAsync(newGen).ConfigureAwait(false);
                return;
            }
            Log.Debug($"realtime force_send_commit seed_ms={seed.Length / Pcm16BytesPerMs}");
            lock (_turnGate)
            {
                endedByVad |= _bargeEndedByVad;
                ResetTurnState();
                StartBargeInTurn(seed, speechAlreadyEnded: endedByVad);
                BeginCommit(0, forceSubmit: true);
            }
            return;
        }
        await FinishPureInterruptAsync(newGen).ConfigureAwait(false);
    }

    // 8.3 清理链前半：过期 → Interrupted → 停合成/清播放 → 取消 Agent 轮
    private async Task<int> InterruptForCleanupAsync()
    {
        int newGen = Interlocked.Increment(ref _generation);
        SetState(ERealtimeVoiceState.Interrupted);
        CancelTurn();
        _output?.Clear();
        try
        {
            await _binding.InterruptTurnAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime force-send interrupt turn failed: {e.Message}");
        }
        return newGen;
    }

    // 纯打断收尾：清话轮 → 回听保护窗 → Idle
    private async Task FinishPureInterruptAsync(int gen)
    {
        lock (_turnGate) ResetTurnState();
        await Task.Delay(_settings.ResumeListeningDelayMs).ConfigureAwait(false);
        if (gen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
    }
}
