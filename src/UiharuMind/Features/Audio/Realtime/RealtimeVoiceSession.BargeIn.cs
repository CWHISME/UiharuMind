using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

/// <summary>
/// M3 语音抢话：<see cref="ERealtimeBargeInMode.VoiceWithHeadphones"/> 或回声消除真的生效（<see cref="VoiceBargeInAvailable"/>）时，
/// Thinking/Speaking 期间泵继续把帧喂给候选缓冲。
/// 自动确认/复核打断只在用户显式开了语音打断（<see cref="ERealtimeBargeInMode.VoiceWithHeadphones"/>）时发生；
/// AEC 生效只让候选可用（服务于强行发送与播报收尾接续，这两条都由用户触发且仍过复核），
/// 默认 ButtonOnly 下不让残余回声自己把自己打断。
/// 泵线程只做本地计数与派发，ASR 与清理在后台任务。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private const int RefMaxSentences = 3; // 参考文本滚动环容量（句）
    private const int RefMaxChars = 400; // 参考文本滚动环字符上限
    private const int BargeInReviewTimeoutMs = 2500; // 复核短识别上限：失败就放行，不占着 ASR 锁
    private const int TailDrainGuardMs = 200; // 句段读完且待播≤这么久（队尾 drain 保护）才不当做还在播报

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

    // 忙态语音打断是否可用：耳机档，或全双工 + AEC 已经真的生效（只决定能不能收候选）
    private bool VoiceBargeInAvailable =>
        _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones || _aecActive;

    // 自动确认/复核打断是否开启：只有用户显式开了语音打断（耳机档）才算；AEC 自己不触发自动打断
    private bool VoiceBargeInAuto => _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;

    // 队尾 drain 保护：句段读完且待播已排到尾声才不当做还在播报。
    // _replyChunksDone 只表示「所有句子已合成入队」，流式合成比播放快，长回复后半程队列里还有很长要播
    private bool AtTailDrain =>
        _replyChunksDone && (_output?.Backlog ?? TimeSpan.Zero) <= TimeSpan.FromMilliseconds(TailDrainGuardMs);

    // 捕获忙态起音（泵线程持 _turnGate）：耳机档或 AEC 生效时收候选；
    // 都不满足时（ButtonOnly 且回声消除没起来）播报期半双工不收（外放自己的 TTS 会被当成输入）
    private void OnBargeInSpeechStarted()
    {
        if (!VoiceBargeInAvailable) return;
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        if (_bargeCandidateActive || _bargeConfirmed) return;
        if (AtTailDrain) return; // 队尾 drain 期间不判
        if (_state == ERealtimeVoiceState.Speaking && _speakingBlocks * BlockMs <= _settings.BargeInGuardMs)
            return; // 首块音频入队后的保护窗内不判
        StartBargeCandidate();
    }

    // 泵线程（持 _turnGate）：起一个新候选
    private void StartBargeCandidate()
    {
        _bargeCandidateId++;
        _bargeCandidateActive = true;
        _bargeConfirmed = false;
        _bargeEndedByVad = false;
        _bargeBlocks = 0;
        _bargePeakLevel = 0;
        _bargeOnsetTick = Environment.TickCount64;
        _bargeBuffer.BeginTurn(); // pre-roll 作为候选开头，后续块由 AppendBargeInAudio 累积
        Log.Debug($"realtime busy_candidate_start state={_state} mode={_settings.BargeInMode} aec={_aecActive} auto={VoiceBargeInAuto}");
    }

    // 泵线程（持 _turnGate）：VAD 结束当前候选段；没到确认窗就结束的短段不送复核
    private void OnBargeInSpeechEnded()
    {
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

    // 泵线程（持 _turnGate）：耳机档或 AEC 生效时在忙态喂候选缓冲
    private void AppendBargeInAudio(ReadOnlySpan<byte> pcm16)
    {
        if (!VoiceBargeInAvailable) return;
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        if (AtTailDrain) return;
        _bargeBuffer.Append(pcm16);
    }

    // 泵线程（持 _turnGate）：按块推进候选；自动确认/复核只在耳机档走，不 await 网络
    private void TickBargeIn(float level)
    {
        if (_state == ERealtimeVoiceState.Speaking) _speakingBlocks++;
        else _speakingBlocks = 0;

        bool armed = VoiceBargeInAvailable
                     && _state is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking
                     && !AtTailDrain;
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
        // 自动确认/复核只在用户显式开了语音打断时发生；AEC 生效只收候选（强发 / 收尾接续由用户触发）
        if (!VoiceBargeInAuto) return;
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

            string reason = ClassifyBargeInText(heard, CurrentReferenceText(), out double overlap, out double similarity);
            if (reason.Length > 0)
            {
                Log.Debug($"realtime bargein_ignored reason={reason} overlap={overlap:F2} sim={similarity:F2}");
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

    // 复核判定：返回空串表示确认是用户抢话，否则返回忽略原因；overlap / similarity 供日志记录调阈值
    private string ClassifyBargeInText(string? heard, string referenceText, out double overlap, out double similarity)
    {
        overlap = SpeechOverlap.Overlap(heard, referenceText);
        similarity = SpeechOverlap.FuzzyOverlap(heard, referenceText);
        if (SpeechOverlap.IsTooShort(heard)) return "too_short";
        if (SpeechOverlap.IsFillerOnly(heard)) return "filler";
        if (UtteranceText.IsNoiseOrAck(heard)) return "noise";
        if (SpeechOverlap.IsCrossLanguageHallucination(heard, referenceText)) return "foreign";
        float threshold = _settings.BargeInOverlapThreshold; // 按 float 比，避免 0.6f 比 double 0.6 大一点而漏判边界
        if ((float)overlap >= threshold || (float)similarity >= threshold) return "echo";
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

    // 忙态候选的短识别复核（固定本地，2.5 s 超时）
    private async Task<string?> ReviewButtonCandidateAsync(byte[] seed)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        timeout.CancelAfter(BargeInReviewTimeoutMs);
        return await TranscribePcmAsync(seed, timeout.Token, quiet: true, forceLocal: true).ConfigureAwait(false);
    }

    // 后台任务：播报收尾时 VAD 仍在说话且忙态候选有音频 → 先复核（回声/附和/过短就丢），
    // 通过才把候选当新话轮起点回 Listening；复核期间用户已另起一轮或代际变了就作废
    private async Task ResumeFromBusyCandidateAsync(int gen, byte[] seed, bool endedByVad, string reference)
    {
        string? heard = await ReviewButtonCandidateAsync(seed).ConfigureAwait(false);
        if (Volatile.Read(ref _generation) != gen || _sessionCts.IsCancellationRequested) return;
        string reason = ClassifyBargeInText(heard, reference, out double overlap, out double similarity);
        if (reason.Length > 0)
        {
            Log.Debug($"realtime busy_candidate_echo_dropped reason={reason} overlap={overlap:F2} sim={similarity:F2}");
            return; // 留在 Idle
        }
        lock (_turnGate)
        {
            if (Volatile.Read(ref _generation) != gen || _sessionCts.IsCancellationRequested) return;
            if (_state != ERealtimeVoiceState.Idle || _inTurn) return; // 复核期间用户已另起一轮
            endedByVad |= _bargeEndedByVad;
            Log.Debug($"realtime resume_from_busy_candidate seed_ms={seed.Length / Pcm16BytesPerMs}");
            ResetTurnState();
            StartBargeInTurn(seed, speechAlreadyEnded: endedByVad);
        }
        if (!string.IsNullOrEmpty(heard)) _post(() => _onTranscript(heard!));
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
