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
    public void PcmCodec_StereoToMono_AveragesChannels_AndLeavesIncompleteFrame()
    {
        short[] interleaved = [100, 100, -200, -200, 300]; // 两帧完整双声道 + 1 个残留字节
        byte[] pcm = new byte[interleaved.Length * 2];
        for (int i = 0; i < interleaved.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), interleaved[i]);

        float[] mono = new float[4];
        int count = PcmCodec.Pcm16LeToMono(pcm, mono, 2);
        Assert.Equal(2, count);
        Assert.InRange(mono[0], 100 / 32767f - 0.001f, 100 / 32767f + 0.001f);
        Assert.InRange(mono[1], -200 / 32767f - 0.001f, -200 / 32767f + 0.001f);
    }

    [Fact]
    public void PcmCodec_StereoToMono_MixedChannelValuesAveragesLeftAndRight()
    {
        short[] interleaved = [200, 400, -300, 100]; // 两帧双声道
        byte[] pcm = new byte[interleaved.Length * 2];
        for (int i = 0; i < interleaved.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), interleaved[i]);

        float[] mono = new float[2];
        int count = PcmCodec.Pcm16LeToMono(pcm, mono, 2);
        Assert.Equal(2, count);
        Assert.InRange(mono[0], 300 / 32767f - 0.001f, 300 / 32767f + 0.001f);
        Assert.InRange(mono[1], -100 / 32767f - 0.001f, -100 / 32767f + 0.001f);
    }

    [Fact]
    public void PcmCodec_MonoToMono_IgnoresOddTrailingByte()
    {
        byte[] pcm = new byte[5]; // 2 个完整单声道采样 + 1 个残留字节
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), 1000);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2, 2), -1000);

        float[] mono = new float[4];
        int count = PcmCodec.Pcm16LeToMono(pcm, mono, 1);
        Assert.Equal(2, count);
        Assert.InRange(mono[0], 1000 / 32767f - 0.001f, 1000 / 32767f + 0.001f);
        Assert.InRange(mono[1], -1000 / 32767f - 0.001f, -1000 / 32767f + 0.001f);
    }

    [Fact]
    public void AudioSynthesisResult_ChannelsDefaultsToMono()
    {
        using MemoryStream stream = new();
        AudioSynthesisResult result = new(stream, EAudioFormat.Pcm16, 48000);
        Assert.Equal(1, result.Channels);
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

    // 实时读句的首句上限更短（40）：只有整条回复的第一段用短上限，后续段回默认的 60
    [Fact]
    public void SpeechChunkCursor_ShorterFirstChunk_OnlyAffectsFirstPiece()
    {
        string group = string.Concat(Enumerable.Repeat("一二三四五六七八。", 5)); // 45 字
        Assert.Single(new SpeechChunkCursor().Read(group, false)); // 朗读口径（60）是一整段

        SpeechChunkCursor realtime = new(firstChunkLength: 40);
        IReadOnlyList<string> first = realtime.Read(group, false);
        Assert.Equal(2, first.Count);
        Assert.True(first[0].Length <= 40);
        Assert.Equal(group, string.Concat(first));

        // 同一批文字接着读（第二段）：仍按默认首段上限 60，不把每句都切碎
        IReadOnlyList<string> second = realtime.Read(group + group, false);
        Assert.Single(second);
        Assert.Equal(group, second[0]);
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

    // 全双工播放设备是 48 kHz 单声道：单声道版本按源采样率插值到目标采样率
    [Fact]
    public void PcmFormatConverter_ToMono_Upsamples16kTo48k()
    {
        float[] mono = new float[16000]; // 1 s
        Array.Fill(mono, 0.5f);
        float[] device = PcmFormatConverter.ToMono(mono, 16000, 48000);
        Assert.Equal(48000, device.Length);
        Assert.All(device, x => Assert.Equal(0.5f, x, 3));
    }

    [Fact]
    public void PcmFormatConverter_ToMono_SameRate_IsCopy_AndEmptyIsEmpty()
    {
        float[] mono = [0.1f, -0.2f, 0.3f];
        float[] same = PcmFormatConverter.ToMono(mono, 48000, 48000);
        Assert.Equal(mono, same);
        Assert.Empty(PcmFormatConverter.ToMono([], 16000, 48000));
    }

    // 全双工采集侧 48 kHz → 16 kHz：每 3 个源采样取均值，末尾不足一组丢弃
    [Fact]
    public void PcmFormatConverter_DownsampleMono_48kTo16k_AveragesGroups()
    {
        float[] source = [0f, 0.3f, 0.6f, 0.9f, 0.6f, 0.3f]; // 两组
        float[] destination = new float[2];
        int written = PcmFormatConverter.DownsampleMono(source, 3, destination);
        Assert.Equal(2, written);
        Assert.Equal(0.3f, destination[0], 4);
        Assert.Equal(0.6f, destination[1], 4);
    }

    [Fact]
    public void PcmFormatConverter_DownsampleMono_IgnoresIncompleteTail()
    {
        float[] source = [1f, 1f, 1f, 0.5f, 0.5f]; // 一组 + 2 个残留
        float[] destination = new float[2];
        int written = PcmFormatConverter.DownsampleMono(source, 3, destination);
        Assert.Equal(1, written);
        Assert.Equal(1f, destination[0], 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => PcmFormatConverter.DownsampleMono(source, 0, destination));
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
        byte[] silence = new byte[640];
        for (int i = 0; i < 15; i++) await session.PushAsync(silence, CancellationToken.None); // 开流预热 300 ms
        for (int i = 0; i < 10; i++) await session.PushAsync(voice, CancellationToken.None); // 200 ms 起音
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

    // 自定义频率/振幅的 20 ms 正弦帧；rms ≈ amplitude / √2。440 Hz 落在人声频段，100 Hz 落在其下
    private static byte[] SineFrame(double frequency, double amplitude)
    {
        byte[] frame = new byte[640];
        for (int i = 0; i < 320; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * frequency * i / 16000.0) * amplitude);
            BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(i * 2, 2), value);
        }
        return frame;
    }

    private static async Task PushFramesAsync(IVadSession session, byte[] frame, int count)
    {
        for (int i = 0; i < count; i++) await session.PushAsync(frame, CancellationToken.None);
    }

    // 后台把会话事件收进列表，退出作用域时收尾（事件由 PushAsync 同步写出，读到即止）
    private sealed class EventSink : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<VadEvent> _events = [];
        private readonly Task _collect;

        public EventSink(IVadSession session)
        {
            _collect = Task.Run(async () =>
            {
                try
                {
                    await foreach (VadEvent ev in session.Events.WithCancellation(_cts.Token)) _events.Add(ev);
                }
                catch (OperationCanceledException) { }
            });
        }

        public int Count(EVadEventKind kind) => _events.Count(e => e.Kind == kind);

        public void Dispose()
        {
            _cts.Cancel();
            try { _collect.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            _cts.Dispose();
        }
    }

    // 开流预热：设备刚打开时的瞬态（人声频段内的响帧）不算起音——
    // 真机上报过的「没人说话就发了一句 Yeah. Yeah.」就是它：开流 pop 起了一轮，拿近乎静音的音频去识别
    [Fact]
    public async Task EnergyVadDetector_Warmup_IgnoresDeviceOpenTransient()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, SineFrame(440, 8000), 15); // 预热 300 ms 全是响帧
        await PushFramesAsync(session, new byte[640], 10);
        await Task.Delay(50);
        Assert.Equal(0, sink.Count(EVadEventKind.SpeechStarted));

        // 预热过去之后，真说话照常点亮
        await PushFramesAsync(session, SineFrame(440, 8000), 10);
        await Task.Delay(50);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 说话中途语音帧/非语音帧交替（每 200 ms 一个非语音帧）：未确认的语音帧不能算进静音，
    // 否则会在一秒内凑到 MinSilenceMs 提前发 SpeechEnded；纯静音仍按 MinSilenceMs 结束
    [Fact]
    public async Task EnergyVadDetector_FlickeringVoiceAndSilence_DoesNotEndSpeechEarly()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 400, ResumeSpeechMs: 350), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(440, 8000), 10); // 200 ms 起音
        Assert.True(session.IsSpeaking);

        for (int round = 0; round < 5; round++)
        {
            await PushFramesAsync(session, new byte[640], 1); // 20 ms 非语音
            await PushFramesAsync(session, SineFrame(440, 8000), 10); // 200 ms 语音（不足 ResumeSpeechMs）
        }
        await Task.Delay(30);
        Assert.True(session.IsSpeaking, "交替抖动被提前判停了");
        Assert.Equal(0, sink.Count(EVadEventKind.SpeechEnded));

        await PushFramesAsync(session, new byte[640], 25); // 500 ms 纯静音 ≥ 400 ms
        await Task.Delay(30);
        Assert.False(session.IsSpeaking);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechEnded));
    }

    // 会话诊断串：App 在无 VAD 事件时定期打出，能看出是 speaking 卡住还是门限抬高
    [Fact]
    public async Task EnergyVadDetector_DescribeState_ReportsGateAndSpeaking()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 400), CancellationToken.None);

        await PushFramesAsync(session, new byte[640], 15);
        string idle = session.DescribeState();
        Assert.Contains("speaking=False", idle);
        Assert.Contains("gate=", idle);
        Assert.Contains("noise_floor=", idle);

        await PushFramesAsync(session, SineFrame(440, 8000), 10);
        Assert.Contains("speaking=True", session.DescribeState());
    }

    // 低电平麦克风（实测轻说 rms 300–500 PCM16）默认参数下要能起音：
    // 启动门限封顶 400、底噪上抬只用 200 余量，不再被旧值 350/600 挡在门外
    [Theory]
    [InlineData(424, 150)] // rms ≈ 300
    [InlineData(500, 150)] // rms ≈ 354
    [InlineData(600, 150)] // rms ≈ 424
    public async Task EnergyVadDetector_LightSpeech_StartsAtDefaultMinSpeech(double amplitude, int minSpeechMs)
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: minSpeechMs, MinSilenceMs: 400), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热：安静开流
        await PushFramesAsync(session, SineFrame(440, amplitude), 8); // 160 ms ≥ 150 ms
        await Task.Delay(50);

        Assert.Equal(1, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 开流预热后的低频环境噪声（人声频段外）仍不能点亮话轮
    [Fact]
    public async Task EnergyVadDetector_LowFrequencyNoise_DoesNotStart()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 150, MinSilenceMs: 400), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(100, 800), 60); // 1.2 s 低频噪声（rms ≈ 565 但在人声频段外）
        await Task.Delay(50);

        Assert.Equal(0, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 还没听过人声时：门限跟着底噪抬（不再裸用绝对门限），只比底噪响一点的轻声不该点亮话轮
    [Fact]
    public async Task EnergyVadDetector_BeforeAnySpeech_GateFollowsNoiseFloor()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热：安静开流
        // 1 s 环境底噪（rms ≈ 180，人声频段外）：底噪学到它，门限抬到 180 + 350
        await PushFramesAsync(session, SineFrame(100, 254), 50);
        Assert.True(session.NoiseFloorPcm16 > 100, $"底噪没学到：{session.NoiseFloorPcm16}");
        // 只比底噪响一点的轻声（rms ≈ 250）：裸用 200 的绝对门限时这里会被点亮
        await PushFramesAsync(session, SineFrame(440, 354), 10);
        await Task.Delay(50);
        Assert.Equal(0, sink.Count(EVadEventKind.SpeechStarted));

        // 正常音量（rms ≈ 1414）照常点亮
        await PushFramesAsync(session, SineFrame(440, 2000), 10);
        await Task.Delay(50);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 还没听过人声时门限封顶在 3 倍绝对门限：底噪很大也不至于一上来就把人声全挡在门外
    [Fact]
    public async Task EnergyVadDetector_BeforeAnySpeech_GateIsCappedAtStartupCeiling()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热
        // 底噪被非语音帧一路顶到 500+（rms ≈ 330 再 rms ≈ 550）：没有封顶时门限会到 550 + 660 = 1210
        await PushFramesAsync(session, SineFrame(100, 467), 60);
        await PushFramesAsync(session, SineFrame(100, 778), 60);
        Assert.True(session.NoiseFloorPcm16 > 400, $"底噪没抬起来：{session.NoiseFloorPcm16}");

        // 正常人声（rms ≈ 1131）必须还能点亮
        await PushFramesAsync(session, SineFrame(440, 1600), 10);
        await Task.Delay(50);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 开口期间冻结底噪：轻声句尾不能被写成底噪，否则门限越抬越高
    [Fact]
    public async Task EnergyVadDetector_WhileSpeaking_NoiseFloorIsFrozen()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);

        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(440, 8000), 10); // 200 ms 起音（rms ≈ 5657）
        Assert.True(session.IsSpeaking);
        float floorWhileIdle = session.NoiseFloorPcm16;

        // 说话中喂 4 帧非语音（rms ≈ 900，不足 MinSilenceMs 不会收尾）：底噪必须一字不动
        await PushFramesAsync(session, SineFrame(100, 1272), 4);
        Assert.True(session.IsSpeaking);
        Assert.Equal(floorWhileIdle, session.NoiseFloorPcm16);

        // 静音 100 ms 收尾；回到非语音状态后同样的帧才参与底噪
        await PushFramesAsync(session, new byte[640], 6);
        Assert.False(session.IsSpeaking);
        await PushFramesAsync(session, SineFrame(100, 254), 20);
        Assert.True(session.NoiseFloorPcm16 > floorWhileIdle);
    }

    // 自适应门限有封顶：不得高过「听过的最轻声 × 0.8」，否则同一句轻声说话第二遍就听不到了
    [Fact]
    public async Task EnergyVadDetector_AdaptiveGate_NeverExceedsQuietestSpeech()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        // 第一轮：轻声（rms ≈ 424），听完留作封顶依据
        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(440, 600), 8);
        await PushFramesAsync(session, new byte[640], 6);
        await Task.Delay(50);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechStarted));
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechEnded));

        // 底噪被非语音帧顶到 300+：没有封顶时门限会到 300 + 360 = 660，比刚才的人声还高
        await PushFramesAsync(session, SineFrame(100, 467), 120); // rms ≈ 330
        Assert.True(session.NoiseFloorPcm16 > 300, $"底噪没抬起来：{session.NoiseFloorPcm16}");

        // 同样的轻声说话必须还能起音
        await PushFramesAsync(session, SineFrame(440, 600), 8);
        await Task.Delay(50);
        Assert.Equal(2, sink.Count(EVadEventKind.SpeechStarted));
    }

    // 开口后门限打 0.65 折：句尾轻声（比常态门限低一点）仍算语音，不被切成静音
    [Fact]
    public async Task EnergyVadDetector_QuietTailWhileSpeaking_StaysVoice()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        // 第一轮轻声（rms ≈ 424）定下封顶：常态门限 424 × 0.8 ≈ 339，开口后 ≈ 220
        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(440, 600), 8);
        await PushFramesAsync(session, new byte[640], 6);
        await Task.Delay(50);

        // 第二轮：rms ≈ 500 起音，随后句尾降到 rms ≈ 250（高于 220 低于 339）
        await PushFramesAsync(session, SineFrame(440, 707), 6);
        Assert.True(session.IsSpeaking);
        await PushFramesAsync(session, SineFrame(440, 354), 10); // 200 ms > MinSilenceMs
        Assert.True(session.IsSpeaking, "句尾轻声被当成静音收尾了（开口后门限没打折？）");
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechEnded));
    }

    // TailNoiseFactor 取桌面值 0.18：比峰值低一个量级的尾音按噪声收尾，不拖着话轮
    [Fact]
    public async Task EnergyVadDetector_TailBelowPeakRatio_EndsSpeech()
    {
        EnergyVadDetector detector = new();
        await using EnergyVadSession session = (EnergyVadSession)await detector.OpenAsync(
            new VadOptions(MinSpeechMs: 100, MinSilenceMs: 100), CancellationToken.None);
        using EventSink sink = new(session);

        await PushFramesAsync(session, new byte[640], 15); // 预热
        await PushFramesAsync(session, SineFrame(440, 8000), 8); // 峰值 rms ≈ 5657，尾音门限 ≈ 1018
        Assert.True(session.IsSpeaking);

        // rms ≈ 600 的尾音（0.106 峰值）：旧值 0.10 会算语音，桌面值 0.18 算噪声
        await PushFramesAsync(session, SineFrame(440, 849), 6);
        await Task.Delay(50);
        Assert.False(session.IsSpeaking);
        Assert.Equal(1, sink.Count(EVadEventKind.SpeechEnded));
    }
}
