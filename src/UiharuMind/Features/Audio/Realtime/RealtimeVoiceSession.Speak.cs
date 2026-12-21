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
        bool firstAudio = false;
        try
        {
            await foreach (string sentence in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (gen != Volatile.Read(ref _generation)) return;
                if (string.IsNullOrWhiteSpace(sentence)) continue;

                bool ok = await SynthesizeAndEnqueueAsync(sentence, gen, cancellationToken).ConfigureAwait(false);
                if (!ok || gen != Volatile.Read(ref _generation)) return;
                if (!firstAudio)
                {
                    firstAudio = true;
                    SetState(ERealtimeVoiceState.Speaking);
                    // ttft 由 binding.FirstTokenArrived（LLM 首 token）记，这里只切状态，不再记 ttft
                }
            }

            if (gen != Volatile.Read(ref _generation)) return;
            if (_output != null) await _output.WaitDrainedAsync(cancellationToken).ConfigureAwait(false);
            if (gen != Volatile.Read(ref _generation)) return;
            await Task.Delay(_settings.ResumeListeningDelayMs, cancellationToken).ConfigureAwait(false);
            if (gen != Volatile.Read(ref _generation)) return;
            // 每轮播报收尾打一行结构化指标（方案 13.2）；只在代际仍有效时打，避免过期轮污染日志
            _metrics.LogTurn();
            SetState(ERealtimeVoiceState.Idle);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Warning($"Realtime speak failed: {e.Message}");
            if (gen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
        }
    }

    private long _turnStartTick; // 提交时刻，算 ttft

    // 流式优先、句子级回退；逐句串行，首包即入队
    private async Task<bool> SynthesizeAndEnqueueAsync(string sentence, int gen, CancellationToken cancellationToken)
    {
        if (_output == null) return false;
        SpeechStyle? style = _binding.ReplyStyle; // 角色声音；null 用 provider 默认
        AudioSynthesisRequest request = new(sentence, style?.Voice, style?.Speed,
            style?.Model, SpeechText.DetectLanguage(sentence), style?.Instruction);

        if (_settings.TtsStreamingEnabled && _ttsStreamingSupported && _synthesizerFactory() is { } synth)
        {
            try
            {
                AudioSynthesisResult result = await synth.SynthesizeStreamingAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                await using Stream audioStream = result.Audio;
                byte[] buffer = new byte[4096];
                int read;
                bool firstPacket = true;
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
                    float[] samples = new float[read / 2];
                    PcmCodec.Pcm16LeToFloat(buffer.AsMemory(0, read).Span, samples);
                    _output.Enqueue(samples, result.SampleRateHz ?? 48000);
                    NoteFirstPacket();
                }
                return true;
            }
            catch (NotSupportedException)
            {
                _ttsStreamingSupported = false; // 本会话内不再试流式
            }
            catch (Exception e)
            {
                Log.Warning($"Realtime streaming TTS failed, fallback to sentence: {e.Message}");
                _ttsStreamingSupported = false;
            }
        }

        // 句子级回退：本地优先，允许时远程可回退（流式不支持/失败时只提示一次）
        NotifyOnce(ref _ttsFallbackNoted, Loc.Text(LangKey.RealtimeVoiceTtsFallback));
        try
        {
            // 角色声音指定了 provider 就按 id 选（流式路径是 audio.cpp 专有，仅句子级回支持）
            IAudioProvider tts = !string.IsNullOrEmpty(style?.Provider)
                ? _router.Resolve(EAudioCapability.Tts, style!.Provider)
                : _settings.ProviderScope == ERealtimeProviderScope.Local
                    ? _router.Resolve(EAudioCapability.Tts, AudioCppProvider.LocalId)
                    : _router.Resolve(EAudioCapability.Tts);
            AudioSynthesisResult result = await tts.SynthesizeAsync(request, cancellationToken).ConfigureAwait(false);
            await using Stream audioStream = result.Audio;
            using MemoryStream buffer = new();
            await audioStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            byte[] bytes = buffer.ToArray();
            if (result.Format == EAudioFormat.Pcm16)
                bytes = WavEncoder.WrapPcm16(bytes, result.SampleRateHz ?? 16000, 1);
            return await EnqueueDecodedAsync(bytes, gen, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime sentence TTS failed: {e.Message}");
            return false;
        }
    }

    // 本轮首块 TTS 音频到达（流式首包或句子级的整句）：只记一次，tts_first_packet_ms 不再一直是 -1
    private void NoteFirstPacket()
    {
        if (_ttsFirstPacketNoted) return;
        _ttsFirstPacketNoted = true;
        _metrics.Note(m => m.TtsFirstPacketMs = Environment.TickCount64 - _turnStartTick);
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
            NoteFirstPacket();
        }
        return Task.FromResult(true);
    }
}
