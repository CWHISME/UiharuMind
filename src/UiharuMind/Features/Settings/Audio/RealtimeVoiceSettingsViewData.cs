using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 实时语音的判停档位（总静音：快 400 / 均衡 550 / 稳 750 ms）与 M3 语音打断开关。改一项即落盘，下次进入实时语音生效
/// </summary>
public partial class RealtimeVoiceSettingsViewData : ObservableObject
{
    private readonly RealtimeVoiceSettingConfig _settings;
    private readonly SettingsWriteBack _writeBack;

    [ObservableProperty] private int _commitSilencePresetIndex;
    [ObservableProperty] private bool _bargeInEnabled;
    [ObservableProperty] private bool _bargeInFastMode;

    /// <param name="settings">实时语音配置</param>
    public RealtimeVoiceSettingsViewData(RealtimeVoiceSettingConfig settings)
    {
        _settings = settings;
        _writeBack = new SettingsWriteBack(Apply);
        // 回填照常走属性：闸门关着，不会在打开设置页的瞬间把配置重写一遍
        using (_writeBack.BeginLoad())
        {
            CommitSilencePresetIndex = (int)settings.CommitSilencePreset;
            BargeInEnabled = settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;
            BargeInFastMode = settings.BargeInFastMode;
        }
    }

    /// <summary>是否不是默认的均衡档（单项恢复默认按钮显隐用）</summary>
    public bool IsCommitSilencePresetNotDefault => CommitSilencePresetIndex != (int)ECommitSilencePreset.Balanced;

    /// <summary>是否开启了语音打断（单项恢复默认按钮显隐用）</summary>
    public bool IsBargeInNotDefault => BargeInEnabled;

    /// <summary>是否开启了极速打断（单项恢复默认按钮显隐用）</summary>
    public bool IsBargeInFastNotDefault => BargeInFastMode;

    partial void OnCommitSilencePresetIndexChanged(int value)
    {
        Apply();
        OnPropertyChanged(nameof(IsCommitSilencePresetNotDefault));
    }

    partial void OnBargeInEnabledChanged(bool value)
    {
        Apply();
        OnPropertyChanged(nameof(IsBargeInNotDefault));
    }

    partial void OnBargeInFastModeChanged(bool value)
    {
        Apply();
        OnPropertyChanged(nameof(IsBargeInFastNotDefault));
    }

    /// <summary>恢复默认档位（均衡）</summary>
    [RelayCommand]
    private void ResetCommitSilencePreset() => CommitSilencePresetIndex = (int)ECommitSilencePreset.Balanced;

    /// <summary>恢复默认打断方式（仅按钮，语音打断关闭）</summary>
    [RelayCommand]
    private void ResetBargeIn() => BargeInEnabled = false;

    /// <summary>恢复默认极速打断（关闭）</summary>
    [RelayCommand]
    private void ResetBargeInFast() => BargeInFastMode = false;

    private void Apply()
    {
        _settings.CommitSilencePreset =
            (ECommitSilencePreset)Math.Clamp(CommitSilencePresetIndex, 0, (int)ECommitSilencePreset.Steady);
        _settings.BargeInMode = BargeInEnabled
            ? ERealtimeBargeInMode.VoiceWithHeadphones
            : ERealtimeBargeInMode.ButtonOnly;
        _settings.BargeInFastMode = BargeInFastMode;
        _settings.Save();
    }
}
