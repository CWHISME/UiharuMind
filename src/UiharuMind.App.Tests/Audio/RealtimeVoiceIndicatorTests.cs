using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Audio;

namespace UiharuMind.App.Tests.Audio;

/// <summary>
/// 全局实时语音面板的数据层：跟随服务显隐（ActiveChanged），并把提交/打断/结束转发给服务。
/// 假件不碰 UI 线程与真实设备。
/// </summary>
public class RealtimeVoiceIndicatorTests
{
    private sealed class FakeRealtime : IRealtimeVoiceService
    {
        public ERealtimeVoiceState State { get; private set; } = ERealtimeVoiceState.Idle;
        public bool IsActive { get; private set; }
        public double Level => 0;
        public string HeardText => "";
        public event Action? StateChanged;
        public event Action<double>? LevelChanged;
        public event Action<string>? TranscriptChanged;
        public event Action<string>? Notice;
        public int CommitCount { get; private set; }
        public int InterruptCount { get; private set; }
        public int StopCount { get; private set; }

        private IRealtimeVoiceBinding? _hosting; //正在承载会话的绑定

        public bool CanStart(out string? reason) { reason = null; return !IsActive; }
        public bool IsHosting(IRealtimeVoiceBinding binding) => IsActive && ReferenceEquals(_hosting, binding);
        public Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding binding, CancellationToken cancellationToken)
        {
            IsActive = true;
            _hosting = binding;
            State = ERealtimeVoiceState.Listening;
            StateChanged?.Invoke();
            return Task.FromResult(RealtimeStartResult.Ok);
        }
        public Task StopAsync()
        {
            IsActive = false;
            _hosting = null;
            State = ERealtimeVoiceState.Idle;
            StateChanged?.Invoke();
            StopCount++;
            return Task.CompletedTask;
        }
        public Task RequestCommit() { CommitCount++; return Task.CompletedTask; }
        public Task RequestInterrupt() { InterruptCount++; return Task.CompletedTask; }
        public Task RequestForceSend() { CommitCount++; return Task.CompletedTask; }
        public void RaiseStateChanged() => StateChanged?.Invoke();
    }

    private sealed class FakeBinding : IRealtimeVoiceBinding
    {
        public bool IsApprovalPending => false;
        public SpeechStyle? ReplyStyle => null;
        public event Action? FirstTokenArrived;
        public bool CanStartVoice(out string? reason) { reason = null; return true; }
        public Task SubmitAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task InterruptTurnAsync() => Task.CompletedTask;
        public async IAsyncEnumerable<string> ReadSpokenChunksAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>启动发「显示」一次、实时内的状态变化不重复发、结束发「隐藏」一次</summary>
    [Fact]
    public async Task ActiveChanged_FollowsServiceLifecycle()
    {
        FakeRealtime service = new();
        RealtimeVoiceViewData data = new(service);
        int shows = 0, hides = 0;
        data.ActiveChanged += () => { if (data.IsActive) shows++; else hides++; };

        await service.StartAsync(new FakeBinding(), default);
        service.RaiseStateChanged(); // 状态在实时内变化：IsActive 没变，不该重复发显隐
        Assert.Equal(1, shows);
        Assert.Equal(0, hides);

        await service.StopAsync();
        Assert.Equal(1, shows);
        Assert.Equal(1, hides);
    }

    /// <summary>字幕有无、操作行有无跟着状态/字幕变化，面板据此切换提示与按钮</summary>
    [Fact]
    public async Task HasHeardText_And_HasAction_FollowState()
    {
        FakeRealtime service = new();
        RealtimeVoiceViewData data = new(service);
        List<string> changed = [];
        data.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        Assert.False(data.HasHeardText); // 没字幕时显示操作提示
        Assert.False(data.HasAction);    // Idle 时没有可选操作

        await service.StartAsync(new FakeBinding(), default); // 进入 Listening
        Assert.True(data.HasAction);     // Listening 时「立刻发送」出现
        Assert.Contains(nameof(RealtimeVoiceViewData.HasAction), changed);
    }

    /// <summary>三个按钮命令转发给服务</summary>
    [Fact]
    public async Task Commands_ForwardToService()
    {
        FakeRealtime service = new();
        RealtimeVoiceViewData data = new(service);

        await data.CommitCommand.ExecuteAsync(null);
        await data.InterruptCommand.ExecuteAsync(null);
        await data.StopCommand.ExecuteAsync(null);

        Assert.Equal(1, service.CommitCount);
        Assert.Equal(1, service.InterruptCount);
        Assert.Equal(1, service.StopCount);
    }
}
