using System;
using System.Diagnostics;
using System.Threading.Tasks;
using UiharuMind.Features.Conversation;

namespace UiharuMind.App.Tests.AI;

/// <summary>P0-4：实时语音打断要等旧轮真正停下（有界等待，超时放行）</summary>
public class RealtimeVoiceInterruptTests
{
    [Fact]
    public async Task Interrupt_WaitsUntilOldTurnCompletes()
    {
        VoiceTurnTracker tracker = new();
        TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelInvoked = false;
        tracker.Track(turn.Task);

        Task interrupt = tracker.InterruptAsync(() =>
        {
            cancelInvoked = true;
            return Task.CompletedTask;
        }, 3000);

        Assert.True(cancelInvoked); // 取消先发起
        await Task.Delay(50);
        Assert.False(interrupt.IsCompleted); // 旧轮还没停下，打断不能提前返回

        turn.SetResult();
        await interrupt.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(interrupt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Interrupt_WaitsUntilCancelCompletes()
    {
        VoiceTurnTracker tracker = new();
        TaskCompletionSource cancel = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task interrupt = tracker.InterruptAsync(() => cancel.Task, 3000);

        await Task.Delay(30);
        Assert.False(interrupt.IsCompleted); // 取消核还没跑完

        cancel.SetResult();
        await interrupt.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Interrupt_WhenOldTurnNeverStops_ReleasesAfterTimeout()
    {
        VoiceTurnTracker tracker = new();
        TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Track(turn.Task);

        Stopwatch watch = Stopwatch.StartNew();
        await tracker.InterruptAsync(() => Task.CompletedTask, 80).WaitAsync(TimeSpan.FromSeconds(2));
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds >= 50); // 确实等了有界时间
        Assert.False(turn.Task.IsCompleted); // 超时放行，不是等它结束
    }

    [Fact]
    public async Task Track_ClearsCompletedTurn_AndKeepsNewerSubmit()
    {
        VoiceTurnTracker tracker = new();
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);

        tracker.Track(first.Task);
        tracker.Track(second.Task);
        first.SetResult();
        await Task.Delay(50);

        Assert.Same(second.Task, tracker.Current); // 旧轮完成不能清掉更新的提交

        second.SetResult();
        await Task.Delay(50);
        Assert.Null(tracker.Current);
    }
}
