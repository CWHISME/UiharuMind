using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;

namespace UiharuMind.App.Tests.Audio;

/// <summary>实时语音判停档位的设置页数据：读配置、改即写回、可恢复默认，档位照旧映射到总静音</summary>
public class RealtimeVoiceSettingsTests
{
    [Fact]
    public void PresetChange_WritesBackToSettings_AndResetGoesBackToBalanced()
    {
        RealtimeVoiceSettingConfig settings = new() { CommitSilencePreset = ECommitSilencePreset.Fast };
        RealtimeVoiceSettingsViewData viewData = new(settings);
        Assert.Equal((int)ECommitSilencePreset.Fast, viewData.CommitSilencePresetIndex);
        Assert.True(viewData.IsCommitSilencePresetNotDefault);

        viewData.CommitSilencePresetIndex = (int)ECommitSilencePreset.Steady;
        Assert.Equal(ECommitSilencePreset.Steady, settings.CommitSilencePreset);
        Assert.Equal(750, settings.CommitSilenceMs); // 推导属性跟着档位走

        viewData.ResetCommitSilencePresetCommand.Execute(null);
        Assert.Equal(ECommitSilencePreset.Balanced, settings.CommitSilencePreset);
        Assert.False(viewData.IsCommitSilencePresetNotDefault);
    }
}
