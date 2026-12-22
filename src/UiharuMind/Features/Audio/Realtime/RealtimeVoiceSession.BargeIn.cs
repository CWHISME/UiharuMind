using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

/// <summary>
/// M3 语音抢话（仅 <see cref="ERealtimeBargeInMode.VoiceWithHeadphones"/>）：Thinking/Speaking 期间
/// 泵继续把帧喂给候选缓冲，VAD 起音持续到确认窗后送后台短识别复核（填充词/过短/回声重叠都放行），
/// 确认抢话后走 8.3 清理链并以候选 PCM 作为新话轮开头。泵线程只做本地计数与派发，ASR 与清理在后台任务。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private const int RefMaxSentences = 3; // 参考文本滚动环容量（句）
    private const int RefMaxChars = 400; // 参考文本滚动环字符上限
    private const int BargeInReviewTimeoutMs = 2500; // 复核短识别上限：失败就放行，不占着 ASR 锁

    private readonly PcmTurnBuffer _bargeBuffer; // 泵独占：候选段（含 pre-roll）
    private readonly object _refGate = new();
    private readonly List<string> _refSentences = [];

    private bool _bargeCandidateActive; // 泵独占：正在收集候选段
    private bool _bargeConfirmed; // 泵独占：确认窗已到，复核/清理已派发
    private bool _bargeEndedByVad; // 泵独占：候选段已被 VAD SpeechEnded 或上限收尾
    private int _bargeBlocks; // 泵独占：候选段已收语音块数
    private int _bargeCandidateId; // 泵独占（后台校验时持 _turnGate）：每次起/弃候选自增，用来作废在途复核
    private long _bargeOnsetTick; // 泵独占：候选起音时刻（指标起点）
    private float _bargePeakLevel; // 泵独占：候选段峰值电平（能量门限）
    private long _speakingBlocks; // 泵独占：进入 Speaking 后的块数（首块保护窗）
    private bool _replyChunksDone; // SpeakAsync 写、泵读：本轮句段已读完，进入队尾 drain
    private CancellationTokenSource? _bargeReviewCts; // 每个候选的复核取消源（泵/后台持 _turnGate 操作）

    // 捕获忙态起音（泵线程持 _turnGate）：两种模式都收候选；
    // VoiceWithHeadphones 走自动确认/复核，ButtonOnly 只收不自动确认（留给强制发送/回听接续）
    private void OnBargeInSpeechStarted()
    {
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        bool automatic = _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;
        if (automatic)
        {
            if (_bargeCandidateActive || _bargeConfirmed) return;
            if (_replyChunksDone) return; // 队尾 drain 期间不判
            if (_state == ERealtimeVoiceState.Speaking && _speakingBlocks * BlockMs <= _settings.BargeInGuardMs)
                return; // 首块音频入队后的保护窗内不判
            StartBargeCandidate(automatic: true);
            return;
        }
        // ButtonOnly：VAD 已结束但候选留着，重新起音继续累积同一候选
        if (_bargeCandidateActive)
        {
            if (_bargeEndedByVad)
            {
                _bargeBuffer.ResumeTurn();
                _bargeEndedByVad = false;
                Log.Debug($"realtime busy_candidate_resume state={_state} blocks={_bargeBlocks}");
            }
            return;
        }
        StartBargeCandidate(automatic: false);
    }

    // 泵线程（持 _turnGate）：起一个新候选
    private void StartBargeCandidate(bool automatic)
    {
        _bargeCandidateId++;
        _bargeCandidateActive = true;
        _bargeConfirmed = false;
        _bargeEndedByVad = false;
        _bargeBlocks = 0;
        _bargePeakLevel = 0;
        _bargeOnsetTick = Environment.TickCount64;
        _bargeBuffer.BeginTurn(); // pre-roll 作为候选开头，后续块由 AppendBargeInAudio 累积
        Log.Debug($"realtime busy_candidate_start state={_state} mode={_settings.BargeInMode} automatic={automatic}");
    }

    // 泵线程（持 _turnGate）：VAD 结束当前候选段
    // VoiceWithHeadphones 没到确认窗就结束的短段不送复核；ButtonOnly 保留缓冲等下一段起音续接
    private void OnBargeInSpeechEnded()
    {
        if (_settings.BargeInMode == ERealtimeBargeInMode.ButtonOnly)
        {
            if (!_bargeCandidateActive) return;
            _bargeBuffer.EndTurn();
            _bargeEndedByVad = true;
            return;
        }
        if (!_bargeCandidateActive)
        {
            // 已确认、正在复核/清理的在途候选也要记这个边界，新话轮才知道语音已结束
            if (_bargeConfirmed) _bargeEndedByVad = true;
            return;
        }
        _bargeBuffer.EndTurn();
        _bargeEndedByVad = true;
        if (!_bargeConfirmed)
        {
            Log.Debug($"realtime bargein_candidate_dropped reason=vad_ended blocks={_bargeBlocks}");
            AbandonBargeCandidate();
        }
    }

    // 泵线程（持 _turnGate）：Thinking/Speaking 期间一直喂候选缓冲（先维持 pre-roll，起音后进当前段）
    private void AppendBargeInAudio(ReadOnlySpan<byte> pcm16)
    {
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        if (_settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones && _replyChunksDone) return;
        _bargeBuffer.Append(pcm16);
    }

    // 泵线程（持 _turnGate）：按块推进候选；自动确认只在 VoiceWithHeadphones 下走，不 await 网络
    private void TickBargeIn(float level)
    {
        if (_state == ERealtimeVoiceState.Speaking) _speakingBlocks++;
        else _speakingBlocks = 0;

        bool busy = _state is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking;
        bool automatic = _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;
        if (!busy)
        {
            if (_bargeCandidateActive) AbandonBargeCandidate();
            return;
        }
        if (!automatic)
        {
            // ButtonOnly：只收集到候选时长上限，不确认、不复核
            if (!_bargeCandidateActive || _bargeEndedByVad) return;
            _bargeBlocks++;
            if (level > _bargePeakLevel) _bargePeakLevel = level;
            if (_bargeBlocks * BlockMs >= _settings.ButtonBargeCandidateMaxMs)
            {
                _bargeBuffer.EndTurn();
                _bargeEndedByVad = true;
                Log.Debug($"realtime busy_candidate_capped blocks={_bargeBlocks}");
            }
            return;
        }

        bool armed = automatic && !_replyChunksDone;
        if (!armed)
        {
            if (_bargeCandidateActive) AbandonBargeCandidate();
            return;
        }
        if (!_bargeCandidateActive || _bargeEndedByVad) return;

        _bargeBlocks++;
        if (level > _bargePeakLevel) _bargePeakLevel = level;
        if (_bargeBlocks * BlockMs >= _settings.BargeInCandidateMaxMs)
        {
            _bargeBuffer.EndTurn(); // 候选到最长收集时长，停止累积等复核结论
            _bargeEndedByVad = true;
        }
        if (_bargeConfirmed) return;
        if (_bargeBlocks * BlockMs < _settings.BargeInConfirmMs) return;
        if (_settings.BargeInEnergyGateLevel > 0 && _bargePeakLevel < _settings.BargeInEnergyGateLevel)
        {
            Log.Debug($"realtime bargein_candidate_dropped reason=energy_gate peak={_bargePeakLevel:F3}");
            AbandonBargeCandidate();
            return;
        }

        _bargeConfirmed = true;
        int gen = Volatile.Read(ref _generation);
        int candidateId = _bargeCandidateId;
        long onsetTick = _bargeOnsetTick;
        ReadOnlyMemory<byte> pcm = _bargeBuffer.CurrentTurnPcm;
        if (_settings.BargeInFastMode)
        {
            _ = Task.Run(() => ConfirmBargeInAsync(gen, candidateId, onsetTick, null, endedByVad: _bargeEndedByVad));
        }
        else
        {
            CancellationTokenSource reviewCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            _bargeReviewCts = reviewCts;
            _ = Task.Run(() => ReviewBargeInAsync(gen, candidateId, onsetTick, pcm, reviewCts));
        }
    }

    // 取消在途复核（持 _turnGate 调用）；资源由复核任务自己的 finally 释放
    private void CancelBargeReviewLocked()
    {
        if (_bargeReviewCts == null) return;
        try { _bargeReviewCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // 丢弃候选（泵线程或持 _turnGate 的后台任务调用）：自增 id 并取消复核，让在途复核作废
    private void AbandonBargeCandidate()
    {
        Log.Debug($"realtime busy_candidate_abandon state={_state} blocks={_bargeBlocks}");
        _bargeCandidateId++;
        _bargeCandidateActive = false;
        _bargeConfirmed = false;
        _bargeEndedByVad = false;
        _bargeBlocks = 0;
        _bargePeakLevel = 0;
        CancelBargeReviewLocked();
        _bargeBuffer.Reset();
    }

    // 持 _turnGate：清掉候选状态（ResetTurnState 用，不读缓冲内容）
    private void ResetBargeInState()
    {
        _bargeCandidateId++;
        _bargeCandidateActive = false;
        _bargeConfirmed = false;
        _bargeEndedByVad = false;
        _bargeBlocks = 0;
        _bargePeakLevel = 0;
        _speakingBlocks = 0;
        _replyChunksDone = false;
        CancelBargeReviewLocked();
        _bargeBuffer.Reset();
    }

    // 后台任务：对候选段做一次短识别复核，按填充词/过短/回声重叠决定放行或丢弃
    private async Task ReviewBargeInAsync(int gen, int candidateId, long onsetTick, ReadOnlyMemory<byte> pcm,
        CancellationTokenSource reviewCts)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(reviewCts.Token);
            timeout.CancelAfter(BargeInReviewTimeoutMs);
            // 复核固定本地识别，不走远程回退
            string? heard = await TranscribePcmAsync(pcm, timeout.Token, quiet: true, forceLocal: true)
                .ConfigureAwait(false);
            if (!IsBargeCandidateCurrent(gen, candidateId)) return;

            string reason = ClassifyBargeInText(heard, CurrentReferenceText());
            if (reason.Length > 0)
            {
                Log.Debug($"realtime bargein_ignored reason={reason}");
                lock (_turnGate)
                {
                    if (IsBargeCandidateCurrentLocked(gen, candidateId)) AbandonBargeCandidate();
                }
                return;
            }
            await ConfirmBargeInAsync(gen, candidateId, onsetTick, heard, endedByVad: false).ConfigureAwait(false);
        }
        finally
        {
            lock (_turnGate)
            {
                if (ReferenceEquals(_bargeReviewCts, reviewCts)) _bargeReviewCts = null;
            }
            reviewCts.Dispose();
        }
    }

    // 复核判定：返回空串表示确认是用户抢话，否则返回忽略原因
    private string ClassifyBargeInText(string? heard, string referenceText)
    {
        if (SpeechOverlap.IsTooShort(heard)) return "too_short";
        if (SpeechOverlap.IsFillerOnly(heard)) return "filler";
        if (SpeechOverlap.Overlap(heard, referenceText) >= _settings.BargeInOverlapThreshold) return "echo";
        return "";
    }

    private bool IsBargeCandidateCurrent(int gen, int candidateId)
    {
        lock (_turnGate) return IsBargeCandidateCurrentLocked(gen, candidateId);
    }

    private bool IsBargeCandidateCurrentLocked(int gen, int candidateId)
    {
        return gen == Volatile.Read(ref _generation)
               && candidateId == _bargeCandidateId
               && _bargeCandidateActive
               && _state is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking;
    }

    // 确认抢话：严格按方案 8.3 顺序清理，成功后以候选 PCM 作为新话轮开头回到 Listening
    private async Task ConfirmBargeInAsync(int gen, int candidateId, long onsetTick, string? heard, bool endedByVad)
    {
        byte[] seed;
        lock (_turnGate)
        {
            if (!IsBargeCandidateCurrentLocked(gen, candidateId)) return;
            seed = _bargeBuffer.CurrentTurnPcm.ToArray();
            endedByVad |= _bargeEndedByVad;
            _bargeCandidateActive = false;
            _bargeCandidateId++;
            CancelBargeReviewLocked();
        }

        long decisionTick = Environment.TickCount64;
        int newGen = Interlocked.Increment(ref _generation); // 1. 让在途回调过期
        SetState(ERealtimeVoiceState.Interrupted); // 2. 瞬时态
        CancelTurn(); // 3. 停读句/合成
        _output?.Clear(); // 3. 立刻静音
        long silenceTick = Environment.TickCount64;
        _metrics.Note(m =>
        {
            m.BargeInDetectMs = decisionTick - onsetTick;
            m.BargeInToSilenceMs = silenceTick - onsetTick;
        });
        _metrics.LogTurn();
        Log.Debug($"realtime bargein_confirmed detect_ms={decisionTick - onsetTick} " +
                  $"to_silence_ms={silenceTick - onsetTick} seed_ms={seed.Length / Pcm16BytesPerMs}");

        try
        {
            await _binding.InterruptTurnAsync().ConfigureAwait(false); // 4. 取消在跑的 Agent 轮
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime barge-in interrupt turn failed: {e.Message}");
        }

        if (Volatile.Read(ref _generation) != newGen || _sessionCts.IsCancellationRequested) return;
        lock (_turnGate)
        {
            endedByVad |= _bargeEndedByVad; // 清理期间（await 中）VAD 结束边界也要算上
            ResetTurnState(); // 5. 重置话轮（含清候选与参考文本）
            StartBargeInTurn(seed, endedByVad);
        }
        if (!string.IsNullOrEmpty(heard)) _post(() => _onTranscript(heard!));
    }

    // 持 _turnGate：把抢话候选作为新话轮开头（含 pre-roll），回 Listening
    private void StartBargeInTurn(byte[] seed, bool speechAlreadyEnded)
    {
        _turnBuffer.Reset(seed); // 含 pre-roll 的候选段作为新话轮起点，不丢开头
        _inTurn = true;
        _commitPending = speechAlreadyEnded; // VAD 已结束的话直接进入追加静音倒计时
        _silenceBlocks = 0;
        _speechBlocks = (int)(seed.Length / Pcm16BytesPerMs / BlockMs); // 候选时长算进 30 s 硬上限
        _watchdogSilenceBlocks = 0;
        _previewBlocks = 0;
        _previewCts ??= new CancellationTokenSource();
        _replyChunksDone = false;
        StartLiveAsr();
        _post(() => _onTranscript("")); // 新话轮先把上一句的「已发送：…」字幕清掉
        SetState(ERealtimeVoiceState.Listening); // 6. 回听
    }

    // 播报/思考收尾回 Idle 前：ButtonOnly 且 VAD 仍在说话、忙态候选有可用音频
    // → 把它当新话轮起点回 Listening，避免用户播报期间说的话凭空丢掉
    private bool TryResumeListeningFromBusyCandidate(int gen)
    {
        if (_settings.BargeInMode != ERealtimeBargeInMode.ButtonOnly) return false;
        if (_vad is not { IsSpeaking: true }) return false;
        lock (_turnGate)
        {
            if (gen != Volatile.Read(ref _generation)) return false;
            if (!_bargeCandidateActive) return false;
            ReadOnlyMemory<byte> pcm = _bargeBuffer.CurrentTurnPcm;
            if (pcm.IsEmpty) return false;
            byte[] seed = pcm.ToArray();
            Log.Debug($"realtime resume_from_busy_candidate seed_ms={seed.Length / Pcm16BytesPerMs}");
            ResetTurnState();
            StartBargeInTurn(seed, speechAlreadyEnded: false); // VAD 仍在说话，等它自然结束再判停
            return true;
        }
    }

    // 记录参考文本（当前在播/已入队句），供回声重叠判定；新轮与清轮时重置
    private void NoteSpokenSentence(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence)) return;
        lock (_refGate)
        {
            _refSentences.Add(sentence.Trim());
            while (_refSentences.Count > RefMaxSentences) _refSentences.RemoveAt(0);
            while (_refSentences.Count > 1 && JoinedReferenceLengthLocked() > RefMaxChars)
                _refSentences.RemoveAt(0);
        }
    }

    private string CurrentReferenceText()
    {
        lock (_refGate)
        {
            if (_refSentences.Count == 0) return "";
            string joined = string.Concat(_refSentences);
            return joined.Length > RefMaxChars ? joined[^RefMaxChars..] : joined;
        }
    }

    private void ResetReferenceText()
    {
        lock (_refGate) _refSentences.Clear();
    }

    private int JoinedReferenceLengthLocked()
    {
        int length = 0;
        foreach (string s in _refSentences) length += s.Length;
        return length;
    }
}
