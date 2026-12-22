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
/// 整段回退下可选「预览识别」：Listening 中按节拍识别话轮尾部，只更新字幕、不提交。
/// </summary>
internal sealed partial class RealtimeVoiceSession
{
    private const int SegmentTranscribeTimeoutMs = 30_000; // 整段识别整条请求的上限（模型加载可能很慢）
    private const int Pcm16BytesPerMs = 16000 / 1000 * 2; // 16 kHz 单声道 PCM16：每毫秒 32 字节
    private const int PreviewIntervalMs = 1200; // 预览识别节拍（方案 7.5）
    private const int PreviewTailMs = 6000; // 只识别当前话轮尾部这么长
    private const int PreviewMinMs = 600; // 太短识别没意义，白占 ASR 锁
    private const int PreviewDrainWaitMs = 500; // 提交时等预览退出上限：超时也不挡最终识别

    private RealtimeLiveAsrTurn? _asrTurn; // 泵独占：当前话轮的 live 识别
    private Task? _previewTask; // 泵独占：在跑的预览识别（同一时刻只一个）
    private CancellationTokenSource? _previewCts; // 泵独占：本话轮的预览取消源，提交/清话轮时撤掉
    private int _previewBlocks; // 泵独占：距上次预览的块数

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

    // 泵线程（持 _turnGate）：预览识别节拍。只对整段回退且开了开关时跑，只更字幕、绝不提交
    private void TickPreview()
    {
        if (!_settings.PreviewTranscribeEnabled || _settings.AsrMode != ERealtimeAsrMode.Segment) return;
        _previewBlocks++;
        if (_previewBlocks * BlockMs < PreviewIntervalMs) return;
        _previewBlocks = 0;
        if (_previewTask is { IsCompleted: false }) return; // 上一个还没回来就不叠
        if (_previewCts == null) return;
        ReadOnlyMemory<byte> turn = _turnBuffer.CurrentTurnPcm;
        if (turn.Length < PreviewMinMs * Pcm16BytesPerMs) return;
        int maxBytes = PreviewTailMs * Pcm16BytesPerMs;
        ReadOnlyMemory<byte> tail = turn.Length > maxBytes ? turn[^maxBytes..] : turn;
        int gen = Volatile.Read(ref _generation);
        CancellationToken token = _previewCts.Token;
        _previewTask = Task.Run(() => PreviewTranscribeAsync(gen, tail, token));
    }

    private async Task PreviewTranscribeAsync(int gen, ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
    {
        string? text = await TranscribePcmAsync(pcm, cancellationToken, quiet: true).ConfigureAwait(false);
        if (string.IsNullOrEmpty(text) || gen != Volatile.Read(ref _generation)) return;
        if (_state != ERealtimeVoiceState.Listening) return; // 已提交/已打断：迟到的预览不能盖掉字幕
        _post(() => _onTranscript(text!));
    }

    // 提交时撤掉在跑的预览（泵线程持 _turnGate 调用），返回要等的任务：最终识别等它退出再发
    private Task? CancelPreview()
    {
        _previewCts?.Cancel();
        _previewCts = null;
        _previewBlocks = 0;
        Task? preview = _previewTask;
        _previewTask = null;
        return preview;
    }

    // 预览与最终识别串行：等预览退出（已取消，正常很快），超时也不挡最终识别
    private static async Task AwaitPreviewAsync(Task? preview)
    {
        if (preview == null) return;
        try
        {
            await preview.WaitAsync(TimeSpan.FromMilliseconds(PreviewDrainWaitMs)).ConfigureAwait(false);
        }
        catch (Exception) { /* 取消/超时/失败都不影响最终识别 */ }
    }

    // live 优先拿 final；失败/超时/空走整段回退。两条路的文本都要先把说话人/时间戳标签扒干净再拿去提交。
    // 回退耗时一并交回：调用方要等 BeginTurn（清指标）之后才能记，直接在这里 Note 会被清掉
    private async Task<(string? Text, long FallbackMs)> ResolveFinalAsync(RealtimeLiveAsrTurn? asrTurn,
        ReadOnlyMemory<byte> turnPcm, CancellationToken cancellationToken)
    {
        if (asrTurn != null && _settings.AsrMode != ERealtimeAsrMode.Segment)
        {
            string? final = await asrTurn
                .CompleteAsync(TimeSpan.FromMilliseconds(_settings.FinalTimeoutMs), cancellationToken)
                .ConfigureAwait(false);
            string cleanedFinal = AudioTranscriptText.StripSpeakerTags(final);
            if (cleanedFinal.Length > 0) return (cleanedFinal, -1);
        }
        // 本来要走 live 才提示降级；默认就是整段识别，不该报「已切回整段」
        if (_settings.AsrMode != ERealtimeAsrMode.Segment)
            NotifyOnce(ref _asrFallbackNoted, Loc.Text(LangKey.RealtimeVoiceAsrFallback));
        long fallbackStart = Environment.TickCount64;
        string? text = await TranscribePcmAsync(turnPcm, cancellationToken).ConfigureAwait(false);
        return (text, Environment.TickCount64 - fallbackStart);
    }

    // 一段 PCM 的整段识别（WAV 打包 → provider）；整条请求有上限，超时按「没听清」收尾
    // forceLocal 用于 M3 抢话复核：固定走本地 provider，不走远程回退
    private async Task<string?> TranscribePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken,
        bool quiet = false, bool forceLocal = false)
    {
        if (pcm.IsEmpty) return null;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SegmentTranscribeTimeoutMs);
        try
        {
            byte[] wavBytes = WavEncoder.WrapPcm16(pcm.Span, 16000, 1);
            using MemoryStream wav = new(wavBytes);
            // 本地优先；本地缺 ASR 且允许远程回退时，用默认（可能是在线）provider
            IAudioProvider asr = forceLocal || _settings.ProviderScope == ERealtimeProviderScope.Local
                ? _router.Resolve(EAudioCapability.Asr, AudioCppProvider.LocalId)
                : _router.Resolve(EAudioCapability.Asr);
            AudioTranscriptionResult result = await asr.TranscribeAsync(
                new AudioTranscriptionRequest(wav, EAudioFormat.Wav), timeout.Token).ConfigureAwait(false);
            // 整段识别也会带 diarization 标签（[0.00][S01] 之类），字幕与提交都用洗过的文本
            string cleaned = AudioTranscriptText.StripSpeakerTags(result.Text);
            return cleaned.Length == 0 ? null : cleaned;
        }
        catch (OperationCanceledException)
        {
            // 预览被提交撤掉是常态，不刷日志
            if (!quiet) Log.Warning($"Realtime segment ASR cancelled or timed out after {SegmentTranscribeTimeoutMs} ms.");
            return null;
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime segment ASR failed: {e.Message}");
            return null;
        }
    }
}
