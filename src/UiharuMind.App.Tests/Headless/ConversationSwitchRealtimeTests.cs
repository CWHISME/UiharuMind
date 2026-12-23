using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.View;
using UiharuMind.Shared.Controls;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 实时语音是后台服务：页面壳切走（IsDisplayed=false）不停，仍归属原本那片会话，话照旧提交回它；
/// 只在本实例被弃用（Dispose）或手动停止时退出。别的会话起的实时不该被它停掉，也不该禁用它输入框。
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
        public Task RequestForceSend() => Task.CompletedTask;
    }

    private sealed class FakeDictation : IDictationService
    {
        public EDictationState State => EDictationState.Idle;
        public IDictationTarget? Target => null;
        public IDictationTarget? FocusedTarget => null;
        public float Level => 0;
        public event Action? StateChanged;
        public event Action? LevelChanged;
        public void Focus(IDictationTarget target) { }
        public void Forget(IDictationTarget target) { }
        public bool Start(IDictationTarget target) => true;
        public Task StopAsync() => Task.CompletedTask;
        public void Cancel() { }
    }

    private static IServiceProvider? SetServices(IServiceProvider services)
    {
        Type appType = typeof(ConversationViewModel).Assembly.GetType("UiharuMind.App")!;
        var prop = appType.GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)prop.GetValue(null);
        prop.SetValue(null, services);
        return previous;
    }

    private static Window ShowConversation(ConversationViewModel vm)
    {
        ConversationView view = new();
        Window window = new() { Width = 900, Height = 640, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.DataContext = vm;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Fact]
    public void SwitchAway_KeepsRealtimeHostedByThisConversation() => HeadlessUi.Run(() =>
    {
        FakeRealtime service = new();
        using ConversationViewModel vm = new(new RecordingMessageService());
        vm.AttachRealtimeVoice(service);
        service.Start(vm.CreateRealtimeBinding());

        Assert.True(vm.IsRealtimeVoiceActive); // 自己承载的实时：输入框该禁用
        vm.IsDisplayed = false; // 切去别的会话

        Assert.Equal(0, service.StopCount);
        Assert.True(service.IsActive);
        Assert.True(vm.IsRealtimeVoiceActive); // 仍归属原会话（切回来接着用）

        vm.IsDisplayed = true; // 切回来
        Assert.Equal(0, service.StopCount);
        Assert.True(vm.IsRealtimeVoiceActive);
    });

    [Fact]
    public void Dispose_StopsRealtimeHostedByThisConversation() => HeadlessUi.Run(() =>
    {
        FakeRealtime service = new();
        ConversationViewModel vm = new(new RecordingMessageService());
        vm.AttachRealtimeVoice(service);
        service.Start(vm.CreateRealtimeBinding());

        vm.Dispose(); // 实例被弃用（关窗/退出/会话被删）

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
        IServiceProvider services = new ServiceCollection()
            .AddSingleton<IDictationService>(new FakeDictation())
            .AddSingleton<IRealtimeVoiceService>(service)
            .AddSingleton<IMessageService>(new RecordingMessageService())
            .BuildServiceProvider();
        IServiceProvider? previous = SetServices(services);
        try
        {
            using ConversationViewModel host = new(new RecordingMessageService());
            host.AttachRealtimeVoice(service);
            service.Start(host.CreateRealtimeBinding());

            using ConversationViewModel bystander = new(new RecordingMessageService());
            bystander.AttachRealtimeVoice(service);

            Assert.True(host.IsRealtimeVoiceActive);
            Assert.False(bystander.IsRealtimeVoiceActive); // 别的会话正实时，不该把这一份的输入框也锁住

            // 真实控件：宿主会话里麦克风仍有效可用、其余工具按钮被禁用；旁观会话不受影响
            Window hostWindow = ShowConversation(host);
            try
            {
                ComposerToolRow hostRow = hostWindow.GetVisualDescendants().OfType<ComposerToolRow>().First();
                ContentControl hostMic = hostRow.FindControl<ContentControl>("DictationButton")!;
                Assert.True(hostMic.IsEffectivelyEnabled, "实时宿主会话的麦克风应有效启用");
                List<ThemedIconButton> hostOthers = hostRow.GetVisualDescendants().OfType<ThemedIconButton>()
                    .Where(b => !hostMic.IsVisualAncestorOf(b)).ToList();
                Assert.NotEmpty(hostOthers);
                Assert.All(hostOthers, b => Assert.False(b.IsEffectivelyEnabled));
            }
            finally
            {
                hostWindow.Close();
            }

            Window bystanderWindow = ShowConversation(bystander);
            try
            {
                ComposerToolRow row = bystanderWindow.GetVisualDescendants().OfType<ComposerToolRow>().First();
                ContentControl mic = row.FindControl<ContentControl>("DictationButton")!;
                Assert.True(mic.IsEffectivelyEnabled);
                ThemedIconButton? settings = row.GetVisualDescendants().OfType<ThemedIconButton>()
                    .FirstOrDefault(b => !mic.IsVisualAncestorOf(b));
                Assert.NotNull(settings);
                Assert.True(settings!.IsEffectivelyEnabled);
            }
            finally
            {
                bystanderWindow.Close();
            }
        }
        finally
        {
            SetServices(previous!);
        }
    });
}
