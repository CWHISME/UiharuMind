using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 实时语音跟着会话走：页面壳切走（IsDisplayed=false）或弃用时，实时若正由本会话承载就退出，
/// 不留着继续把话提交进已经看不见的会话；别的会话起的实时不该被它停掉，也不该禁用它输入框。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class ConversationSwitchRealtimeTests
{
    private sealed class FakeRealtime : IRealtimeVoiceService
    {
        private IRealtimeVoiceBinding? _hosting; //正在承载会话的那份绑定

        public ERealtimeVoiceState State { get; private set; } = ERealtimeVoiceState.Idle;
        public bool IsActive { get; private set; }
        public double Level => 0;
        public string HeardText => "";
        public int StopCount { get; private set; }
        public event Action? StateChanged;
        public event Action<double>? LevelChanged;
        public event Action<string>? TranscriptChanged;
        public event Action<string>? Notice;

        public bool CanStart(out string? reason) { reason = null; return !IsActive; }
        public bool IsHosting(IRealtimeVoiceBinding binding) => IsActive && ReferenceEquals(_hosting, binding);

        /// <summary>模拟 StartAsync 成功（宿主绑定就是这一份）</summary>
        public void Start(IRealtimeVoiceBinding binding)
        {
            IsActive = true;
            _hosting = binding;
            State = ERealtimeVoiceState.Listening;
            StateChanged?.Invoke();
        }

        public Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding binding, CancellationToken cancellationToken)
        {
            Start(binding);
            return Task.FromResult(RealtimeStartResult.Ok);
        }

        public Task StopAsync()
        {
            IsActive = false;
            _hosting = null;
            State = ERealtimeVoiceState.Idle;
            StopCount++;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }

        public Task RequestCommit() => Task.CompletedTask;
        public Task RequestInterrupt() => Task.CompletedTask;
    }

    [Fact]
    public void SwitchAway_StopsRealtimeHostedByThisConversation() => HeadlessUi.Run(() =>
    {
        FakeRealtime service = new();
        using ConversationViewModel vm = new(new RecordingMessageService());
        vm.AttachRealtimeVoice(service);
        service.Start(vm.CreateRealtimeBinding());

        Assert.True(vm.IsRealtimeVoiceActive); // 自己承载的实时：输入框该禁用
        vm.IsDisplayed = false; // 切走

        Assert.Equal(1, service.StopCount);
        Assert.False(service.IsActive);
    });

    [Fact]
    public void SwitchAway_DoesNotTouchRealtimeHostedByAnotherConversation() => HeadlessUi.Run(() =>
    {
        FakeRealtime service = new();
        using ConversationViewModel other = new(new RecordingMessageService());
        other.AttachRealtimeVoice(service);
        service.Start(other.CreateRealtimeBinding());

        using ConversationViewModel bystander = new(new RecordingMessageService());
        bystander.AttachRealtimeVoice(service);
        bystander.IsDisplayed = false; // 它不是宿主，切走不该把别人的实时退了

        Assert.Equal(0, service.StopCount);
        Assert.True(service.IsActive);
    });

    [Fact]
    public void Composer_IsOnlyDisabledForTheHostingConversation() => HeadlessUi.Run(() =>
    {
        FakeRealtime service = new();
        using ConversationViewModel host = new(new RecordingMessageService());
        host.AttachRealtimeVoice(service);
        service.Start(host.CreateRealtimeBinding());

        using ConversationViewModel bystander = new(new RecordingMessageService());
        bystander.AttachRealtimeVoice(service);

        Assert.True(host.IsRealtimeVoiceActive);
        Assert.False(bystander.IsRealtimeVoiceActive); // 别的会话正实时，不该把这一份的输入框也锁住
    });
}
