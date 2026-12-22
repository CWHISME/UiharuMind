using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.View;
using UiharuMind.Shared.Controls;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 输入区麦克风按钮：只要容器里有听写服务就该显示，且内容用组合入口
/// （ComposerMicViewData），否则 DataTemplate 的 DataType 不匹配、图标出不来。
/// 通过反射给 App.Services 注入假容器，模拟真机有服务的场景。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class ComposerMicButtonVisibilityTests
{
    private sealed class FakeDictation : IDictationService
    {
        public EDictationState State { get; private set; }
        public IDictationTarget? Target { get; private set; }
        public IDictationTarget? FocusedTarget { get; private set; }
        public float Level => 0;
        public event Action? StateChanged;
        public event Action? LevelChanged;
        public void Focus(IDictationTarget target) => FocusedTarget = target;
        public void Forget(IDictationTarget target) { }
        public bool Start(IDictationTarget target) { State = EDictationState.Recording; Target = target; StateChanged?.Invoke(); return true; }
        public Task StopAsync() { State = EDictationState.Idle; Target = null; StateChanged?.Invoke(); return Task.CompletedTask; }
        public void Cancel() { State = EDictationState.Idle; StateChanged?.Invoke(); }
    }

    private sealed class FakeRealtime : IRealtimeVoiceService
    {
        private IRealtimeVoiceBinding? _hosting;

        public ERealtimeVoiceState State { get; private set; } = ERealtimeVoiceState.Idle;
        public bool IsActive { get; private set; }
        public double Level => 0;
        public string HeardText => "";
        public event Action? StateChanged;
        public event Action<double>? LevelChanged;
        public event Action<string>? TranscriptChanged;
        public event Action<string>? Notice;
        public bool CanStart(out string? reason) { reason = null; return !IsActive; }
        public bool IsHosting(IRealtimeVoiceBinding binding) => IsActive && ReferenceEquals(_hosting, binding);

        public void Start(IRealtimeVoiceBinding binding)
        {
            _hosting = binding;
            IsActive = true;
            State = ERealtimeVoiceState.Listening;
            StateChanged?.Invoke();
        }

        public Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding b, CancellationToken c) => Task.FromResult(RealtimeStartResult.Ok);
        public Task StopAsync()
        {
            IsActive = false;
            _hosting = null;
            State = ERealtimeVoiceState.Idle;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        public Task RequestCommit() => Task.CompletedTask;
        public Task RequestInterrupt() => Task.CompletedTask;
        public Task RequestForceSend() => Task.CompletedTask;
    }

    private static IServiceProvider BuildServices() => new ServiceCollection()
        .AddSingleton<IDictationService>(new FakeDictation())
        .AddSingleton<IRealtimeVoiceService>(new FakeRealtime())
        .AddSingleton<IMessageService>(new RecordingMessageService())
        .BuildServiceProvider();

    private static IServiceProvider? SetServices(IServiceProvider services)
    {
        Type appType = typeof(ConversationViewModel).Assembly.GetType("UiharuMind.App")!;
        var prop = appType.GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)prop.GetValue(null);
        prop.SetValue(null, services);
        return previous;
    }

    [Fact]
    public void MicButton_Visible_WithComposedData() => HeadlessUi.Run(() =>
    {
        IServiceProvider? previous = SetServices(BuildServices());
        try
        {
            AssertMicButtonShown();
        }
        finally
        {
            SetServices(previous!);
        }
    });

    /// <summary>实时中：麦克风必须真实有效可用（IsEffectivelyEnabled），其它工具按钮真被禁用</summary>
    [Fact]
    public void MicButton_StaysEffectivelyEnabled_WhileRealtimeActive_OtherToolsDisabled() => HeadlessUi.Run(() =>
    {
        FakeRealtime realtime = new();
        IServiceProvider services = new ServiceCollection()
            .AddSingleton<IDictationService>(new FakeDictation())
            .AddSingleton<IRealtimeVoiceService>(realtime)
            .AddSingleton<IMessageService>(new RecordingMessageService())
            .BuildServiceProvider();
        IServiceProvider? previous = SetServices(services);
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            vm.AttachRealtimeVoice(realtime);
            realtime.Start(vm.CreateRealtimeBinding());
            Assert.True(vm.IsRealtimeVoiceActive);

            Window window = ShowConversation(vm);
            try
            {
                ComposerToolRow row = window.GetVisualDescendants().OfType<ComposerToolRow>().First();
                ContentControl mic = row.FindControl<ContentControl>("DictationButton")!;
                Assert.True(mic.IsVisible, "实时中麦克风应显示");
                Assert.True(mic.IsEffectivelyEnabled, "实时中麦克风不能因祖先禁用而变灰");
                HoldButton micButton = mic.GetVisualDescendants().OfType<HoldButton>().First(b => b.IsVisible);
                Assert.True(micButton.IsEffectivelyEnabled);

                List<ThemedIconButton> others = row.GetVisualDescendants().OfType<ThemedIconButton>()
                    .Where(b => !mic.IsVisualAncestorOf(b)).ToList();
                Assert.NotEmpty(others);
                Assert.All(others, b => Assert.False(b.IsEffectivelyEnabled, "实时中其它工具按钮应禁用"));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            SetServices(previous!);
        }
    });

    private static Window ShowConversation(ConversationViewModel vm)
    {
        ConversationView view = new();
        Window window = new() { Width = 900, Height = 640, Content = view };
        // 浮窗真实时序：先显示（控件附加视觉树，此刻 DataContext 还是 null），之后才设会话 VM
        window.Show();
        Dispatcher.UIThread.RunJobs();
        view.DataContext = vm;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void AssertMicButtonShown()
    {
        using ConversationViewModel vm = new(new RecordingMessageService());
        Window window = ShowConversation(vm);
        try
        {
            ComposerToolRow row = window.GetVisualDescendants().OfType<ComposerToolRow>().First();
            ContentControl mic = row.FindControl<ContentControl>("DictationButton")!;
            Assert.True(mic.IsVisible, "有听写服务时麦克风按钮应显示");
            Assert.IsType<ComposerMicViewData>(mic.Content);

            var holds = mic.GetVisualDescendants().OfType<HoldButton>().ToList();
            Assert.NotEmpty(holds);
            Assert.Contains(holds, h => h.IsVisible);
            // 套上 ThemedIconButton 的 ControlTheme 后，按钮模板才会把 Icon 渲染成 Svg 节点；
            // 这正是 M1 换 HoldButton 后「按钮在、能点，但图标看不见」的那条链
            Assert.Contains(holds, h => h.GetVisualDescendants().OfType<ThemedSvgIcon>().Any());
        }
        finally
        {
            window.Close();
        }
    }
}
