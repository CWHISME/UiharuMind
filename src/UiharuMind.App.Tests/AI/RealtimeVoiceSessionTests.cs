using System;
using System.Collections.Generic;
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
        public ERealtimeVoiceState SessionState() => _current;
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
                OnState, _ => { }, _ => { });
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
        // 脚本：第一帧 SpeechStarted，第二帧 SpeechEnded
        Harness h = new(true, false);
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
}
