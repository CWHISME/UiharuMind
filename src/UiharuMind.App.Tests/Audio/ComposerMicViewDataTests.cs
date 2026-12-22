using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Features.Audio;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.Core;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.App.Tests.Audio;

/// <summary>
/// 组合麦克风：短按听写、长按确认后进实时、确认取消不启动、实时中退出。
/// 假件都不碰 UI 线程与真实设备。
/// </summary>
public class ComposerMicViewDataTests
{
    private sealed class FakeTarget : IDictationTarget
    {
        public bool IsAvailable => true;
        public void Insert(string text) { }
    }

    private sealed class FakeDictation : IDictationService
    {
        public EDictationState State { get; private set; }
        public IDictationTarget? Target { get; private set; }
        public IDictationTarget? FocusedTarget { get; private set; }
        public float Level => 0;
        public event Action? StateChanged;
        public event Action? LevelChanged;
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public void Focus(IDictationTarget target) => FocusedTarget = target;
        public void Forget(IDictationTarget target) { }
        public bool Start(IDictationTarget target)
        {
            StartCount++;
            State = EDictationState.Recording;
            Target = target;
            StateChanged?.Invoke();
            return true;
        }
        public Task StopAsync()
        {
            StopCount++;
            State = EDictationState.Idle;
            Target = null;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        public void Cancel()
        {
            State = EDictationState.Idle;
            StateChanged?.Invoke();
        }
    }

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
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int ForceSendCount { get; private set; }
        public IRealtimeVoiceBinding? LastBinding { get; private set; }

        public bool CanStart(out string? reason) { reason = null; return !IsActive; }
        public bool IsHosting(IRealtimeVoiceBinding binding) => IsActive && ReferenceEquals(LastBinding, binding);
        public Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding binding, CancellationToken cancellationToken)
        {
            StartCount++;
            LastBinding = binding;
            IsActive = true;
            State = ERealtimeVoiceState.Idle;
            StateChanged?.Invoke();
            return Task.FromResult(RealtimeStartResult.Ok);
        }
        public Task StopAsync()
        {
            StopCount++;
            IsActive = false;
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        public Task RequestCommit() => Task.CompletedTask;
        public Task RequestInterrupt() => Task.CompletedTask;
        public Task RequestForceSend() { ForceSendCount++; return Task.CompletedTask; }
    }

    private sealed class Harness
    {
        public FakeDictation Dictation { get; } = new();
        public FakeRealtime Realtime { get; } = new();
        public RecordingMessageService Messages { get; } = new();
        public FakeRealtimeBinding Binding { get; } = new();
        public ComposerDictationViewData DictationView { get; }
        public ComposerMicViewData Mic { get; }

        public Harness(RealtimeVoiceSettingConfig? realtimeSettings = null)
        {
            DictationView = new ComposerDictationViewData(Dictation, new FakeTarget(), () => SettingConfig.Current);
            Mic = new ComposerMicViewData(DictationView, Realtime, Messages,
                () => Binding, _ => Task.CompletedTask, realtimeSettings);
        }
    }

    [Fact]
    public async Task Hold_ConfirmText_DependsOnBargeInModeAndAec()
    {
        Harness plain = new(new RealtimeVoiceSettingConfig());
        plain.Messages.ConfirmResult = false;
        await plain.Mic.HoldCommand.ExecuteAsync(null);
        string speakerText = plain.Messages.Confirms[^1];

        // AEC 默认开：带语音打断也用普通确认文案（不提耳机）
        Harness aecBarge = new(new RealtimeVoiceSettingConfig
        {
            BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones
        });
        aecBarge.Messages.ConfirmResult = false;
        await aecBarge.Mic.HoldCommand.ExecuteAsync(null);
        Assert.Equal(speakerText, aecBarge.Messages.Confirms[^1]);

        // 关掉 AEC 才沿用带耳机的那套文案
        Harness headphonesBarge = new(new RealtimeVoiceSettingConfig
        {
            BargeInMode = ERealtimeBargeInMode.VoiceWithHeadphones,
            AecEnabled = false
        });
        headphonesBarge.Messages.ConfirmResult = false;
        await headphonesBarge.Mic.HoldCommand.ExecuteAsync(null);
        string bargeText = headphonesBarge.Messages.Confirms[^1];

        Assert.NotEqual(speakerText, bargeText);
        Assert.Contains("打断", bargeText);
    }

