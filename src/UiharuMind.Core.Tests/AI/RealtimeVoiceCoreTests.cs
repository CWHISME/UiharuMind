using System.Buffers.Binary;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>实时语音 Core 纯逻辑：PCM 转换、话轮缓冲、分句游标、采样率转换、能量 VAD</summary>
public class RealtimeVoiceCoreTests
{
    [Fact]
    public void PcmCodec_RoundTrips_FloatAndPcm16()
    {
        float[] source = [0f, 0.5f, -0.5f, 1f, -1f];
        byte[] pcm = new byte[source.Length * 2];
        PcmCodec.FloatToPcm16Le(source, pcm);
        float[] back = new float[source.Length];
        PcmCodec.Pcm16LeToFloat(pcm, back);
        for (int i = 0; i < source.Length; i++)
            Assert.InRange(back[i], source[i] - 0.001f, source[i] + 0.001f);
    }

    [Fact]
    public void PcmCodec_Rms_IsCorrect()
    {
        float[] samples = [0.5f, -0.5f, 0.5f, -0.5f];
        Assert.Equal(0.5f, PcmCodec.Rms(samples), 3);
    }

    [Fact]
    public void PcmTurnBuffer_PreRoll_StartsTurnWithRecentAudio()
    {
        PcmTurnBuffer buffer = new(sampleRate: 16000, preRollMs: 100, maxUtteranceMs: 10_000);
        // 先喂 200 ms 静音（只有 pre-roll 会滚动保留最近 100 ms）
        byte[] silence = new byte[16000 / 100 * 2 * 20]; // 200 ms
        for (int i = 0; i < 20; i++) buffer.Append(silence.AsSpan(0, 640));
        buffer.BeginTurn();
        // 100 ms pre-roll = 3200 字节
        Assert.Equal(3200, buffer.CurrentTurnPcm.Length);
    }

    [Fact]
    public void PcmTurnBuffer_AccumulatesTurn_AndCapsAtMax()
    {
        PcmTurnBuffer buffer = new(sampleRate: 16000, preRollMs: 0, maxUtteranceMs: 1000);
        buffer.BeginTurn();
        byte[] chunk = new byte[640]; // 20 ms
        for (int i = 0; i < 60; i++) buffer.Append(chunk); // 1200 ms > 1000 上限
        Assert.True(buffer.IsFull);
        Assert.True(buffer.CurrentTurnPcm.Length <= 16000 * 2); // 1 s 的 PCM16
    }

    [Fact]
    public void PcmTurnBuffer_Reset_WithSeed_StartsNextTurn()
    {
        PcmTurnBuffer buffer = new(sampleRate: 16000, preRollMs: 0, maxUtteranceMs: 10_000);
        byte[] seed = new byte[1280];
        buffer.Reset(seed);
        Assert.Equal(seed.Length, buffer.CurrentTurnPcm.Length);
        buffer.Append(new byte[640]);
        Assert.Equal(seed.Length + 640, buffer.CurrentTurnPcm.Length);
    }

    [Fact]
    public void SpeechChunkCursor_OnlyEmitsCompleteSentences()
    {
        SpeechChunkCursor cursor = new();
        Assert.Empty(cursor.Read("今天天气不错", false)); // 没句末
        IReadOnlyList<string> chunks = cursor.Read("今天天气不错。明天再说。", false);
        // 复用 SpeechText.Split：短句并进同一段是既有语义，验证两句都被交出即可
        Assert.NotEmpty(chunks);
        Assert.Contains("今天天气不错", string.Concat(chunks));
        Assert.Contains("明天再说", string.Concat(chunks));
    }

    [Fact]
    public void SpeechChunkCursor_OnDone_EmitsRemainder()
    {
        SpeechChunkCursor cursor = new();
        Assert.Empty(cursor.Read("还有一点没写完", false));
        IReadOnlyList<string> chunks = cursor.Read("还有一点没写完", true);
        Assert.Single(chunks);
        Assert.Contains("还有一点没写完", chunks[0]);
    }

    [Fact]
    public void PcmFormatConverter_16kMono_To48kStereo()
    {
        float[] mono = new float[16000]; // 1 s
        Array.Fill(mono, 0.5f);
        float[] device = PcmFormatConverter.ToDevice(mono, 16000);
        Assert.Equal(48000 * 2, device.Length);
        Assert.All(device, x => Assert.Equal(0.5f, x, 3));
    }

