using System;
using System.Collections.Generic;
using System.Linq;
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
    private const int RefMaxChars = 400; // 参考文本滚动环字符上限
    private const int SpokenRetentionMs = 30_000; // 播报行保留时长（按参考项目口径）
    private const int BargeInReviewTimeoutMs = 2500; // 复核短识别上限：失败就放行，不占着 ASR 锁
    private const int TailDrainGuardMs = 200; // 句段读完且待播≤这么久（队尾 drain 保护）才不当做还在播报
    private const int MinBargeConfirmMs = 450; // 候选最短确认窗：老配置 280 ms 太短，ASR 复核几乎听不出东西
    private const int BargeRearmCooldownMs = 1200; // 候选被丢（回声/过短）后同一语音段重起候选的冷却
    private const int BargeRearmCooldownWakeWordMs = 600; // 唤醒词快速通道的冷却更短（重起便宜）
    private const int MinWakeWordBlocks = 8; // VAD 提前结束也要送复核的最短候选（160 ms）
    private const int BargeInPreRollMs = 250; // 抢话候选只保留少量 pre-roll：播报期 800 ms 全是回声

    private readonly PcmTurnBuffer _bargeBuffer; // 泵独占：候选段（含 pre-roll）
    private readonly object _refGate = new();
    private readonly List<SpokenLine> _spokenLines = []; // 带真实播放时间窗的播报句（回声判定用）

    // 一句正在/已经播出的回复；时间按估算的出声起止时刻记，Clear 时截断
    private sealed class SpokenLine(string text, long startTick, long endTick)
    {
        public string Text { get; } = text;
        public long StartTick { get; set; } = startTick;
        public long EndTick { get; set; } = endTick;
    }

    private bool _bargeCandidateActive; // 泵独占：正在收集候选段
    private bool _bargeConfirmed; // 泵独占：确认窗已到，复核/清理已派发
    private bool _vadSpeechActive; // 泵独占：当前 VAD 语音段尚未结束（候选被丢后据此重起）
    private long _bargeCooldownUntilTick; // 泵独占：候选被丢后的重起冷却截止时刻
    private string[] _wakeWords = []; // 启动时解析：当前角色名 + 配置额外唤醒词
    private bool _wakeWordStripPending; // 持 _turnGate：唤醒词打断起头的新话轮，提交前剥掉唤醒词
    private bool _bargeEndedByVad; // 泵独占：候选段已被 VAD SpeechEnded 或上限收尾
    private int _bargeBlocks; // 泵独占：候选段已收语音块数
    private int _bargeCandidateId; // 泵独占（后台校验时持 _turnGate）：每次起/弃候选自增，用来作废在途复核
    private long _bargeOnsetTick; // 泵独占：候选起音时刻（指标起点）
    private float _bargePeakLevel; // 泵独占：候选段峰值电平（能量门限）
    private long _speakingBlocks; // 泵独占：进入 Speaking 后的块数（首块保护窗）
    private bool _replyChunksDone; // SpeakAsync 写、泵读：本轮句段已读完，进入队尾 drain
    private CancellationTokenSource? _bargeReviewCts; // 每个候选的复核取消源（泵/后台持 _turnGate 操作）

    // 启动时解析唤醒词：当前角色名 + 配置额外项；都为空时退回静音探针
    private void ResolveWakeWords()
    {
        List<string> words = [];
        if (!string.IsNullOrWhiteSpace(_binding.VoiceWakeWord)) words.Add(_binding.VoiceWakeWord!.Trim());
        foreach (string w in _settings.BargeInWakeWords)
            if (!string.IsNullOrWhiteSpace(w)) words.Add(w.Trim());
        _wakeWords = [.. words.Distinct(StringComparer.OrdinalIgnoreCase)];
        Log.Debug($"realtime bargein wake_word=({string.Join(",", _wakeWords)}) enabled={_settings.BargeInWakeWordEnabled} mode=fast_path");
    }

    // 唤醒词快速通道（喊角色名/配置词可直接打断）；不是打断的必要条件
    private bool WakeWordBargeInActive => _settings.BargeInWakeWordEnabled && _wakeWords.Length > 0;

    // 忙态语音打断是否可用：耳机档，或全双工 + AEC 已经真的生效（只决定能不能收候选）。
    // 延迟打断（AfterRecognition）走单独的暂停/恢复路径，不复用候选缓冲与提前确认
    private bool VoiceBargeInAvailable =>
        _settings.BargeInTiming == ERealtimeBargeInTiming.Immediate &&
        (_settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones || _aecActive);

    // 自动确认/复核打断是否开启：只有用户显式开了语音打断（耳机档）才算；AEC 自己不触发自动打断。
    // AEC 生效时还要累计播满 AecWarmupMs（收敛期）才放开；Thinking 期没有播报回声，不设此限
    private bool VoiceBargeInAuto =>
        _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones &&
        (_state != ERealtimeVoiceState.Speaking || !_aecActive || AecWarmupDone || WakeWordBargeInActive);

    private bool AecWarmupDone =>
        _settings.AecWarmupMs <= 0 || Volatile.Read(ref _aecWarmupPlayedMs) >= _settings.AecWarmupMs;

    // AEC 当前实测衰减较低（仅用于日志对照；是否真打断由静音探针裁决，不再靠文本阈值猜漏音）
    private bool IsAecLeaky()
    {
        if (!_aecActive) return false;
        double? erle = _duplex?.EchoReturnLossDb;
        return erle is not double db || db < _settings.BargeInLeakErleDb;
    }

    // 队尾 drain 保护：句段读完且待播已排到尾声才不当做还在播报。
    // _replyChunksDone 只表示「所有句子已合成入队」，流式合成比播放快，长回复后半程队列里还有很长要播
    private bool AtTailDrain =>
        _replyChunksDone && (_output?.Backlog ?? TimeSpan.Zero) <= TimeSpan.FromMilliseconds(TailDrainGuardMs);

    // 捕获忙态起音（泵线程持 _turnGate）：耳机档或 AEC 生效时收候选；
    // 都不满足时（ButtonOnly 且回声消除没起来）播报期半双工不收（外放自己的 TTS 会被当成输入）
    private void OnBargeInSpeechStarted()
    {
        _vadSpeechActive = true;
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
        _vadSpeechActive = false;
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
            // 唤醒词模式：短句（喊完名字/短语就停下）也要复核，不能因为没到确认窗就丢掉
            if (WakeWordBargeInActive && VoiceBargeInAuto && _bargeBlocks >= MinWakeWordBlocks)
            {
                _bargeConfirmed = true;
                LaunchBargeDecision();
                return;
            }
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
        // 同一 VAD 语音段内候选被丢（回声/过短/池满）后继续说话要能重起，不能等下次 SpeechStarted；
        // 与 SpeechStarted 同样受播报首块保护窗约束
        bool guardDone = _state != ERealtimeVoiceState.Speaking ||
                         _speakingBlocks * BlockMs > _settings.BargeInGuardMs;
        if (!_bargeCandidateActive && !_bargeConfirmed && _vadSpeechActive && guardDone &&
            Environment.TickCount64 >= _bargeCooldownUntilTick)
            StartBargeCandidate();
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
        int confirmMs = Math.Max(_settings.BargeInConfirmMs, MinBargeConfirmMs);
        if (_bargeBlocks * BlockMs < confirmMs) return;
        if (_settings.BargeInEnergyGateLevel > 0 && _bargePeakLevel < _settings.BargeInEnergyGateLevel)
        {
            Log.Debug($"realtime bargein_candidate_dropped reason=energy_gate peak={_bargePeakLevel:F3}");
            AbandonBargeCandidate();
            return;
        }

        _bargeConfirmed = true;
        LaunchBargeDecision();
    }

    // 持 _turnGate：派发极速确认或短识别复核（回声探针在文本复核通过后才做，见 ReviewBargeInAsync）
    private void LaunchBargeDecision()
    {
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

    // 临时静音/恢复输出（探针与清理用）：恢复必须幂等，避免把下一轮播报留在静音
    private void SetOutputMuted(bool muted)
    {
        try { _output?.SetMuted(muted); }
        catch (Exception e) { Log.Warning($"Realtime output mute switch failed: {e.Message}"); }
    }

    // 这次复核会不会走声学探针（播报中 + AEC 生效 + 开关打开）
    private bool ProbeWillDecide()
    {
        lock (_turnGate)
            return _aecActive && _state == ERealtimeVoiceState.Speaking &&
                   _settings.BargeInProbeEnabled && _settings.BargeInProbeMs > 0;
    }

    // 后台复核任务：文本复核通过后，短暂静音播报并读泵写入的实时采集电平；
    // 静音后仍有持续人声（峰值也要够高）才算真人，否则判回声。用于 AEC 漏音时的最终裁决
    private async Task<bool> ProbeSpeechDuringMuteAsync(CancellationToken cancellationToken)
    {
        bool speaking;
        lock (_turnGate) speaking = _aecActive && _state == ERealtimeVoiceState.Speaking;
        if (!speaking || !_settings.BargeInProbeEnabled || _settings.BargeInProbeMs <= 0) return true;

        int settleMs = Math.Clamp(_settings.BargeInProbeSettleMs, 0, Math.Max(0, _settings.BargeInProbeMs - BlockMs));
        int judge = Math.Max(1, (_settings.BargeInProbeMs - settleMs) / BlockMs);
        int need = Math.Max(2, judge / 2);
        float peakFloor = _settings.BargeInProbeLevel * 1.5f;
        SetOutputMuted(true);
        Log.Debug("realtime bargein_probe_start");
        try
        {
            if (settleMs > 0) await Task.Delay(settleMs, cancellationToken).ConfigureAwait(false);
            int loud = 0;
            float peak = 0;
            for (int i = 0; i < judge; i++)
            {
                await Task.Delay(BlockMs, cancellationToken).ConfigureAwait(false);
                float level = Volatile.Read(ref _currentLevel);
                if (level > peak) peak = level;
                if (level >= _settings.BargeInProbeLevel) loud++;
            }
            bool speech = loud >= need && peak >= peakFloor;
            Log.Debug($"realtime bargein_probe_{(speech ? "speech" : "echo")} loud={loud}/{judge} peak={peak:F4}");
            return speech;
        }
        catch (OperationCanceledException)
        {
            return false; // 已取消；调用方会按候选代际作废
        }
        finally
        {
            SetOutputMuted(false);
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
        _bargeCooldownUntilTick = Environment.TickCount64 +
                                  (WakeWordBargeInActive ? BargeRearmCooldownWakeWordMs : BargeRearmCooldownMs);
        CancelBargeReviewLocked();
        SetOutputMuted(false);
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
        _bargeCooldownUntilTick = 0;
        _wakeWordStripPending = false;
        _speakingBlocks = 0;
        _replyChunksDone = false;
        CancelBargeReviewLocked();
        SetOutputMuted(false);
        _bargeBuffer.Reset();
        ClearDeferredStateLocked();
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
            long asrStart = Environment.TickCount64;
            string? heard = await TranscribePcmAsync(pcm, timeout.Token, quiet: true, forceLocal: true)
                .ConfigureAwait(false);
            long asrMs = Environment.TickCount64 - asrStart;
            if (!IsBargeCandidateCurrent(gen, candidateId)) return;

            long heardAt = Environment.TickCount64;
            string reference = CurrentReferenceText(onsetTick - 500, heardAt);
            bool wakeMatched = WakeWordBargeInActive && SpeechOverlap.ContainsWakeWord(heard, _wakeWords);
            bool probeDecides = ProbeWillDecide();
            string reason = ClassifyBargeInText(heard, reference, out double overlap, out double similarity,
                out double lcs, out bool leaky, wakeMatched, probeDecides);
            Log.Debug($"realtime bargein_review heard={heard ?? ""} overlap={overlap:F2} sim={similarity:F2} " +
                      $"lcs={lcs:F2} leaky={leaky} chars={reference.Length} " +
                      $"audio_ms={pcm.Length / Pcm16BytesPerMs} rms={PcmCodec.RmsPcm16(pcm.Span):F0} asr_ms={asrMs}");
            if (reason.Length > 0)
            {
                Log.Debug($"realtime bargein_ignored reason={reason} overlap={overlap:F2} sim={similarity:F2}");
                lock (_turnGate)
                {
                    if (IsBargeCandidateCurrentLocked(gen, candidateId)) AbandonBargeCandidate();
                }
                return;
            }
            // 未命中唤醒词快速通道：按需做声学探针（探针关闭或非播报时直接放行）
            if (!wakeMatched)
            {
                bool speech = await ProbeSpeechDuringMuteAsync(reviewCts.Token).ConfigureAwait(false);
                if (!IsBargeCandidateCurrent(gen, candidateId)) return;
                if (!speech)
                {
                    lock (_turnGate)
                    {
                        if (IsBargeCandidateCurrentLocked(gen, candidateId)) AbandonBargeCandidate();
                    }
                    return;
                }
            }
            await ConfirmBargeInAsync(gen, candidateId, onsetTick, heard, endedByVad: false,
                wakeWordTriggered: wakeMatched).ConfigureAwait(false);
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

    // 复核判定：返回空串表示确认是用户抢话，否则返回忽略原因；overlap / similarity / lcs 供日志记录调阈值
    private string ClassifyBargeInText(string? heard, string referenceText, out double overlap,
        out double similarity, out double lcs, out bool leaky, bool wakeWordMatched = false,
        bool probeDecides = false)
    {
        overlap = SpeechOverlap.Overlap(heard, referenceText);
        similarity = SpeechOverlap.FuzzyOverlap(heard, referenceText);
        lcs = SpeechOverlap.LcsOverlap(heard, referenceText);
        leaky = IsAecLeaky();
        // 唤醒词命中是用户的明确意图：即使播报里正说到角色名（回声与参考重叠很高）也放行
        if (wakeWordMatched) return "";
        // 明显与正在播报的内容重叠：回声，直接丢（不必等声学探针）
        double best = Math.Max(overlap, Math.Max(similarity, lcs));
        if ((float)best >= _settings.BargeInOverlapThreshold) return "echo";
        // 播报中且探针可用：文本可能被残余回声搅成短句/外语，交给声学探针裁决，不凭文本提前拒绝真人
        if (probeDecides) return "";
        if (SpeechOverlap.IsTooShort(heard)) return "too_short";
        if (SpeechOverlap.IsFillerOnly(heard)) return "filler";
        if (UtteranceText.IsNoiseOrAck(heard)) return "noise";
        if (SpeechOverlap.IsCrossLanguageHallucination(heard, referenceText)) return "foreign";
        // 极短、又不含插话指令词的碎片（ASR 对残余回声常吐「你看」「什么」「嗯，我」）直接丢掉
        string normalized = SpeechOverlap.Normalize(heard);
        bool command = SpeechOverlap.HasInterruptCommand(heard);
        if (normalized.Length < _settings.BargeInMinChars && !command) return "short";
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
    private async Task ConfirmBargeInAsync(int gen, int candidateId, long onsetTick, string? heard, bool endedByVad,
        bool wakeWordTriggered = false)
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
        SetOutputMuted(false);
        _output?.Clear(); // 3. 立刻静音
        NotePlaybackCleared();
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
            StartBargeInTurn(seed, endedByVad, wakeWordTriggered);
        }
        if (!string.IsNullOrEmpty(heard)) _post(() => _onTranscript(heard!));
    }

    // 持 _turnGate：把抢话候选作为新话轮开头（含 pre-roll），回 Listening
    private void StartBargeInTurn(byte[] seed, bool speechAlreadyEnded, bool wakeWordTriggered = false)
    {
        _turnBuffer.Reset(seed); // 含 pre-roll 的候选段作为新话轮起点，不丢开头
        _wakeWordStripPending = wakeWordTriggered;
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
        string reason = ClassifyBargeInText(heard, reference, out double overlap, out double similarity,
            out double lcs, out bool leaky);
        if (reason.Length > 0)
        {
            Log.Debug($"realtime busy_candidate_echo_dropped reason={reason} overlap={overlap:F2} sim={similarity:F2} " +
                      $"lcs={lcs:F2} leaky={leaky} heard={heard ?? ""}");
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

    // 记录一句开始入队的回复：startTick 估算为真正出声的时刻（当前排队播完时刻），endTick 随流式块延长
    private SpokenLine BeginSpokenLine(string sentence, long startTick)
    {
        SpokenLine line = new(sentence.Trim(), startTick, startTick);
        lock (_refGate)
        {
            _spokenLines.Add(line);
            long cutoff = startTick - SpokenRetentionMs;
            while (_spokenLines.Count > 0 && _spokenLines[0].EndTick < cutoff) _spokenLines.RemoveAt(0);
        }
        return line;
    }

    // 流式合成每读出一块就把这句的预计结束时刻往后延
    private void ExtendSpokenLine(SpokenLine line, long endTick)
    {
        lock (_refGate)
        {
            if (endTick > line.EndTick) line.EndTick = endTick;
        }
    }

    // 取与 [fromTick, toTick] 真正有重叠（正在播或刚播完）的播报文本，最多保留尾部 RefMaxChars
    private string CurrentReferenceText(long fromTick, long toTick)
    {
        lock (_refGate)
        {
            if (_spokenLines.Count == 0) return "";
            System.Text.StringBuilder builder = new();
            foreach (SpokenLine line in _spokenLines)
            {
                if (line.StartTick > toTick || line.EndTick < fromTick) continue;
                builder.Append(line.Text);
            }
            string joined = builder.ToString();
            return joined.Length > RefMaxChars ? joined[^RefMaxChars..] : joined;
        }
    }

    // 播放被 Clear（打断/强发/停止）：还没播到的行直接丢掉，正在播的行截到现在
    private void NotePlaybackCleared()
    {
        long now = Environment.TickCount64;
        lock (_refGate)
        {
            for (int i = _spokenLines.Count - 1; i >= 0; i--)
            {
                SpokenLine line = _spokenLines[i];
                if (line.StartTick > now)
                {
                    _spokenLines.RemoveAt(i);
                    continue;
                }
                if (line.EndTick > now) line.EndTick = now;
            }
        }
    }

    private void ResetReferenceText()
    {
        lock (_refGate) _spokenLines.Clear();
    }

    // 延迟打断误触恢复：播放时间轴整体后移暂停时长，参考句的起止窗口跟着平移
    private void ShiftSpokenLines(long deltaMs)
    {
        if (deltaMs <= 0) return;
        lock (_refGate)
        {
            foreach (SpokenLine line in _spokenLines)
            {
                line.StartTick += deltaMs;
                line.EndTick += deltaMs;
            }
        }
    }
}
