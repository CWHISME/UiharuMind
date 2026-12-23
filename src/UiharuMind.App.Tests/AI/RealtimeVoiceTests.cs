using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.Instances;
using UiharuMind.Features.Audio;

namespace UiharuMind.App.Tests.AI;

/// <summary>实时语音 App 层：闸门互斥标志、配置默认档、停止失败仍释放闸门与文件锁</summary>
public class RealtimeVoiceTests
{
    /// <summary>P1-1：session 停止/释放抛异常时，闸门与跨进程锁仍要释放，状态仍回 Idle 并通知</summary>
    [Fact]
    public async Task StopAsync_SessionStopThrows_ReleasesGateLeaseAndSignalsIdle()
    {
        (RealtimeVoiceService service, RealtimeVoiceGate gate, FakeAudioCapture capture) = CreateService();
        RealtimeStartResult started = await service.StartAsync(new FakeRealtimeBinding(), CancellationToken.None);
        Assert.True(started.Success);
        Assert.True(gate.IsActive);

        int stateChanged = 0;
        service.StateChanged += () => stateChanged++;

        capture.FailOnStop = true; // 模拟设备释放失败
        await service.StopAsync();

        Assert.False(gate.IsActive);
        Assert.Equal(ERealtimeVoiceState.Idle, service.State);
        Assert.True(stateChanged > 0);
        AssertLeaseReleased();
    }

    /// <summary>P1-1：启动半途失败的回滚里 Stop 抛异常，也不能把跨进程锁留下</summary>
    [Fact]
    public async Task StartAsync_RollbackStopThrows_StillReleasesLease()
    {
        (RealtimeVoiceService service, RealtimeVoiceGate gate, FakeAudioCapture capture) = CreateService();
        capture.FailOnStart = true;
        capture.FailOnStop = true;

        RealtimeStartResult result = await service.StartAsync(new FakeRealtimeBinding(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(gate.IsActive);
        AssertLeaseReleased();
    }

    private static (RealtimeVoiceService Service, RealtimeVoiceGate Gate, FakeAudioCapture Capture) CreateService()
    {
        FakeAudioCapture capture = new();
        FakeStreamingAudioPlayer player = new(new FakeAudioOutput());
        FakeFullDuplexAudioFactory duplex = new();
        FakeAudioProvider provider = new();
        AudioRouter router = new(() => provider, new AudioSettingConfig(), new AudioServiceSettingConfig(),
            _ => provider, (_, _) => true);
        RealtimeVoiceGate gate = new();
        RealtimeVoiceService service = new(
            capture, player, duplex, router, new StubDictationService(), new StubReadAloudService(), gate,
            action => action(), () => new FakeVadDetector(), () => new FakeStreamingTranscriber(),
            _ => new FakeStreamingAudioSynthesizer(), new RealtimeVoiceSettingConfig { AecEnabled = false }, null);
        return (service, gate, capture);
    }

    private static void AssertLeaseReleased()
    {
        string lockPath = Path.Combine(AppInstance.RunDirectory, "realtime-voice.lock");
        using IDisposable? lease = ExclusiveFileLock.TryAcquire(lockPath);
        Assert.NotNull(lease);
    }

    private sealed class StubDictationService : IDictationService
    {
        public EDictationState State => EDictationState.Idle;
        public IDictationTarget? Target => null;
        public float Level => 0f;
        public IDictationTarget? FocusedTarget => null;
        public event Action? StateChanged { add { } remove { } }
        public event Action? LevelChanged { add { } remove { } }
        public void Focus(IDictationTarget target) { }
        public void Forget(IDictationTarget target) { }
        public bool Start(IDictationTarget target) => false;
        public Task StopAsync() => Task.CompletedTask;
        public void Cancel() { }
    }

    private sealed class StubReadAloudService : IReadAloudService
    {
        public object? Owner => null;
        public EReadAloudState State => EReadAloudState.Idle;
        public event Action? StateChanged { add { } remove { } }
        public Task<bool> ToggleAsync(object owner, string text, SpeechStyle? style = null, bool preview = false) =>
            Task.FromResult(false);
        public Task<bool> ToggleAsync(object owner, IAsyncEnumerable<string> chunks, SpeechStyle? style = null) =>
            Task.FromResult(false);
        public Task<bool> PlayFileAsync(object owner, string path) => Task.FromResult(false);
        public void Stop() { }
    }

    [Fact]
    public void Gate_EnterLeave_TogglesActive()
    {
        RealtimeVoiceGate gate = new();
        Assert.False(gate.IsActive);
        gate.Enter();
        Assert.True(gate.IsActive);
        gate.Leave();
        Assert.False(gate.IsActive);
    }

    [Fact]
    public void Gate_RepeatedEnter_StaysActive()
    {
        RealtimeVoiceGate gate = new();
        gate.Enter();
        gate.Enter();
        Assert.True(gate.IsActive);
        gate.Leave();
        Assert.False(gate.IsActive);
    }

    [Fact]
    public void Settings_DefaultPreset_MapsToSteadySilence()
    {
        RealtimeVoiceSettingConfig settings = new();
        Assert.Equal(ECommitSilencePreset.Steady, settings.CommitSilencePreset);
        Assert.Equal(1200, settings.CommitSilenceMs);
        Assert.Equal(400, settings.VadMinSilenceMs);
        Assert.Equal(150, settings.VadMinSpeechMs);
        Assert.Equal(30_000, settings.VadMaxSpeechMs);
        Assert.Equal(0.006f, settings.VadWatchdogSilenceLevel, 4);
        Assert.Equal(800, settings.PreRollMs);
        Assert.Equal(3000, settings.UtteranceJoinGapMs);
        Assert.True(settings.PreviewTranscribeEnabled);
    }

    [Theory]
    [InlineData(ECommitSilencePreset.Fast, 600)]
    [InlineData(ECommitSilencePreset.Balanced, 900)]
    [InlineData(ECommitSilencePreset.Steady, 1200)]
    public void Settings_Preset_MapsToTotalSilence(ECommitSilencePreset preset, int expected)
    {
        RealtimeVoiceSettingConfig settings = new() { CommitSilencePreset = preset };
        Assert.Equal(expected, settings.CommitSilenceMs);
    }

    [Fact]
    public void Settings_DefaultProviderScope_AllowsRemoteFallback()
    {
        RealtimeVoiceSettingConfig settings = new();
        Assert.Equal(ERealtimeProviderScope.LocalWithRemoteFallback, settings.ProviderScope);
    }

    // P0#1：追加静音 = 总静音 − VAD 边界，三档必须不同，且不再重复计入 VAD 边界
    [Theory]
    [InlineData(ECommitSilencePreset.Fast, 200)]
    [InlineData(ECommitSilencePreset.Balanced, 500)]
    [InlineData(ECommitSilencePreset.Steady, 800)]
    public void Settings_CommitAfterSilence_IsTotalMinusVadBoundary(ECommitSilencePreset preset, int expected)
    {
        RealtimeVoiceSettingConfig settings = new() { CommitSilencePreset = preset };
        Assert.Equal(expected, settings.CommitAfterSilenceMs);
    }
}
