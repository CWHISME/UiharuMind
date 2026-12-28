using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

internal sealed partial class RealtimeVoiceSession
{
    private bool _ttsFirstPacketNoted; // 本轮首包是否已记指标（BeginTurn 时重置）

    // 读本轮回复句段 → 合成 → 入队播放；句段枚举由提交方先取好（基线已在那一刻定下）
    private async Task SpeakAsync(int gen, IAsyncEnumerable<string> chunks, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (string sentence in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (gen != Volatile.Read(ref _generation)) return;
                if (string.IsNullOrWhiteSpace(sentence)) continue;

                await WaitWhileSpeakPausedAsync(gen, cancellationToken).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _generation)) return;
                bool ok = await SynthesizeAndEnqueueAsync(sentence, gen, cancellationToken).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _generation)) return;
                if (!ok)
                {
                    // 单句合成失败就收尾：别把状态卡在 Thinking/Speaking（后续说话会被忙态吐掉）
                    Log.Warning($"Realtime speak stopped: sentence synthesis failed (gen={gen}).");
                    _metrics.LogTurn();
                    FinishSpeaking(gen);
                    return;
                }
            }

            if (gen != Volatile.Read(ref _generation)) return;
            await WaitWhileSpeakPausedAsync(gen, cancellationToken).ConfigureAwait(false);
            if (gen != Volatile.Read(ref _generation)) return;
            Volatile.Write(ref _replyChunksDone, true); // 队尾 drain 期间 M3 不判抢话
            if (_output != null) await _output.WaitDrainedAsync(cancellationToken).ConfigureAwait(false);
            if (gen != Volatile.Read(ref _generation)) return;
            await Task.Delay(_settings.ResumeListeningDelayMs, cancellationToken).ConfigureAwait(false);
            if (gen != Volatile.Read(ref _generation)) return;
            // 每轮播报收尾打一行结构化指标（方案 13.2）；只在代际仍有效时打，避免过期轮污染日志
            _metrics.LogTurn();
            FinishSpeaking(gen);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime speak failed: {e.Message}");
            if (gen == Volatile.Read(ref _generation)) FinishSpeaking(gen);
        }
    }

    // 播报/思考收尾：先回 Idle；耳机档或 AEC 生效时若 VAD 仍在说话且有忙态候选，
    // 后台复核通过才把候选接成新话轮回 Listening（复核期间用户已另起一轮就作废）
    private void FinishSpeaking(int gen)
    {
        if (gen != Volatile.Read(ref _generation)) return;
        bool deferredListening;
        lock (_turnGate)
        {
            deferredListening = _deferredTurn;
            if (deferredListening)
            {
                // 旧轮已自然播完：Listening 话轮继续，不切 Idle、不走忙态候选接续
                _deferredOldTurnFinished = true;
                ResetSpeakPauseLocked();
            }
        }
        if (deferredListening)
        {
            try { _output?.Resume(); }
            catch (Exception e) { Log.Warning($"Realtime output resume failed: {e.Message}"); }
            return;
        }
        byte[]? seed = null;
        bool endedByVad = false;
        string reference = "";
        if (VoiceBargeInAvailable && _vad is { IsSpeaking: true })
        {
            lock (_turnGate)
            {
                if (gen == Volatile.Read(ref _generation) && _bargeCandidateActive && !_bargeConfirmed)
                {
                    ReadOnlyMemory<byte> pcm = _bargeBuffer.CurrentTurnPcm;
                    if (!pcm.IsEmpty)
                    {
                        seed = pcm.ToArray();
                        endedByVad = _bargeEndedByVad;
                        long now = Environment.TickCount64;
                        reference = CurrentReferenceText(now - 2000, now);
                    }
                    _bargeCandidateActive = false;
                    _bargeCandidateId++;
                    CancelBargeReviewLocked();
                }
            }
        }
        SetState(ERealtimeVoiceState.Idle);
        if (seed != null) _ = Task.Run(() => ResumeFromBusyCandidateAsync(gen, seed, endedByVad, reference));
    }

    private long _turnStartTick; // 提交时刻，算 ttft

    // 合成细节在 Core 的 SpeechChunkStreamer（流式优先、不支持或失败回退句子级）；这里只管入队、切态与指标
    private async Task<bool> SynthesizeAndEnqueueAsync(string sentence, int gen, CancellationToken cancellationToken)
    {
        if (_output == null) return false;
        SpeechStyle? style = _binding.ReplyStyle; // 角色声音；null 用 provider 默认
        IAudioProvider tts = ResolveTtsProvider(style);
        AudioSynthesisRequest request = new(sentence, style?.Voice,
            AudioSettingConfig.ResolveSpeed(style?.Speed, _speed?.Invoke() ?? 1f),
            style?.Model, SpeechText.DetectLanguage(sentence), style?.Instruction);
        // 流式只对本地 audio.cpp 生效：指定了其它 Provider 必须走句子级（那里按 Provider 选），
        // 否则会把远程音色传给本地模型、绕开设置里的服务
        bool allowStreaming = string.IsNullOrEmpty(style?.Provider) || style!.Provider == AudioCppProvider.LocalId;
        bool sentenceNoted = false;
        long startTick = 0;
        long durationMs = 0;
        SpokenLine? line = null;
        try
        {
            await foreach (AudioChunk chunk in _speechChunks
                               .SynthesizeAsync(tts, request, allowStreaming, cancellationToken).ConfigureAwait(false))
            {
                if (gen != Volatile.Read(ref _generation)) return false;
                await WaitWhileSpeakPausedAsync(gen, cancellationToken).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _generation)) return false;
                if (!sentenceNoted)
                {
                    sentenceNoted = true;
                    Log.Debug($"realtime tts path={(chunk.Streamed ? "stream" : "sentence")} chars={sentence.Length}");
                    // 真正出声时刻 = 当前排队播完的时刻；后续块把预计结束时刻往后延
                    startTick = Environment.TickCount64 + (long)_output.Backlog.TotalMilliseconds;
                    line = BeginSpokenLine(sentence, startTick);
                }
                float speed = chunk.PlaybackSpeed <= 0f ? 1f : chunk.PlaybackSpeed;
                long chunkDurationMs = 0;
                if (chunk.SampleRateHz > 0 && chunk.Samples.Length > 0)
                {
                    chunkDurationMs = (long)(chunk.Samples.Length * 1000.0 / chunk.SampleRateHz / speed);
                    durationMs += chunkDurationMs;
                    ExtendSpokenLine(line!, startTick + durationMs);
                }
                _output.Enqueue(chunk.Samples, chunk.SampleRateHz, chunk.PlaybackSpeed);
                if (_aecActive && chunkDurationMs > 0) Interlocked.Add(ref _aecWarmupPlayedMs, chunkDurationMs);
                NoteFirstPacket(gen);
            }
            cancellationToken.ThrowIfCancellationRequested(); // 取消把合成截断的不算成功
            return true;
        }
        catch (OperationCanceledException)
        {
            throw; // 抢话/打断取消不是失败，不能当成合成出错
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime sentence TTS failed: {e.Message}");
            return false;
        }
    }

    // 角色声音指定了 provider 就按 id 选；否则按 provider 范围取本地或设置里默认的（在线服务带它自己的音色）
    private IAudioProvider ResolveTtsProvider(SpeechStyle? style) =>
        !string.IsNullOrEmpty(style?.Provider)
            ? _router.Resolve(EAudioCapability.Tts, style!.Provider)
            : _settings.ProviderScope == ERealtimeProviderScope.Local
                ? _router.Resolve(EAudioCapability.Tts, AudioCppProvider.LocalId)
                : _router.Resolve(EAudioCapability.Tts);

    // 本轮首块 TTS 音频到达（流式首包或句子级的整句）：只记一次，并在这一刻切 Speaking（保护窗从入队算起）
    private void NoteFirstPacket(int gen)
    {
        if (_ttsFirstPacketNoted) return;
        _ttsFirstPacketNoted = true;
        _metrics.Note(m => m.TtsFirstPacketMs = Environment.TickCount64 - _turnStartTick);
        if (gen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Speaking);
    }
}
