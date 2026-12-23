using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Audio;
using UiharuMind.App.Tests.TestDoubles;

namespace UiharuMind.App.Tests.AI;

/// <summary>
/// 实时会话状态机（不碰真实设备/UI 线程）：用假采集推帧、假 VAD 推事件、假 ASR 给 final，
/// 验证唯一提交、generation 丢弃过期、判停边界与手动提交、Stop 不取消轮、打断清理。
/// </summary>
public class RealtimeVoiceSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private sealed class Harness
    {
        public FakeAudioCapture Capture { get; } = new();
        public FakeAudioOutput Output { get; } = new();
        public FakeStreamingAudioPlayer Player { get; }
        public FakeFullDuplexAudioFactory FullDuplex { get; } = new(); // 默认失败：老用例继续走分离的回退路径
        public FakeVadDetector Vad { get; }
        public FakeStreamingTranscriber Transcriber { get; } = new();
        public FakeStreamingAudioSynthesizer Synth { get; } = new();
        public FakeRealtimeBinding Binding { get; } = new();
        public RealtimeVoiceSettingConfig Settings { get; } = new();

        /// <summary>全局朗读语速（角色没设语速时实时语音跟它）</summary>
        public float GlobalSpeed { get; set; } = 1f;

        /// <summary>语义判停假件；启动会话时取（null 表示本机无模型，走纯文本规则）</summary>
        public ISemanticTurnDetector? Semantic { get; set; }
        public FakeAudioProvider FallbackProvider { get; } = new() { TranscribedText = "测试识别" };
        public TaskCompletionSource<ERealtimeVoiceState> StateChanged { get; private set; } = NewTcs();
        public List<ERealtimeVoiceState> States { get; } = [];

        /// <summary>状态序列快照（失败提示用；后台线程会并发追加）</summary>
        public ERealtimeVoiceState[] StateSnapshot()
        {
            lock (States) return [.. States];
        }
        private ERealtimeVoiceState _current = ERealtimeVoiceState.Idle;
        private int _levelCount;
        private readonly List<string> _transcripts = [];
        public ERealtimeVoiceState SessionState() => _current;

        /// <summary>收到过的字幕（听到/已发送/没听清）</summary>
        public IReadOnlyList<string> Transcripts
        {
            get { lock (_transcripts) return _transcripts.ToArray(); }
        }

        /// <summary>电平回调次数：泵还在吃帧就会一直涨（用于看泵有没有被堵死）</summary>
        public int LevelCount => Volatile.Read(ref _levelCount);

        public RealtimeVoiceSession Session { get; }

        public AudioRouter Router { get; }

        public Harness(params bool[] vadScript) : this(vadScript, AudioSettingConfig.Current,
            AudioServiceSettingConfig.Current)
        {
        }

        public Harness(bool[] vadScript, AudioSettingConfig audioSettings, AudioServiceSettingConfig services)
        {
            Player = new FakeStreamingAudioPlayer(Output);
            Vad = new FakeVadDetector(vadScript);
            Router = new AudioRouter(() => FallbackProvider, audioSettings, services,
                _ => FallbackProvider, hasLocal: (_, _) => true);
            Settings.UtteranceJoinGapMs = 0; // 老用例保持「静音到点即提交」；组装用例自己设窗口
            Session = new RealtimeVoiceSession(
                Capture, Player, FullDuplex, Router, () => Vad, () => Transcriber, provider => provider.IsLocal ? Synth : null,
                Settings, () => GlobalSpeed, Binding, action => action(),
                OnState, _ => Interlocked.Increment(ref _levelCount), OnTranscript, () => Semantic);
        }

        private void OnTranscript(string text)
        {
            lock (_transcripts) _transcripts.Add(text);
        }

        private void OnState(ERealtimeVoiceState state)
        {
            _current = state;
            lock (States) States.Add(state);
            StateChanged.TrySetResult(state);
        }

        public Task<ERealtimeVoiceState> WaitForStateAsync(ERealtimeVoiceState state)
        {
            lock (States)
            {
                if (States.Contains(state)) return Task.FromResult(state);
            }
            StateChanged = NewTcs();
            return StateChanged.Task;
        }

        /// <summary>实际在用的采集：全双工打开成功时走全双工那一侧，否则走分离的回退路径</summary>
        public FakeAudioCapture ActiveCapture => Settings.AecEnabled && !FullDuplex.Fail
            ? FullDuplex.Duplex.Capture
            : Capture;

        public async Task PushSilenceFramesAsync(int count)
        {
            float[] frame = new float[320]; // 20 ms
            for (int i = 0; i < count; i++)
            {
                ActiveCapture.Push(frame);
                // 让 VAD 事件消费任务有机会处理这一帧推入的事件（模拟 20 ms 音频节奏）
                await Task.Delay(1);
            }
        }

        private static TaskCompletionSource<ERealtimeVoiceState> NewTcs() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task StartAsync_OpensDeviceAndCapture_GoesIdle()
    {
        Harness h = new();
        await h.Session.StartAsync(CancellationToken.None);
        Assert.Equal(1, h.Player.OpenCount);
        Assert.Equal(1, h.Capture.StartCount);
        Assert.True(h.Capture.IsCapturing);
        Assert.Equal(ERealtimeVoiceState.Idle, h.SessionState());
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task SpeechStart_ThenBoundary_CommitsOnce()
    {
        // 脚本：第一帧 SpeechStarted，第二帧 SpeechEnded。默认走整段识别，这里手动开 live 验 final 路径
        Harness h = new(true, false);
        h.Settings.AsrMode = ERealtimeAsrMode.Auto;
        await h.Session.StartAsync(CancellationToken.None);

        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        // 等边界后的累计静音触发提交
        await PushUntilSubmittedAsync(h, 1);
        await h.Binding.Submitted.WaitAsync(Timeout);

        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal("测试识别", h.Binding.SubmittedTexts[0]);
        Assert.Equal(1, h.Transcriber.LastSession!.CompleteCount);
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task ManualCommit_OnListening_SubmitsImmediately()
    {
        Harness h = new(true); // 只起音，不给边界
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(4);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        await h.Session.RequestCommitAsync();
        await h.Binding.Submitted.WaitAsync(Timeout);

        Assert.Single(h.Binding.SubmittedTexts);
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task MaxUtterance_HardCommitsEvenWithoutBoundary()
    {
        Harness h = new(true); // 起音但永不 SpeechEnded
        h.Settings.VadMaxSpeechMs = 200; // 10 帧即触顶
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(4);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        await h.PushSilenceFramesAsync(20); // 超过硬上限
        await h.Binding.Submitted.WaitAsync(Timeout);
        Assert.Single(h.Binding.SubmittedTexts);
        await h.Session.StopAsync();
    }

    /// <summary>
    /// 连续两轮：第一轮说完自动提交并播回报后回到 Idle，第二轮说话应能再次自动提交。
    /// 用户反馈「第一次自动发送了，后面再没反应」，这里定住状态机能否进入第二轮。
    /// </summary>
    [Fact]
    public async Task TwoConsecutiveTurns_BothAutoCommit()
    {
        Harness h = new(); // 空脚本，用 EmitSpeech 精确控制两轮
        await h.Session.StartAsync(CancellationToken.None);

        // 第一轮：起音 → 静音边界 → 推帧判停提交
        h.Vad.LastSession!.EmitSpeech(true);
        await h.PushSilenceFramesAsync(2);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 1);

        // 等播报收尾回到 Idle（第二个 Idle，StartAsync 时已有一个）
        using CancellationTokenSource idleCts = new(Timeout);
        while (h.States.Count(s => s == ERealtimeVoiceState.Idle) < 2 && !idleCts.IsCancellationRequested)
            await Task.Delay(5);
        Assert.True(h.States.Count(s => s == ERealtimeVoiceState.Idle) >= 2,
            $"第一轮未回到 Idle，状态序列 [{string.Join(",", h.StateSnapshot())}]");

        // 第二轮：再起音 → 静音边界 → 判停提交
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20); // 让 ConsumeVadAsync 处理起音事件
        await h.PushSilenceFramesAsync(2);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 2);

        Assert.Equal(2, h.Binding.SubmittedTexts.Count);
        await h.Session.StopAsync();
    }

    private static async Task PushUntilSubmittedAsync(Harness h, int count)
    {
        using CancellationTokenSource cts = new(Timeout);
        while (h.Binding.SubmittedTexts.Count < count && !cts.IsCancellationRequested)
        {
            await h.PushSilenceFramesAsync(1);
        }
        Assert.True(h.Binding.SubmittedTexts.Count >= count,
            $"等待第 {count} 次提交超时，实际 {h.Binding.SubmittedTexts.Count} 次；状态序列 [{string.Join(",", h.StateSnapshot())}]；VAD 推送 {h.Vad.LastSession?.PushCount} 帧");
    }

    /// <summary>
    /// P0：提交挂起不返回（真实环境是整轮 Agent：LLM 流 + 工具 + 审批）时，泵也不能被堵住——
    /// 电平回调要继续来、VAD 还要继续吃帧。
    /// </summary>
    [Fact]
    public async Task SubmitHangs_PumpKeepsConsumingAudio()
    {
        Harness h = new(true, false);
        h.Binding.HoldSubmit = true;
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.Binding.Submitted.WaitAsync(Timeout);
        await h.WaitForStateAsync(ERealtimeVoiceState.Thinking).WaitAsync(Timeout);

        int before = h.LevelCount;
        for (int i = 0; i < 3; i++)
        {
            await h.PushSilenceFramesAsync(1);
            await Task.Delay(70); // 电平回调 50 ms 节流，至少跨过一个节拍
        }
        Assert.True(h.LevelCount > before, $"泵被挂起的提交堵死：电平回调没再来（{before} → {h.LevelCount}）");

        h.Binding.ReleaseSubmit();
        await h.Session.StopAsync();
    }

    /// <summary>
    /// P0：VAD 永不出 SpeechEnded 时，静音看门狗按连续低电平块兜底判停提交（不必等 20 s 硬超时）。
    /// </summary>
    [Fact]
    public async Task VadNeverEnds_SilenceWatchdog_Commits()
    {
        Harness h = new(); // 空脚本：只手动起音，永不 SpeechEnded
        h.Settings.VadWatchdogSilenceMs = 200; // 10 块
        await h.Session.StartAsync(CancellationToken.None);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20); // 让 ConsumeVadAsync 把事件转到泵的队列
        await h.PushSilenceFramesAsync(2);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        await PushUntilSubmittedAsync(h, 1);

        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal("测试识别", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task StopAsync_DoesNotCancelAgentTurn()
    {
        Harness h = new(true);
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(4);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        await h.Session.StopAsync();

        // 退出不调 binding.InterruptTurnAsync（不取消 Agent 轮），只停采集并释放输出
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(1, h.Capture.StopCount);
        Assert.False(h.Output.IsOpen);
        Assert.Empty(h.Binding.SubmittedTexts);
    }

    [Fact]
    public async Task Interrupt_WhileThinking_ClearsOutputAndCancelsTurn()
    {
        Harness h = new(true, false);
        h.Binding.ReplyChunks = ["一句回复"];
        h.Binding.HoldReply = true; // 让回复读取卡住，状态停在 Thinking
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.Binding.Submitted.WaitAsync(Timeout);
        await h.WaitForStateAsync(ERealtimeVoiceState.Thinking).WaitAsync(Timeout);

        await h.Session.RequestInterruptAsync();
        await h.WaitForStateAsync(ERealtimeVoiceState.Idle).WaitAsync(Timeout);

        Assert.Equal(1, h.Binding.InterruptCount);
        Assert.True(h.Output.ClearCount >= 1);
        h.Binding.ReleaseReply();
    }

    /// <summary>
    /// M2 可选：整段回退下开启预览识别，Listening 期间按节拍把话轮尾部的识别结果只推到字幕，不提交
    /// </summary>
    [Fact]
    public async Task PreviewTranscribe_PushesCaption_WithoutCommitting()
    {
        Harness h = new(true); // 只起音，话轮一直开着
        h.Settings.PreviewTranscribeEnabled = true;
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(4);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        // 共 65 块 = 1300 ms：越过预览节拍（1200 ms）但还没到静音看门狗（1500 ms）
        await h.PushSilenceFramesAsync(61);
        using CancellationTokenSource cts = new(Timeout);
        while (h.Transcripts.Count == 0 && !cts.IsCancellationRequested) await Task.Delay(10);

        Assert.Contains("测试识别", h.Transcripts);
        Assert.Empty(h.Binding.SubmittedTexts);
        Assert.Equal(ERealtimeVoiceState.Listening, h.SessionState());
        await h.Session.StopAsync();
    }

    /// <summary>看门狗电平阈值要低于真实轻说话电平：连续 2 s 轻说（RMS 0.01）不能被当静音提交</summary>
    [Fact]
    public async Task LowLevelSpeech_OverWatchdogDuration_IsNotTreatedAsSilence()
    {
        Harness h = new(); // 手动起音，永不 SpeechEnded
        await h.Session.StartAsync(CancellationToken.None);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        float[] frame = new float[320];
        Array.Fill(frame, 0.01f);
        for (int i = 0; i < 100; i++) // 2 s 音频 > 1.5 s 看门狗
        {
            h.Capture.Push(frame);
            await Task.Delay(1);
        }
        await Task.Delay(60);

        Assert.Equal(ERealtimeVoiceState.Listening, h.SessionState());
        Assert.Empty(h.Binding.SubmittedTexts);
        await h.Session.StopAsync();
    }

    // ---- M3 语音抢话（耳机模式）----

    private static async Task<Harness> EnterSpeakingAsync(string replyText, Action<Harness>? configure = null)
    {
        Harness h = new(true, false);
        h.FallbackProvider.TranscribedText = "测试识别";
        h.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones;
        h.Binding.ReplyChunks = [replyText];
        h.Binding.HoldChunksAfterFirst = true; // 钉在 Speaking 且本轮句段未读完（避开队尾 drain 保护窗）
        configure?.Invoke(h);
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);
        await h.PushSilenceFramesAsync(10); // 越过首块 150 ms 保护窗
        return h;
    }

    // AEC 生效（全双工假实现跑成功）+ ButtonOnly（外放）进入 Speaking 的入口
    private static async Task<Harness> EnterSpeakingWithAecAsync(string replyText, Action<Harness>? configure = null)
    {
        Harness h = new(true, false);
        h.FullDuplex.Fail = false;
        h.FallbackProvider.TranscribedText = "测试识别";
        h.Binding.ReplyChunks = [replyText];
        h.Binding.HoldChunksAfterFirst = true;
        configure?.Invoke(h);
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);
        await h.PushSilenceFramesAsync(10);
        return h;
    }

    private static async Task PushUntilAsync(Harness h, Func<bool> condition, string message)
    {
        using CancellationTokenSource cts = new(Timeout);
        while (!condition() && !cts.IsCancellationRequested) await h.PushSilenceFramesAsync(1);
        Assert.True(condition(), message);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        using CancellationTokenSource cts = new(Timeout);
        while (!condition() && !cts.IsCancellationRequested) await Task.Delay(5);
        Assert.True(condition(), message);
    }

    private static int TranscribeCount(Harness h)
    {
        lock (h.FallbackProvider.Transcriptions) return h.FallbackProvider.Transcriptions.Count;
    }

    [Fact]
    public async Task BargeIn_TrueSpeech_InterruptsAndStartsNewListeningTurn()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20); // 让 VAD 事件转到泵的队列
        await h.PushSilenceFramesAsync(26); // 确认窗 500 ms

        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Listening,
            $"真抢话未打断或未回 Listening，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.True(h.Output.ClearCount >= 1);
        Assert.Contains("等一下停下", h.Transcripts);

        // 新话轮带着候选 PCM 继续跑：静音边界后能提交
        h.FallbackProvider.TranscribedText = "新话轮识别";
        h.Vad.LastSession.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 2);
        Assert.Equal("新话轮识别", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task BargeIn_EchoOverlap_DoesNotInterrupt()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "今天天气真不错"; // 自己的 TTS 被识别回来

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");
        await Task.Delay(60); // 等复核回写判定
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        Assert.Empty(h.Binding.SubmittedTexts.Skip(1));
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Theory]
    [InlineData("嗯嗯")]
    [InlineData("好的")]
    [InlineData("咳")] // 归一化不足两字，咳嗽/碰麦
    public async Task BargeIn_FillerOrTooShort_DoesNotInterruptOrCommit(string heard)
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = heard;

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");
        await Task.Delay(60);
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        Assert.Single(h.Binding.SubmittedTexts); // 不提交新话轮
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task BargeIn_GuardWindow_DoesNotJudge()
    {
        // 一进 Speaking（首块刚入队）就起音：落在 150 ms 保护窗内，不建候选、不送复核
        Harness h = new(true, false);
        h.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones;
        h.Binding.ReplyChunks = ["今天天气真不错"];
        h.Binding.HoldChunksAfterFirst = true;
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);

        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "等一下停下";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(30);
        await Task.Delay(60);

        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(before, TranscribeCount(h));
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task BargeIn_ConfirmWindowTooShort_NoCandidate()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(10); // 200 ms < 500 ms
        h.Vad.LastSession.EmitSpeech(false);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2); // 让 SpeechEnded 被泵消费并丢弃候选
        await Task.Delay(60);

        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(before, TranscribeCount(h));
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task BargeIn_WhileThinking_InterruptsAndStartsNewTurn()
    {
        Harness h = new(true, false);
        h.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones;
        h.Binding.ReplyChunks = ["今天天气真不错"];
        h.Binding.HoldReply = true; // 钉在 Thinking
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.Binding.Submitted.WaitAsync(Timeout);
        await h.WaitForStateAsync(ERealtimeVoiceState.Thinking).WaitAsync(Timeout);

        h.FallbackProvider.TranscribedText = "先别说了";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Listening,
            $"Thinking 期抢话未打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.True(h.Output.ClearCount >= 1);
        Assert.Contains("先别说了", h.Transcripts);
        h.Binding.ReleaseReply();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task BargeIn_FastMode_SkipsReview()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInFastMode = true);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "今天天气真不错"; // 若走复核会被判回声

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => h.Binding.InterruptCount == 1, "极速打断未生效");
        Assert.Equal(before, TranscribeCount(h)); // 没送复核
        Assert.True(h.Output.ClearCount >= 1);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task ButtonOnly_Default_DoesNotBargeIn()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(30);
        await Task.Delay(60);

        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(before, TranscribeCount(h));
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        Assert.Single(h.Binding.SubmittedTexts);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    // ---- 评审回修（P0 / P1）----

    /// <summary>P0：TTS 单句失败后必须回 Idle，不能把状态卡在 Thinking/Speaking</summary>
    [Fact]
    public async Task TtsSentenceFailure_ReturnsToIdle()
    {
        Harness h = new(true, false);
        h.Binding.ReplyChunks = ["你好"];
        h.Synth.Error = new NotSupportedException("no streaming");
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Thinking).WaitAsync(Timeout);
        h.FallbackProvider.Error = new InvalidOperationException("tts down");

        await WaitUntilAsync(() => h.States.Count(s => s == ERealtimeVoiceState.Idle) >= 2,
            $"TTS 失败后未回 Idle，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Equal(ERealtimeVoiceState.Idle, h.SessionState());
        await h.Session.StopAsync();
    }

    /// <summary>P1-1：首块音频一入队就切 Speaking（不等整句流式合成读完），保护窗才从入队算起</summary>
    [Fact]
    public async Task Speaking_StartsOnFirstAudioEnqueue()
    {
        Harness h = new(true, false);
        h.Binding.ReplyChunks = ["你好"];
        h.Synth.HoldAfterFirstChunk = true; // 首包已读出，但整句还没读完
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);

        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        Assert.Equal(1, h.Output.EnqueueCount); // 仅首包就已入队并切态
        h.Synth.ReleaseFirstChunk();
        await h.Session.StopAsync();
    }

    /// <summary>角色没设语速时实时语音跟全局朗读语速（SpeechStyle.Speed 的契约）</summary>
    [Fact]
    public async Task GlobalSpeed_AppliesWhenStyleHasNone()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错", x => x.GlobalSpeed = 1.5f);

        Assert.Equal(1.5f, h.Synth.Requests[0].Speed); // 请求里已解析出生效语速
        Assert.Equal(1.5f, h.Output.LastPlaybackSpeed); // 残差交到播放端
    }

    /// <summary>角色自己的语速优先于全局</summary>
    [Fact]
    public async Task StyleSpeed_OverridesGlobalSpeed()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错", x =>
        {
            x.GlobalSpeed = 1.5f;
            x.Binding.ReplyStyle = new SpeechStyle { Speed = 0.8f };
        });

        Assert.Equal(0.8f, h.Synth.Requests[0].Speed);
        Assert.Equal(0.8f, h.Output.LastPlaybackSpeed);
    }

    /// <summary>P1-2：抢话/打断取消不能永久关掉流式 TTS，也不该弹降级提示</summary>
    [Fact]
    public async Task CancellationDuringStreaming_DoesNotDisableStreaming()
    {
        Harness h = new(true, false);
        h.Binding.ReplyChunks = ["第一句"];
        h.Synth.Hold = true;
        List<string> notices = [];
        h.Session.Notice += notices.Add;
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Thinking).WaitAsync(Timeout);
        await WaitUntilAsync(() => h.Synth.CallCount == 1, "流式合成未被调用");

        await h.Session.RequestInterruptAsync();
        await WaitUntilAsync(() => h.SessionState() == ERealtimeVoiceState.Idle, "打断后未回 Idle");
        Assert.DoesNotContain(notices, n => n.Contains("整句") || n.Contains("回退"));

        h.Synth.Hold = false;
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 2);
        await WaitUntilAsync(() => h.Synth.CallCount >= 2, "取消后下一轮未再走流式");
        await h.Session.StopAsync();
    }

    /// <summary>P1-3：候选作废（如句段读完进 drain 保护窗）时，在途复核请求要取消，不占 ASR 锁</summary>
    [Fact]
    public async Task BargeIn_CandidateInvalidated_CancelsReviewTranscription()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");
        h.FallbackProvider.TranscriptionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);
        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");

        h.Binding.ReleaseChunks(); // 句段读完 → drain 保护窗 → 候选被作废
        await WaitUntilAsync(() => h.FallbackProvider.TranscriptionCancelledCount == 1,
            "候选作废后复核请求未被取消");
        Assert.Equal(0, h.Binding.InterruptCount);
        await h.Session.StopAsync();
    }

    /// <summary>P1-4：角色指定了非本地 Provider 时不能走流式（会把远程音色传给本地模型），要走句子级</summary>
    [Fact]
    public async Task RemoteProviderStyle_UsesSentenceLevelTts()
    {
        Harness h = new(true, false);
        h.Binding.ReplyStyle = new SpeechStyle { Provider = "service:Edge", Voice = "edge-voice" };
        h.Binding.ReplyChunks = ["你好"];
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);

        await WaitUntilAsync(() => h.FallbackProvider.Requests.Count > 0, "未走句子级合成");
        Assert.Equal(0, h.Synth.CallCount);
        Assert.Equal("edge-voice", h.FallbackProvider.Requests[0].Voice);
        await h.Session.StopAsync();
    }

    /// <summary>P1-5：抢话清理 await 期间 VAD 才结束的，新话轮要知道已说完，不必等看门狗</summary>
    [Fact]
    public async Task BargeIn_SpeechEndedDuringInterruptAwait_CommitsWithoutWatchdog()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x =>
            {
                x.Settings.VadWatchdogSilenceMs = 100_000; // 只靠 commitPending 才能及时提交
                x.Binding.HoldInterrupt = true;
            });
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1, "抢话确认未进入清理");

        // 清理卡在 InterruptTurnAsync 时 VAD 才报 SpeechEnded
        h.Vad.LastSession.EmitSpeech(false);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2);
        h.FallbackProvider.TranscribedText = "新话轮识别";
        h.Binding.ReleaseInterrupt();
        await WaitUntilAsync(() => h.SessionState() == ERealtimeVoiceState.Listening, "未回 Listening");

        await PushUntilSubmittedAsync(h, 2);
        Assert.Equal("新话轮识别", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    // ---- 以文字为准 + 话语组装（join 窗口）----

    /// <summary>结构闭合的文本：识别完立即提交，不进 join 窗口</summary>
    [Fact]
    public async Task Utterance_ClosedText_SubmitsImmediately()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "测试识别吗？";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 1);
        Assert.Equal("测试识别吗？", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    /// <summary>未闭合文本进 join 窗口：窗口内没再说话，到点提交已有文本</summary>
    [Fact]
    public async Task Utterance_OpenText_EntersJoinWindow_ThenCommitsOnTimeout()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 200; // 10 块
        h.FallbackProvider.TranscribedText = "你可以先查一下当";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            $"未进入 join 窗口，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Empty(h.Binding.SubmittedTexts);

        await h.PushSilenceFramesAsync(12); // 超过 200 ms 窗口
        await WaitUntilAsync(() => h.Binding.SubmittedTexts.Count == 1, "join 窗口到点未提交");
        Assert.Equal("你可以先查一下当", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    /// <summary>陈述/祈使句（带终止标点无意问信号）：立即提交，不再等 3 秒组装窗</summary>
    [Fact]
    public async Task Utterance_StatementText_SubmitsImmediately()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "把灯关了。";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilSubmittedAsync(h, 1);
        Assert.Equal("把灯关了。", h.Binding.SubmittedTexts[0]);
        Assert.Equal(1, h.States.Count(s => s == ERealtimeVoiceState.Listening)); // 没进 join 窗口重开 Listening
        await h.Session.StopAsync();
    }

    /// <summary>无标点且无强续说信号：短确认窗（默认 700ms）后就提交，不等 3000ms</summary>
    [Fact]
    public async Task Utterance_IncompleteText_UsesShortConfirmWindow()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "你可以先查一下当";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            "未进入短确认窗");

        await h.PushSilenceFramesAsync(25); // 500ms：还不到 700ms
        Assert.Empty(h.Binding.SubmittedTexts);
        await h.PushSilenceFramesAsync(20); // 累计 900ms：应已提交
        await WaitUntilAsync(() => h.Binding.SubmittedTexts.Count == 1, "短确认窗到点未提交");
        Assert.Equal("你可以先查一下当", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    /// <summary>语义模型判完成：无标点短句也立即提交</summary>
    [Fact]
    public async Task Utterance_SemanticComplete_SubmitsIncompleteTextImmediately()
    {
        Harness h = new(true, false)
        {
            Semantic = new FakeSemanticTurnDetector(new SemanticTurnResult(true, 0.9))
        };
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "帮我查下天气";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilSubmittedAsync(h, 1);
        Assert.Equal("帮我查下天气", h.Binding.SubmittedTexts[0]);
        Assert.Equal(1, h.States.Count(s => s == ERealtimeVoiceState.Listening));
        await h.Session.StopAsync();
    }

    /// <summary>语义模型有把握判未完成：带终止标点的陈述也只给短回接窗（默认 400ms），不立即提交</summary>
    [Fact]
    public async Task Utterance_SemanticIncomplete_DelaysStatementIntoShortWindow()
    {
        Harness h = new(true, false)
        {
            Semantic = new FakeSemanticTurnDetector(new SemanticTurnResult(false, 0.05))
        };
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "那你先把它。";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            "语义判未完成未进入回接窗");
        Assert.Empty(h.Binding.SubmittedTexts);

        await h.PushSilenceFramesAsync(30); // 600ms > 400ms 回接窗
        await WaitUntilAsync(() => h.Binding.SubmittedTexts.Count == 1, "回接窗到点未提交");
        Assert.Equal("那你先把它。", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    /// <summary>未闭合进窗口后用户再开口：前后两段 PCM 拼成同一话轮，重新识别后提交合并文本</summary>
    [Fact]
    public async Task Utterance_NewSpeechInJoinWindow_MergesAndSubmits()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "你可以先查一下当";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            $"未进入 join 窗口，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Empty(h.Binding.SubmittedTexts);

        // 窗口内继续说话，说完后给出闭合的合并文本
        h.FallbackProvider.TranscribedText = "你可以先查一下当前版本吗？";
        h.Vad.LastSession.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2);
        h.Vad.LastSession.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 1);

        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal("你可以先查一下当前版本吗？", h.Binding.SubmittedTexts[0]);
        lock (h.FallbackProvider.Transcriptions)
        {
            Assert.Equal(2, h.FallbackProvider.Transcriptions.Count);
            // 第二次识别覆盖合并后的 PCM（含上一段），字节数更大
            Assert.True(h.FallbackProvider.Transcriptions[1].Length > h.FallbackProvider.Transcriptions[0].Length);
        }
        await h.Session.StopAsync();
    }

    /// <summary>噪声/附和词不提交也不提示；空文本维持「没听清」</summary>
    [Theory]
    [InlineData("嗯嗯")]
    [InlineData("咳")]
    public async Task Utterance_NoiseOrAck_DroppedWithoutSubmit(string text)
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = text;
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Idle) >= 2,
            $"噪声/附和词未回 Idle，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Empty(h.Binding.SubmittedTexts);
        Assert.DoesNotContain(h.Transcripts, t => t.Contains("已发送"));
        await h.Session.StopAsync();
    }

    [Fact]
    public async Task Utterance_EmptyText_StillNotHeard()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);

        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Idle) >= 2,
            $"空识别未回 Idle，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Empty(h.Binding.SubmittedTexts);
        Assert.Contains(h.Transcripts, t => t.Contains("没听清"));
        await h.Session.StopAsync();
    }

    /// <summary>20 s 硬上限：未闭合文本也不会无限挂着，到点直接提交</summary>
    [Fact]
    public async Task Utterance_HardMaxSpeech_StillSubmitsOpenText()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.Settings.VadMaxSpeechMs = 400; // 20 块
        h.FallbackProvider.TranscribedText = "你可以先查一下当";
        await h.Session.StartAsync(CancellationToken.None);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(2);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await h.PushSilenceFramesAsync(30);

        await h.Binding.Submitted.WaitAsync(Timeout);
        Assert.Equal("你可以先查一下当", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    // ---- 强行发送（按一下听写按钮）与 ButtonOnly 忙态候选 ----

    /// <summary>Listening 强行发送：跳过闭合判定/join 窗口，立即提交</summary>
    [Fact]
    public async Task ForceSend_Listening_SubmitsImmediatelySkippingJoin()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "你可以先查一下当"; // 未闭合
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);

        await h.Session.RequestForceSendAsync();
        await h.Binding.Submitted.WaitAsync(Timeout);
        Assert.Equal("你可以先查一下当", h.Binding.SubmittedTexts[0]);
        Assert.Equal(1, h.States.Count(s => s == ERealtimeVoiceState.Listening)); // 没进 join 窗口重开 Listening
        await h.Session.StopAsync();
    }

    /// <summary>join 窗口内强行发送：直接提交已有文本，不等窗口到点</summary>
    [Fact]
    public async Task ForceSend_InJoinWindow_CommitsPendingTextImmediately()
    {
        Harness h = new(true, false);
        h.Settings.UtteranceJoinGapMs = 3000;
        h.FallbackProvider.TranscribedText = "你可以先查一下当";
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        h.Vad.LastSession!.EmitSpeech(false);
        await PushUntilAsync(h, () => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            "未进入 join 窗口");
        Assert.Empty(h.Binding.SubmittedTexts);

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.SubmittedTexts.Count == 1, "join 窗口强行发送未提交");
        Assert.Equal("你可以先查一下当", h.Binding.SubmittedTexts[0]);
        await h.Session.StopAsync();
    }

    /// <summary>ButtonOnly 且 AEC 未生效：忙态强发只纯打断、不收集候选不提交（半双工）</summary>
    [Fact]
    public async Task ForceSend_Speaking_ButtonOnly_OnlyInterruptsWithoutCandidate()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int transcribeBefore = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "新话轮识别。";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(10); // ButtonOnly 不再收集候选

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            $"ButtonOnly 忙态强发未只打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal(transcribeBefore, TranscribeCount(h)); // 没有候选复核/提交识别
        Assert.True(h.Output.ClearCount >= 1);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>VoiceWithHeadphones 忙态强发：候选复核通过后打断并提交新话轮</summary>
    [Fact]
    public async Task ForceSend_Speaking_VoiceWithHeadphonesCandidate_InterruptsAndSubmits()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones);
        h.FallbackProvider.TranscribedText = "新话轮识别。";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(6); // 确认窗未到但已有候选音频

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.Binding.SubmittedTexts.Count == 2,
            $"VoiceWithHeadphones 忙态强发未完成，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Equal("新话轮识别。", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>Speaking 无候选：只打断回 Idle，不提交</summary>
    [Fact]
    public async Task ForceSend_SpeakingWithoutCandidate_OnlyInterrupts()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错");

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            "无候选强行发送未回到 Idle");
        Assert.Single(h.Binding.SubmittedTexts);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>ButtonOnly 且 AEC 未生效：忙态不收集候选：VAD 再起音也不累积，强发只打断不提交</summary>
    [Fact]
    public async Task ButtonOnly_BusySpeechNotCollected_ForceSendOnlyInterrupts()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int transcribeBefore = TranscribeCount(h);

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(8);
        h.Vad.LastSession.EmitSpeech(false);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(20);
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());

        h.Vad.LastSession.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(8);
        h.FallbackProvider.TranscribedText = "两段合并。";

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            $"ButtonOnly 忙态强发未只打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal(transcribeBefore, TranscribeCount(h));
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>忙态候选识别出来只是附和/过短：不提交，只打断</summary>
    [Fact]
    public async Task ForceSend_SpeakingCandidateTooShort_DoesNotSubmit()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(10);
        h.FallbackProvider.TranscribedText = "嗯";

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            $"候选过短时未只打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Single(h.Binding.SubmittedTexts);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>播报结束回 Idle 时 VAD 还在说话：ButtonOnly 且 AEC 未生效时不再从候选接续，直接回 Idle 等下一次起音</summary>
    [Fact]
    public async Task ReplyEnds_WhileVadSpeaking_ButtonOnly_ReturnsIdle()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(12); // ButtonOnly 不收集
        h.FallbackProvider.TranscribedText = "播报中说的话。";

        h.Binding.ReleaseChunks();
        await WaitUntilAsync(() => h.States.Count(s => s == ERealtimeVoiceState.Idle) >= 2,
            $"播报结束未回 Idle，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        await Task.Delay(80);

        Assert.Equal(1, h.States.Count(s => s == ERealtimeVoiceState.Listening)); // 不从候选起新话轮
        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal(ERealtimeVoiceState.Idle, h.SessionState());
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    // ---- AEC 生效：候选可用（强发/收尾接续），自动打断仍只认耳机档 ----

    /// <summary>AEC 生效 + ButtonOnly（外放）：忙态照常收候选，但不自动打断/复核；强发时用上候选</summary>
    [Fact]
    public async Task Aec_ButtonOnly_BusySpeech_CollectsCandidate_ButDoesNotAutoInterrupt()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(30); // 600 ms > 确认窗 500 ms：若会自动打断早已触发
        await Task.Delay(60);

        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(before, TranscribeCount(h)); // 没送复核
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());

        // 候选确实收集到了：强行发送能带上它复核并提交
        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.Binding.SubmittedTexts.Count == 2,
            $"AEC 下忙态强发未带上候选提交，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Equal("等一下停下", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + 耳机档：用户显式开了语音打断，忙态仍自动确认/复核打断并 seed 新话轮</summary>
    [Fact]
    public async Task Aec_VoiceWithHeadphones_BusySpeech_InterruptsAndStartsNewListeningTurn()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones);
        h.FallbackProvider.TranscribedText = "等一下停下";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26); // 确认窗 500 ms

        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Listening,
            $"AEC + 耳机档真抢话未打断或未回 Listening，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.True(h.FullDuplex.Duplex.Output.ClearCount >= 1);
        Assert.Contains("等一下停下", h.Transcripts);

        // 新话轮带着候选 PCM 继续跑
        h.FallbackProvider.TranscribedText = "新话轮识别";
        h.Vad.LastSession.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 2);
        Assert.Equal("新话轮识别", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + 耳机档：候选是回声（与在播文本重叠）→ 复核拒绝，不打断</summary>
    [Fact]
    public async Task Aec_VoiceWithHeadphones_BusySpeech_EchoOverlap_DoesNotInterrupt()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "今天天气真不错";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");
        await Task.Delay(60);
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        Assert.Single(h.Binding.SubmittedTexts);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>复核：ASR 把回声吐成纯拉丁乱串（跨语种幻觉）→ 判回声，不打断</summary>
    [Fact]
    public async Task Aec_VoiceWithHeadphones_CrossLanguageHallucination_DoesNotInterrupt()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "When the last one day out.";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");
        await Task.Delay(60);
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>复核：带错字的回声（逐字不同但容错相似度高）→ 判回声，不打断</summary>
    [Fact]
    public async Task Aec_VoiceWithHeadphones_FuzzyEcho_DoesNotInterrupt()
    {
        Harness h = await EnterSpeakingWithAecAsync("你说得对，我确实有工具，不过查天气得先知道你在哪儿呀",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones);
        int before = TranscribeCount(h);
        h.FallbackProvider.TranscribedText = "嗯，你说的对。嗯。";

        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => TranscribeCount(h) > before, "复核 ASR 未被触发");
        await Task.Delay(60);
        Assert.Equal(0, h.Binding.InterruptCount);
        Assert.Equal(ERealtimeVoiceState.Speaking, h.SessionState());
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + ButtonOnly：忙态强发带候选 → 复核通过 → 打断并提交新话轮</summary>
    [Fact]
    public async Task Aec_ButtonOnly_ForceSendWithCandidate_ReviewsAndSubmits()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        h.FallbackProvider.TranscribedText = "新话轮识别。";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(6); // 确认窗未到但已有候选音频

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.Binding.SubmittedTexts.Count == 2,
            $"AEC 下忙态强发未完成，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Equal("新话轮识别。", h.Binding.SubmittedTexts[1]);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + ButtonOnly：忙态强发候选是回声 → 退化为纯打断，不提交</summary>
    [Fact]
    public async Task Aec_ButtonOnly_ForceSendEchoCandidate_FallsBackToInterruptOnly()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(6);
        h.FallbackProvider.TranscribedText = "今天天气真不错"; // 回声

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            $"回声候选强发未退化为纯打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Single(h.Binding.SubmittedTexts);
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + ButtonOnly：播报结束 VAD 还在说话 → 复核通过后从候选接续回 Listening</summary>
    [Fact]
    public async Task Aec_ButtonOnly_ReplyEnds_WhileVadSpeaking_ResumesFromCandidate()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(8); // 确认窗未到（160 ms < 500 ms），候选留在缓冲里
        h.FallbackProvider.TranscribedText = "播报中说的话。";

        h.Binding.ReleaseChunks();
        await WaitUntilAsync(() => h.States.Count(s => s == ERealtimeVoiceState.Listening) >= 2,
            $"播报结束未从候选接续回 Listening，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Equal(ERealtimeVoiceState.Listening, h.SessionState());
        Assert.Equal(0, h.Binding.InterruptCount); // 播报已自然结束，接续不需要再打断一轮

        // 接续的新话轮能正常判停提交
        h.Vad.LastSession.EmitSpeech(false);
        await PushUntilSubmittedAsync(h, 2);
        Assert.Equal("播报中说的话。", h.Binding.SubmittedTexts[1]);
        await h.Session.StopAsync();
    }

    /// <summary>AEC 生效 + ButtonOnly：播报收尾候选是回声 → 复核拒绝，留在 Idle</summary>
    [Fact]
    public async Task Aec_ButtonOnly_ReplyEnds_WhileVadSpeaking_EchoCandidateStaysIdle()
    {
        Harness h = await EnterSpeakingWithAecAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int before = TranscribeCount(h);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(8);
        h.FallbackProvider.TranscribedText = "今天天气真不错"; // 回声

        h.Binding.ReleaseChunks();
        await WaitUntilAsync(() => TranscribeCount(h) > before, "播报收尾的候选复核未被触发");
        await Task.Delay(80);
        Assert.Equal(1, h.States.Count(s => s == ERealtimeVoiceState.Listening)); // 不接续
        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal(ERealtimeVoiceState.Idle, h.SessionState());
        await h.Session.StopAsync();
    }

    /// <summary>
    /// 队尾保护按播放排空判断：句段已读完（_replyChunksDone=true）但待播还长时，仍要正常收集候选并可抢话
    /// （流式合成比播放快，长回复后半程不能因「句段读完」就不判）
    /// </summary>
    [Fact]
    public async Task BargeIn_ReplyChunksDone_ButLongBacklog_StillJudges()
    {
        Harness h = new(true, false);
        h.Settings.BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones;
        h.Binding.ReplyChunks = ["今天天气真不错"];
        h.Output.Backlog = TimeSpan.FromSeconds(10); // 队列里还有很久要播
        h.Output.DrainGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);
        await h.PushSilenceFramesAsync(6); // 越过保护窗；句段已读完，进入等排空
        await WaitUntilAsync(() => h.Output.WaitDrainedCalled, "句段读完未进入等排空");
        await h.PushSilenceFramesAsync(2);

        h.FallbackProvider.TranscribedText = "等一下停下";
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(26);

        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Listening,
            $"句段读完但待播还长时未继续判抢话，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        h.Output.DrainGate.TrySetResult();
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    // ---- 流式 TTS 双声道修复 ----

    private static async Task SubmitAndWaitForSpeechAsync(Harness h)
    {
        await h.Session.StartAsync(CancellationToken.None);
        await h.PushSilenceFramesAsync(4);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await h.Session.RequestCommitAsync();
        using CancellationTokenSource cts = new(Timeout);
        while (h.Output.EnqueueCount == 0 && !cts.IsCancellationRequested) await Task.Delay(10);
        Assert.True(h.Output.EnqueueCount > 0, "回复音频没有入队");
    }

    /// <summary>
    /// audio.cpp 流式 TTS 输出双声道交错 PCM：按单声道连续解码会音高降八度 + 时长翻倍
    /// </summary>
    [Fact]
    public async Task StreamingTts_StereoPcm_EnqueuesMonoFrames_AndPassesConfiguredVoice()
    {
        Harness h = new(true);
        h.Synth.Channels = 2;
        h.Binding.ReplyStyle = new SpeechStyle { Voice = "设置的音色" };
        h.Binding.ReplyChunks = ["一句回复"];
        await SubmitAndWaitForSpeechAsync(h);

        // 假合成回 1280 字节 = 320 个双声道帧，按单声道解会入队 640 个采样
        Assert.Equal(320, h.Output.TotalSamplesEnqueued);
        Assert.Equal("设置的音色", Assert.Single(h.Synth.Requests).Voice);
        await h.Session.StopAsync();
    }

    /// <summary>
    /// 默认 TTS 配成在线服务（带自己的音色）时，不能被本地流式绕开：走句子级用配置的服务合成
    /// </summary>
    [Fact]
    public async Task ConfiguredOnlineTts_UsesItsProvider_InsteadOfLocalStreaming()
    {
        AudioServiceSettingConfig services = new();
        services.Services.Add(new AudioServiceInfo
        {
            Name = "Online", Task = EAudioCapability.Tts,
            Endpoint = "https://example.invalid/v1", ModelId = "tts-1"
        });
        AudioSettingConfig audio = new() { PreferredTtsProviderId = "service:Online" };
        Harness h = new([true], audio, services);
        h.FallbackProvider.IsLocal = false; // 在线 provider 不支持 audio.cpp 的流式扩展
        h.Binding.ReplyChunks = ["一句回复"];
        await SubmitAndWaitForSpeechAsync(h);

        Assert.Empty(h.Synth.Requests);
        Assert.Single(h.FallbackProvider.Requests);
        await h.Session.StopAsync();
    }

    // ---- ButtonOnly 忙态候选的回声复核 ----

    /// <summary>ButtonOnly 忙态强发不收集候选也不复核（原回声用例按新半双工语义验证只打断）</summary>
    [Fact]
    public async Task ForceSend_SpeakingCandidateEcho_OnlyInterrupts()
    {
        Harness h = await EnterSpeakingAsync("今天天气真不错",
            x => x.Settings.BargeInMode = ERealtimeBargeInMode.ButtonOnly);
        int transcribeBefore = TranscribeCount(h);
        h.Vad.LastSession!.EmitSpeech(true);
        await Task.Delay(20);
        await h.PushSilenceFramesAsync(10);
        h.FallbackProvider.TranscribedText = "今天天气真不错"; // 若是候选会被判回声

        await h.Session.RequestForceSendAsync();
        await WaitUntilAsync(() => h.Binding.InterruptCount == 1 && h.SessionState() == ERealtimeVoiceState.Idle,
            $"强发忙态未退化为纯打断，状态序列 [{string.Join(",", h.StateSnapshot())}]");
        Assert.Single(h.Binding.SubmittedTexts);
        Assert.Equal(transcribeBefore, TranscribeCount(h));
        h.Binding.ReleaseChunks();
        await h.Session.StopAsync();
    }

    // ---- 全双工 + AEC ----

    /// <summary>AecEnabled 关掉时直接走分离路径（不开全双工），并轻提示一次</summary>
    [Fact]
    public async Task AecDisabled_UsesSplitPath_AndNotifiesOnce()
    {
        Harness h = new(true, false);
        h.Settings.AecEnabled = false;
        List<string> notices = [];
        h.Session.Notice += notices.Add;
        await h.Session.StartAsync(CancellationToken.None);

        Assert.Equal(0, h.FullDuplex.OpenCount);
        Assert.Equal(1, h.Player.OpenCount);
        Assert.Equal(1, h.Capture.StartCount);
        Assert.Single(notices);

        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        Assert.Single(h.Binding.SubmittedTexts);
        await h.Session.StopAsync();
    }

    /// <summary>全双工开不起来（设备不可用 / APM 不可用）时回退到旧路径，行为不变</summary>
    [Fact]
    public async Task FullDuplexOpenFailure_FallsBackToSplitPath()
    {
        Harness h = new(true, false);
        h.FullDuplex.Fail = true;
        h.FullDuplex.FailReason = "apm_unavailable";
        List<string> notices = [];
        h.Session.Notice += notices.Add;
        await h.Session.StartAsync(CancellationToken.None);

        Assert.Equal(1, h.FullDuplex.OpenCount);
        Assert.Equal(1, h.Player.OpenCount);
        Assert.Equal(1, h.Capture.StartCount);
        Assert.Single(notices);

        await h.PushSilenceFramesAsync(6);
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        await PushUntilSubmittedAsync(h, 1);
        Assert.Single(h.Binding.SubmittedTexts);
        await h.Session.StopAsync();
        Assert.Equal(1, h.Capture.StopCount);
        Assert.False(h.Output.IsOpen);
    }

    /// <summary>全双工打开成功时：采集与播报都走全双工设备，不再开分离的采集/播放；停会话一并释放</summary>
    [Fact]
    public async Task FullDuplex_AecPath_StreamsCaptureAndPlaysThroughDuplex()
    {
        Harness h = new(true, false);
        h.FullDuplex.Fail = false;
        h.Settings.AecLatencyMs = 55;
        h.Binding.ReplyChunks = ["一句回复"];
        await h.Session.StartAsync(CancellationToken.None);

        FakeAudioCapture capture = h.FullDuplex.Duplex.Capture;
        FakeAudioOutput output = h.FullDuplex.Duplex.Output;
        Assert.Equal(1, h.FullDuplex.OpenCount);
        Assert.Equal(55, h.FullDuplex.LastOptions!.Value.AecLatencyMs);
        Assert.Equal(0, h.Player.OpenCount);
        Assert.Equal(0, h.Capture.StartCount);
        Assert.True(capture.IsCapturing);

        for (int i = 0; i < 6; i++)
        {
            capture.Push(new float[320]);
            await Task.Delay(1);
        }
        await h.WaitForStateAsync(ERealtimeVoiceState.Listening).WaitAsync(Timeout);
        using CancellationTokenSource cts = new(Timeout);
        while (h.Binding.SubmittedTexts.Count < 1 && !cts.IsCancellationRequested)
        {
            capture.Push(new float[320]);
            await Task.Delay(1);
        }
        Assert.Single(h.Binding.SubmittedTexts);
        await h.WaitForStateAsync(ERealtimeVoiceState.Speaking).WaitAsync(Timeout);
        Assert.True(output.EnqueueCount >= 1, "播报音频没有进全双工设备的输出");
        Assert.Equal(0, h.Output.EnqueueCount);

        await h.Session.StopAsync();
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(1, h.FullDuplex.Duplex.DisposeCount);
        Assert.False(output.IsOpen);
    }
}
