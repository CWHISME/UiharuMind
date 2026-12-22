using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Audio;

namespace UiharuMind.App.Tests.AI;

/// <summary>实时语音 App 层：闸门互斥标志与配置默认档</summary>
public class RealtimeVoiceTests
{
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
        Assert.Equal(3000, settings.UtteranceJoinGapMs);
        Assert.True(settings.PreviewTranscribeEnabled);
        Assert.Equal(15_000, settings.ButtonBargeCandidateMaxMs);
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