    [Fact]
    public async Task ShortPress_StartsDictation_WhenIdle()
    {
        Harness h = new();
        await h.Mic.ToggleCommand.ExecuteAsync(null);
        Assert.Equal(1, h.Dictation.StartCount);
        Assert.Equal(0, h.Realtime.StartCount);
    }

    [Fact]
    public async Task Hold_ConfirmCancel_DoesNotStart()
    {
        Harness h = new();
        h.Messages.ConfirmResult = false;
        await h.Mic.HoldCommand.ExecuteAsync(null);
        Assert.Equal(0, h.Realtime.StartCount);
        Assert.Equal(1, h.Messages.ConfirmCount);
    }

    [Fact]
    public async Task Hold_ConfirmYes_StartsRealtime()
    {
        Harness h = new();
        h.Messages.ConfirmResult = true;
        await h.Mic.HoldCommand.ExecuteAsync(null);
        Assert.Equal(1, h.Realtime.StartCount);
        Assert.True(h.Mic.IsRealtime);
    }

    // P2-新5：群聊/角色身份/生成中被拒时，直接提示、不弹确认框、不启动
    [Fact]
    public async Task Hold_ContextRejected_DoesNotConfirmOrStart()
    {
        Harness h = new();
        h.Binding.ContextAllowsStart = false;
        h.Binding.ContextRejectReason = "群会话暂不支持实时语音";

        await h.Mic.HoldCommand.ExecuteAsync(null);

        Assert.Equal(0, h.Messages.ConfirmCount);
        Assert.Equal(0, h.Realtime.StartCount);
    }

    [Fact]
    public async Task ShortPress_WhileRealtime_ForceSends()
    {
        Harness h = new();
        h.Messages.ConfirmResult = true;
        await h.Mic.HoldCommand.ExecuteAsync(null); // 先进实时
        await h.Mic.ToggleCommand.ExecuteAsync(null); // 短按立刻发送
        Assert.Equal(1, h.Realtime.ForceSendCount);
        Assert.Equal(0, h.Realtime.StopCount);
        Assert.True(h.Mic.IsRealtime);
    }

    [Fact]
    public async Task Hold_WhileRealtime_Stops()
    {
        Harness h = new();
        h.Messages.ConfirmResult = true;
        await h.Mic.HoldCommand.ExecuteAsync(null); // 先进实时
        await h.Mic.HoldCommand.ExecuteAsync(null); // 长按结束
        Assert.Equal(1, h.Realtime.StopCount);
        Assert.False(h.Mic.IsRealtime);
    }

    /// <summary>
    /// 短按启动听写后必须转发听写的属性通知：按钮的红色麦克风/音量条/转圈就绑在
    /// IsRecording/IsIdle/IsTranscribing/Level 上，组合入口不转发就「功能有了但按钮没表现」。
    /// </summary>
    [Fact]
    public async Task ShortPress_PropagatesDictationVisualChanges()
    {
        Harness h = new();
        List<string> changed = [];
        h.Mic.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        await h.Mic.ToggleCommand.ExecuteAsync(null); // 短按启动听写

        Assert.True(h.Mic.IsRecording);
        Assert.Contains(nameof(ComposerMicViewData.IsRecording), changed);
        Assert.Contains(nameof(ComposerMicViewData.IsIdle), changed);
        Assert.Contains(nameof(ComposerMicViewData.Level), changed);
    }
}