    [Fact]
    public void PcmFormatConverter_Empty_returnsEmpty()
    {
        Assert.Empty(PcmFormatConverter.ToDevice([], 16000));
    }

    // P2#13：WavDecoder 与 WavEncoder 对称，单声道/多声道往返
    [Fact]
    public void WavDecoder_RoundTrips_MonoAndStereo()
    {
        float[] mono = [0f, 0.5f, -0.5f, 1f];
        byte[] wav = WavEncoder.Encode(mono, 16000, 1);
        Assert.True(WavDecoder.TryDecodeToFloat(wav, out float[] decoded, out int rate));
        Assert.Equal(16000, rate);
        Assert.Equal(mono.Length, decoded.Length);
        for (int i = 0; i < mono.Length; i++) Assert.InRange(decoded[i], mono[i] - 0.001f, mono[i] + 0.001f);

        float[] stereo = [0.2f, 0.4f, -0.2f, -0.4f];
        byte[] wav2 = WavEncoder.Encode(stereo, 48000, 2);
        Assert.True(WavDecoder.TryDecodeToFloat(wav2, out float[] dec2, out int rate2));
        Assert.Equal(48000, rate2);
        Assert.Equal(2, dec2.Length); // 4 交错采样 = 2 帧
    }

    [Fact]
    public void WavDecoder_RejectsNonWav()
    {
        Assert.False(WavDecoder.TryDecodeToFloat(new byte[] { 1, 2, 3 }, out _, out _));
    }

    // 打磨项：LogTurn 幂等——多个收尾路径都调，同一轮只打一次；新轮重置
    [Fact]
    public void Metrics_LogTurn_IsIdempotentPerTurn()
    {
        RealtimeVoiceMetrics metrics = new();
        metrics.BeginTurn(1);
        metrics.LogTurn();
        metrics.LogTurn();
        Assert.True(metrics.IsLogged);
        // 新轮重置后可再打
        metrics.BeginTurn(2);
        Assert.False(metrics.IsLogged);
        metrics.LogTurn();
        Assert.True(metrics.IsLogged);
    }

    // 打磨项：WavDecoder 的 data 块后面还有 chunk 时，不把后续 chunk 字节当音频
    [Fact]
    public void WavDecoder_DataChunk_DoesNotSwallowTrailingChunks()
    {
        byte[] wav = WavEncoder.Encode([0.1f, 0.2f], 16000, 1); // 44 头 + 4 字节音频
        // 在末尾追加一个合法 LIST chunk
        byte[] withTail = new byte[wav.Length + 12];
        wav.CopyTo(withTail, 0);
        System.Text.Encoding.ASCII.GetBytes("LIST").CopyTo(withTail, wav.Length);
        BinaryPrimitives.WriteInt32LittleEndian(withTail.AsSpan(wav.Length + 4), 4);
        System.Text.Encoding.ASCII.GetBytes("junk").CopyTo(withTail, wav.Length + 8);

        Assert.True(WavDecoder.TryDecodeToFloat(withTail, out float[] samples, out _));
        Assert.Equal(2, samples.Length); // 只取 data 的 2 个采样，不含 LIST 的 4 字节
    }

    // P0-新1：BeginTurn 重置指标；Note 必须在 BeginTurn 之后，否则分项被清空
    [Fact]
    public void Metrics_NoteAfterBeginTurn_KeepsValues()
    {
        RealtimeVoiceMetrics metrics = new();
        metrics.BeginTurn(7);
        metrics.Note(m => { m.CommitWaitMs = 120; m.AsrFinalMs = 80; });
        // 再开一轮应清空
        metrics.BeginTurn(8);
        // 重新记录（模拟 CommitAsync 的正确顺序：BeginTurn → Note）
        metrics.Note(m => { m.CommitWaitMs = 250; m.AsrFinalMs = 90; });
        Assert.Equal(8, metrics.Current.Generation);
        Assert.Equal(250, metrics.Current.CommitWaitMs);
        Assert.Equal(90, metrics.Current.AsrFinalMs);
    }

    [Fact]
    public async Task EnergyVadDetector_OnSpeechThenSilence_EmitsStartAndEnd()
    {
        EnergyVadDetector detector = new();
        Assert.True(detector.IsAvailable);
        await using IVadSession session = await detector.OpenAsync(new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100),
            CancellationToken.None);

