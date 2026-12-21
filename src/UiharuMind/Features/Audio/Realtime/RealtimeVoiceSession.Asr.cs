using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 识别来源：live final 优先，超时/失败/空则用话轮 PCM 整段回退（PCM 由判停时快照给出，不碰泵的缓冲）。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private const int SegmentTranscribeTimeoutMs = 30_000; // 整段识别整条请求的上限（模型加载可能很慢）

    private RealtimeLiveAsrTurn? _asrTurn; // 泵独占：当前话轮的 live 识别

    // 泵线程（持 _turnGate）：话轮开始，后台开 live 识别；打开期间泵只看通道能不能塞进去
    private void StartLiveAsr()
    {
        if (_settings.AsrMode == ERealtimeAsrMode.Segment) return;
        IStreamingTranscriber? transcriber = _transcriberFactory();
        if (transcriber == null) return;
        ReadOnlyMemory<byte> preRoll = _turnBuffer.CurrentTurnPcm; // BeginTurn 后这里正好是 pre-roll
        _asrTurn = new RealtimeLiveAsrTurn(transcriber, preRoll, OnAsrPartial, _sessionCts.Token);
    }

    // 泵线程（持 _turnGate）：把这一块 PCM 投给 live 识别（不阻塞，满了丢并计数）
    private void FeedLiveAsr(byte[] pcm16)
    {
        if (_asrTurn == null) return;
        _asrTurn.TryPush(pcm16.AsSpan().ToArray());
    }

    private void OnAsrPartial(string text)
    {
        string cleaned = AudioTranscriptText.StripSpeakerTags(text);
        if (cleaned.Length > 0) _post(() => _onTranscript(cleaned));
    }

    // live 优先拿 final；失败/超时/空走整段回退。两条路的文本都要先把说话人/时间戳标签扒干净再拿去提交
    private async Task<string?> ResolveFinalAsync(RealtimeLiveAsrTurn? asrTurn, ReadOnlyMemory<byte> turnPcm,
        CancellationToken cancellationToken)
    {
        if (asrTurn != null && _settings.AsrMode != ERealtimeAsrMode.Segment)
        {
            string? final = await asrTurn
                .CompleteAsync(TimeSpan.FromMilliseconds(_settings.FinalTimeoutMs), cancellationToken)
                .ConfigureAwait(false);
            string cleanedFinal = AudioTranscriptText.StripSpeakerTags(final);
            if (cleanedFinal.Length > 0) return cleanedFinal;
        }
        // 本来要走 live 才提示降级；默认就是整段识别，不该报「已切回整段」
        if (_settings.AsrMode != ERealtimeAsrMode.Segment)
            NotifyOnce(ref _asrFallbackNoted, Loc.Text(LangKey.RealtimeVoiceAsrFallback));
        long fallbackStart = Environment.TickCount64;
        string? text = await TranscribeSegmentAsync(turnPcm, cancellationToken).ConfigureAwait(false);
        _metrics.Note(m => m.AsrFallbackMs = Environment.TickCount64 - fallbackStart);
        return text;
    }

    private async Task<string?> TranscribeSegmentAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
    {
        if (pcm.IsEmpty) return null;
        // 整段识别也可能卡在拉起引擎/加载模型上：给整条请求一个上限，超时按「没听清」收尾
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SegmentTranscribeTimeoutMs);
        try
        {
            byte[] wavBytes = WavEncoder.WrapPcm16(pcm.Span, 16000, 1);
            using MemoryStream wav = new(wavBytes);
            // 本地优先；本地缺 ASR 且允许远程回退时，用默认（可能是在线）provider
            IAudioProvider asr = _settings.ProviderScope == ERealtimeProviderScope.Local
                ? _router.Resolve(EAudioCapability.Asr, AudioCppProvider.LocalId)
                : _router.Resolve(EAudioCapability.Asr);
            AudioTranscriptionResult result = await asr.TranscribeAsync(
                new AudioTranscriptionRequest(wav, EAudioFormat.Wav), timeout.Token).ConfigureAwait(false);
            // 整段识别也会带 diarization 标签（[0.00][S01] 之类），字幕与提交都用洗过的文本
            string cleaned = AudioTranscriptText.StripSpeakerTags(result.Text);
            if (cleaned.Length == 0) return null;
            // 可选：整段回退先把识别文本推到字幕（只提示，不额外提交）
            if (_settings.PreviewTranscribeEnabled) _post(() => _onTranscript(cleaned));
            return cleaned;
        }
        catch (OperationCanceledException)
        {
            Log.Warning($"Realtime segment ASR cancelled or timed out after {SegmentTranscribeTimeoutMs} ms.");
            return null;
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime segment ASR failed: {e.Message}");
            return null;
        }
    }
}
