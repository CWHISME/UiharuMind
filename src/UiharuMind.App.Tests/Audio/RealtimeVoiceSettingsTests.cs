using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;

namespace UiharuMind.App.Tests.Audio;

/// <summary>实时语音判停档位的设置页数据：读配置、改即写回、可恢复默认，档位照旧映射到总静音</summary>
public class RealtimeVoiceSettingsTests
{
    [Fact]
    public void PresetChange_WritesBackToSettings_AndResetGoesBackToSteady()
    {
        RealtimeVoiceSettingConfig settings = new() { CommitSilencePreset = ECommitSilencePreset.Fast };
        RealtimeVoiceSettingsViewData viewData = new(settings);
        Assert.Equal((int)ECommitSilencePreset.Fast, viewData.CommitSilencePresetIndex);
        Assert.True(viewData.IsCommitSilencePresetNotDefault);

        viewData.CommitSilencePresetIndex = (int)ECommitSilencePreset.Balanced;
        Assert.Equal(ECommitSilencePreset.Balanced, settings.CommitSilencePreset);
        Assert.Equal(900, settings.CommitSilenceMs); // 推导属性跟着档位走

        viewData.ResetCommitSilencePresetCommand.Execute(null);
        Assert.Equal(ECommitSilencePreset.Steady, settings.CommitSilencePreset);
        Assert.False(viewData.IsCommitSilencePresetNotDefault);
    }

    [Fact]
    public void BargeInToggles_WriteBackToSettings_AndResetGoesToDefaultOff()
    {
        RealtimeVoiceSettingConfig settings = new();
        RealtimeVoiceSettingsViewData viewData = new(settings);
        Assert.False(viewData.BargeInEnabled);
        Assert.False(viewData.BargeInFastMode);
        Assert.Equal(ERealtimeBargeInMode.ButtonOnly, settings.BargeInMode);

        viewData.BargeInEnabled = true;
        Assert.Equal(ERealtimeBargeInMode.VoiceWithHeadphones, settings.BargeInMode);
        Assert.True(viewData.IsBargeInNotDefault);

        viewData.BargeInFastMode = true;
        Assert.True(settings.BargeInFastMode);
        Assert.True(viewData.IsBargeInFastNotDefault);

        viewData.ResetBargeInCommand.Execute(null);
        Assert.Equal(ERealtimeBargeInMode.ButtonOnly, settings.BargeInMode);
        Assert.False(viewData.IsBargeInNotDefault);

        viewData.ResetBargeInFastCommand.Execute(null);
        Assert.False(settings.BargeInFastMode);
        Assert.False(viewData.IsBargeInFastNotDefault);
    }

    [Fact]
    public void ExtraWakeWords_SplitAndWriteBack_AndBackfillFromSettings()
    {
        RealtimeVoiceSettingConfig settings = new() { BargeInWakeWords = ["白露"] };
        RealtimeVoiceSettingsViewData viewData = new(settings);
        Assert.Equal("白露", viewData.ExtraWakeWordsText);

        viewData.ExtraWakeWordsText = " 小晴，OP零一 、白露; ";
        Assert.Equal(["小晴", "OP零一", "白露"], settings.BargeInWakeWords);

        viewData.ExtraWakeWordsText = "";
        Assert.Empty(settings.BargeInWakeWords);
    }

    [Fact]
    public void BargeInTiming_WriteBackAndReset_DisablesFastModeToggle()
    {
        RealtimeVoiceSettingConfig settings = new();
        RealtimeVoiceSettingsViewData viewData = new(settings);
        Assert.Equal((int)ERealtimeBargeInTiming.Immediate, viewData.BargeInTimingIndex);
        Assert.False(viewData.IsBargeInTimingNotDefault);
        Assert.False(viewData.IsBargeInFastEnabled); // 语音打断没开时极速打断不可用

        viewData.BargeInEnabled = true;
        Assert.True(viewData.IsBargeInFastEnabled);

        viewData.BargeInTimingIndex = (int)ERealtimeBargeInTiming.AfterRecognition;
        Assert.Equal(ERealtimeBargeInTiming.AfterRecognition, settings.BargeInTiming);
        Assert.True(viewData.IsBargeInTimingNotDefault);
        Assert.False(viewData.IsBargeInFastEnabled); // 延迟打断下极速打断不适用

        viewData.ResetBargeInTimingCommand.Execute(null);
        Assert.Equal(ERealtimeBargeInTiming.Immediate, settings.BargeInTiming);
        Assert.False(viewData.IsBargeInTimingNotDefault);
        Assert.True(viewData.IsBargeInFastEnabled);
    }

    [Fact]
    public void BargeInFastMode_RequiresConfirmation_CancelKeepsSettings()
    {
        RealtimeVoiceSettingConfig settings = new();
        RecordingMessageService messages = new() { ConfirmResult = false };
        RealtimeVoiceSettingsViewData viewData = new(settings, messages);

        viewData.BargeInFastMode = true;

        Assert.Equal(1, messages.ConfirmCount);
        Assert.Contains("耳机", messages.LastConfirm!);
        Assert.False(settings.BargeInFastMode);
        Assert.False(viewData.BargeInFastMode);
    }

    [Fact]
    public void BargeInFastMode_RequiresConfirmation_ConfirmWritesSettings()
    {
        RealtimeVoiceSettingConfig settings = new();
        RecordingMessageService messages = new() { ConfirmResult = true };
        RealtimeVoiceSettingsViewData viewData = new(settings, messages);

        viewData.BargeInFastMode = true;

        Assert.Equal(1, messages.ConfirmCount);
        Assert.True(settings.BargeInFastMode);
        Assert.True(viewData.BargeInFastMode);
        Assert.True(viewData.IsBargeInFastNotDefault);
    }
}