        // 用 440 Hz 正弦模拟人声（1 秒），随后静音（1 秒）
        List<VadEvent> events = [];
        Task collect = Task.Run(async () =>
        {
            await foreach (VadEvent ev in session.Events) events.Add(ev);
        });

        byte[] voice = new byte[640];
        for (int frame = 0; frame < 50; frame++)
        {
            for (int i = 0; i < 320; i++)
            {
                short v = (short)(Math.Sin(2 * Math.PI * 440 * (frame * 320 + i) / 16000.0) * 12000);
                BinaryPrimitives.WriteInt16LittleEndian(voice.AsSpan(i * 2, 2), v);
            }
            await session.PushAsync(voice, CancellationToken.None);
        }
        byte[] silence = new byte[640];
        for (int frame = 0; frame < 50; frame++) await session.PushAsync(silence, CancellationToken.None);
        await session.CompleteAsync(CancellationToken.None);
        await collect.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(events, e => e.Kind == EVadEventKind.SpeechStarted);
        Assert.Contains(events, e => e.Kind == EVadEventKind.SpeechEnded);
    }

    // P0#3：说话中的单帧 voice 不清静音计数（要连续 ResumeSpeechMs 才算重新开口），
    // 静音边界不被“哼一声”一直推后
    [Fact]
    public async Task EnergyVadDetector_BriefVoiceDuringSilence_DoesNotResetSilence()
    {
        EnergyVadDetector detector = new();
        await using IVadSession session = await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 200), CancellationToken.None);

        List<VadEvent> events = [];
        using CancellationTokenSource cts = new();
        Task collect = Task.Run(async () =>
        {
            try
            {
                await foreach (VadEvent ev in session.Events.WithCancellation(cts.Token)) events.Add(ev);
            }
            catch (OperationCanceledException) { }
        });

        byte[] voice = VoiceFrame();
        for (int i = 0; i < 10; i++) await session.PushAsync(voice, CancellationToken.None); // 200 ms 起音
        byte[] silence = new byte[640];
        for (int i = 0; i < 6; i++) await session.PushAsync(silence, CancellationToken.None); // 120 ms 静音
        await session.PushAsync(voice, CancellationToken.None); // 20 ms 短促 voice：脏噪声，不算重新开口
        for (int i = 0; i < 4; i++) await session.PushAsync(silence, CancellationToken.None); // 静音累计 220 ms ≥ 200 ms
        await Task.Delay(50);
        cts.Cancel();
        await collect;

        Assert.Contains(events, e => e.Kind == EVadEventKind.SpeechStarted);
        Assert.Contains(events, e => e.Kind == EVadEventKind.SpeechEnded);
    }

    // 实时提交文本清洗：moss-transcribe 默认输出带说话人/时间戳标签，不能用这些去开会话
    [Fact]
    public void AudioTranscriptText_StripsSpeakerAndTimestampTags()
    {
        Assert.Equal("你好，今天天气不错", AudioTranscriptText.StripSpeakerTags("[0.00][S01] 你好，今天天气不错"));
        Assert.Equal("第一句。第二句。", AudioTranscriptText.StripSpeakerTags("[0.00][S01]第一句。[1.22][S02]第二句。[3.40]"));
        Assert.Equal("单人说一句话", AudioTranscriptText.StripSpeakerTags("[s1] 单人说一句话"));
        Assert.Equal("", AudioTranscriptText.StripSpeakerTags("[0.00][S01]"));
        Assert.Equal("", AudioTranscriptText.StripSpeakerTags(null));
    }

    [Fact]
    public void AudioTranscriptText_KeepsOrdinaryBrackets()
    {
        // 正文里的方括号引用不是标签，不能动
        Assert.Equal("见文档 [1] 与 [S] 部分", AudioTranscriptText.StripSpeakerTags("见文档 [1] 与 [S] 部分"));
        Assert.Equal("选项 [A] 不行", AudioTranscriptText.StripSpeakerTags("选项 [A] 不行"));
    }

    // 440 Hz 正弦的 20 ms 人声帧（PCM16LE）
    private static byte[] VoiceFrame()
    {
        byte[] frame = new byte[640];
        for (int i = 0; i < 320; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000.0) * 12000);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(i * 2, 2), value);
        }
        return frame;
    }
}
