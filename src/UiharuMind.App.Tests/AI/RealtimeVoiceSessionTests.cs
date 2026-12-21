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
        public FakeVadDetector Vad { get; }
        public FakeStreamingTranscriber Transcriber { get; } = new();
        public FakeStreamingAudioSynthesizer Synth { get; } = new();
        public FakeRealtimeBinding Binding { get; } = new();
        public RealtimeVoiceSettingConfig Settings { get; } = new();
        public FakeAudioProvider FallbackProvider { get; } = new() { TranscribedText = "测试识别" };
        public TaskCompletionSource<ERealtimeVoiceState> StateChanged { get; private set; } = NewTcs();
        public List<ERealtimeVoiceState> States { get; } = [];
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

        public Harness(params bool[] vadScript)
        {
            Player = new FakeStreamingAudioPlayer(Output);
            Vad = new FakeVadDetector(vadScript);
            Router = new AudioRouter(() => FallbackProvider, AudioSettingConfig.Current,
                AudioServiceSettingConfig.Current, hasLocal: (_, _) => true);
            Session = new RealtimeVoiceSession(
                Capture, Player, Router, () => Vad, () => Transcriber, () => Synth,
                Settings, Binding, action => action(),
                OnState, _ => Interlocked.Increment(ref _levelCount), OnTranscript);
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

        public async Task PushSilenceFramesAsync(int count)
        {
            float[] frame = new float[320]; // 20 ms
            for (int i = 0; i < count; i++)
            {
                Capture.Push(frame);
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
        await h.PushSilenceFramesAsync(20);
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
            $"第一轮未回到 Idle，状态序列 [{string.Join(",", h.States)}]");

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
            $"等待第 {count} 次提交超时，实际 {h.Binding.SubmittedTexts.Count} 次；状态序列 [{string.Join(",", h.States)}]；VAD 推送 {h.Vad.LastSession?.PushCount} 帧");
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
        await h.PushSilenceFramesAsync(20);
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
        await h.PushSilenceFramesAsync(20);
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
}
