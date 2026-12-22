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
    private bool _ttsStreamingSupported = true; // 会话内缓存：不支持就不再每句试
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

    // 播报/思考收尾：ButtonOnly 下若 VAD 仍在说话且有忙态候选，把它接成新话轮回 Listening；否则回 Idle
    private void FinishSpeaking(int gen)
    {
        if (gen != Volatile.Read(ref _generation)) return;
        if (TryResumeListeningFromBusyCandidate(gen)) return;
        SetState(ERealtimeVoiceState.Idle);
    }

    private long _turnStartTick; // 提交时刻，算 ttft

    // 流式优先、句子级回退；逐句串行，首包即入队
    private async Task<bool> SynthesizeAndEnqueueAsync(string sentence, int gen, CancellationToken cancellationToken)
    {
        if (_output == null) return false;
        SpeechStyle? style = _binding.ReplyStyle; // 角色声音；null 用 provider 默认
        IAudioProvider tts = ResolveTtsProvider(style);
        AudioSynthesisRequest request = new(sentence, style?.Voice, style?.Speed,
            style?.Model, SpeechText.DetectLanguage(sentence), style?.Instruction);

        // 流式只对本地 audio.cpp 生效：指定了其它 Provider 必须走句子级（那里按 Provider 选）；
        // 同时只有选出的 provider 真支持流式（audio.cpp）才走它，不绕开设置里的服务与音色
        bool streamingAllowed = string.IsNullOrEmpty(style?.Provider) || style!.Provider == AudioCppProvider.LocalId;
        bool streamTried = false;
        if (_settings.TtsStreamingEnabled && _ttsStreamingSupported && streamingAllowed &&
            _synthesizerFactory(tts) is { } synth)
        {
            streamTried = true;
            try
            {
                AudioSynthesisResult result = await synth.SynthesizeStreamingAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                await using Stream audioStream = result.Audio;
                byte[] buffer = new byte[4096];
                byte[] carry = []; // 跨块残留的不完整 PCM 帧
                int channels = result.Channels == 2 ? 2 : 1;
                int frameBytes = 2 * channels;
                int read;
                bool firstPacket = true;
                bool sentenceNoted = false;
                while (true)
                {
                    // 首包用 firstPacketTimeout（卡住不发则回退句子级）；后续包用 idleTimeout
                    // （相邻 delta 间隔过长则放弃本句剩余，不回退重播——已入队的音频不能撤销）
                    ValueTask<int> readTask = audioStream.ReadAsync(buffer, cancellationToken);
                    int timeoutMs = firstPacket ? _settings.TtsFirstPacketTimeoutMs : _settings.TtsIdleTimeoutMs;
                    try
                    {
                        read = timeoutMs > 0
                            ? await readTask.AsTask().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken)
                                .ConfigureAwait(false)
                            : await readTask.ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // 首包超时由外层 catch 回退句子级；后续包超时只放弃本句剩余，避免重复播放
                        if (firstPacket) throw;
                        Log.Warning($"Realtime streaming TTS idle timeout, dropping rest of sentence.");
                        break;
                    }
                    if (read <= 0) break;
                    firstPacket = false;
                    if (gen != Volatile.Read(ref _generation)) return false;
                    byte[] chunk = new byte[carry.Length + read];
                    if (carry.Length > 0) Buffer.BlockCopy(carry, 0, chunk, 0, carry.Length);
                    Buffer.BlockCopy(buffer, 0, chunk, carry.Length, read);
                    int frames = chunk.Length / frameBytes;
                    if (frames > 0)
                    {
                        float[] samples = new float[frames];
                        PcmCodec.Pcm16LeToMono(chunk.AsSpan(0, frames * frameBytes), samples, channels);
                        _output.Enqueue(samples, result.SampleRateHz ?? 48000);
                        if (!sentenceNoted)
                        {
                            sentenceNoted = true;
                            NoteSpokenSentence(sentence);
                        }
                        NoteFirstPacket(gen);
                    }

                    int leftover = chunk.Length - frames * frameBytes;
                    carry = leftover == 0 ? [] : chunk.AsSpan(frames * frameBytes, leftover).ToArray();
                }
                return true;
            }
            catch (NotSupportedException)
            {
                _ttsStreamingSupported = false; // 确定性「不支持」才在本会话内不再试流式
            }
            catch (OperationCanceledException)
            {
                throw; // 抢话/打断取消不是降级信号，不能污染流式能力缓存
            }
            catch (Exception e)
            {
                // 其它异常/首包超时只回退本句，下次仍可用流式
                Log.Warning($"Realtime streaming TTS failed, fallback to sentence: {e.Message}");
            }
        }

        // 句子级回退：本地优先，允许时远程可回退（流式真的尝试过后失败/不支持时只提示一次）
        if (streamTried) NotifyOnce(ref _ttsFallbackNoted, Loc.Text(LangKey.RealtimeVoiceTtsFallback));
        try
        {
            AudioSynthesisResult result = await tts.SynthesizeAsync(request, cancellationToken).ConfigureAwait(false);
            await using Stream audioStream = result.Audio;
            using MemoryStream buffer = new();
            await audioStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            byte[] bytes = buffer.ToArray();
            if (result.Format == EAudioFormat.Pcm16)
                bytes = WavEncoder.WrapPcm16(bytes, result.SampleRateHz ?? 16000, 1);
            bool enqueued = await EnqueueDecodedAsync(bytes, gen, cancellationToken).ConfigureAwait(false);
            if (enqueued) NoteSpokenSentence(sentence);
            return enqueued;
        }
        catch (OperationCanceledException)
        {
            throw;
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

    // 把 WAV 字节解码为 mono float 入队（解码在 Core 的 WavDecoder，App 层只做入队）
    private Task<bool> EnqueueDecodedAsync(byte[] wavBytes, int gen, CancellationToken cancellationToken)
    {
        if (!WavDecoder.TryDecodeToFloat(wavBytes, out float[] mono, out int sampleRate))
        {
            Log.Warning("Realtime WAV decode failed: unsupported format.");
            return Task.FromResult(false);
        }
        if (gen == Volatile.Read(ref _generation))
        {
            _output!.Enqueue(mono, sampleRate);
            NoteFirstPacket(gen);
        }
        return Task.FromResult(true);
    }
}
