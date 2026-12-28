using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 实时语音的判停静音滑条（0.4–10 秒，默认 1.2 秒）与 M3 语音打断开关。改一项即落盘，下次进入实时语音生效
/// </summary>
public partial class RealtimeVoiceSettingsViewData : ObservableObject, IDisposable
{
    private readonly RealtimeVoiceSettingConfig _settings;
    private readonly SettingsWriteBack _writeBack;
    private readonly IMessageService? _messages;
    private bool _fastModeConfirmed; // 确认框已过，避免回写时再弹

    [ObservableProperty] private double _commitSilenceMs;
    [ObservableProperty] private bool _bargeInEnabled;
    [ObservableProperty] private int _bargeInTimingIndex;
    [ObservableProperty] private bool _bargeInFastMode;
    [ObservableProperty] private string _extraWakeWordsText = "";

    /// <param name="settings">实时语音配置</param>
    /// <param name="messages">确认弹窗服务；拿不到时开启极速打断不弹确认</param>
    /// <param name="engine">语音引擎；不给则不检查实时语音模型</param>
    /// <param name="store">语音模型包存储；不给则不能下载实时语音模型</param>
    /// <param name="post">把下载回调切回界面线程；默认投递到 Avalonia 调度线程</param>
    public RealtimeVoiceSettingsViewData(RealtimeVoiceSettingConfig settings, IMessageService? messages = null,
        AudioCppEngine? engine = null, IAudioCppPackageStore? store = null, Action<Action>? post = null)
    {
        _settings = settings;
        _messages = messages;
        _writeBack = new SettingsWriteBack(Apply);
        InitializeRealtimeModels(engine, store, post);
        // 回填照常走属性：闸门关着，不会在打开设置页的瞬间把配置重写一遍
        using (_writeBack.BeginLoad())
        {
            CommitSilenceMs = settings.CommitSilenceMs;
            BargeInEnabled = settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones;
            BargeInTimingIndex = (int)settings.BargeInTiming;
            BargeInFastMode = settings.BargeInFastMode;
            ExtraWakeWordsText = string.Join("，", settings.BargeInWakeWords);
        }
    }

    /// <summary>静音滑条下限（毫秒）</summary>
    public double CommitSilenceMinMs => RealtimeVoiceSettingConfig.CommitSilenceMinMs;

    /// <summary>静音滑条上限（毫秒）</summary>
    public double CommitSilenceMaxMs => RealtimeVoiceSettingConfig.CommitSilenceMaxMs;

    /// <summary>静音滑条步长（毫秒）</summary>
    public double CommitSilenceStepMs => RealtimeVoiceSettingConfig.CommitSilenceStepMs;

    /// <summary>滑条右侧的秒数文案</summary>
    public string CommitSilenceText => Loc.Text(LangKey.RealtimeSilenceValue, CommitSilenceMs / 1000.0);

    /// <summary>是否不是默认静音时长（单项恢复默认按钮显隐用）</summary>
    public bool IsCommitSilenceNotDefault =>
        (int)Math.Round(CommitSilenceMs) != RealtimeVoiceSettingConfig.DefaultCommitSilenceMs;

    /// <summary>是否开启了语音打断（单项恢复默认按钮显隐用）</summary>
    public bool IsBargeInNotDefault => BargeInEnabled;

    /// <summary>是否不是默认的打断时机（立即打断；单项恢复默认按钮显隐用）</summary>
    public bool IsBargeInTimingNotDefault => BargeInTimingIndex != (int)ERealtimeBargeInTiming.Immediate;

    /// <summary>极速打断是否可用：仅立即打断时机下有效（延迟打断本来就不提前取消）</summary>
    public bool IsBargeInFastEnabled =>
        BargeInEnabled && BargeInTimingIndex == (int)ERealtimeBargeInTiming.Immediate;

    /// <summary>是否开启了极速打断（单项恢复默认按钮显隐用）</summary>
    public bool IsBargeInFastNotDefault => BargeInFastMode;

    partial void OnCommitSilenceMsChanged(double value)
    {
        _writeBack.Save();
        OnPropertyChanged(nameof(CommitSilenceText));
        OnPropertyChanged(nameof(IsCommitSilenceNotDefault));
    }

    partial void OnBargeInEnabledChanged(bool value)
    {
        _writeBack.Save();
        OnPropertyChanged(nameof(IsBargeInNotDefault));
        OnPropertyChanged(nameof(IsBargeInFastEnabled));
    }

    partial void OnBargeInTimingIndexChanged(int value)
    {
        _writeBack.Save();
        OnPropertyChanged(nameof(IsBargeInTimingNotDefault));
        OnPropertyChanged(nameof(IsBargeInFastEnabled));
    }

    partial void OnExtraWakeWordsTextChanged(string value)
    {
        _writeBack.Save();
    }

    partial void OnBargeInFastModeChanged(bool value)
    {
        if (_writeBack.IsLoading)
        {
            OnPropertyChanged(nameof(IsBargeInFastNotDefault));
            return;
        }
        // 开启极速打断要弹一次确认（跳过复核会外放自打断）；确认前不落盘
        if (value && !_fastModeConfirmed && _messages != null)
        {
            _ = ConfirmFastModeAsync();
            return;
        }
        _writeBack.Save();
        OnPropertyChanged(nameof(IsBargeInFastNotDefault));
    }

    private async Task ConfirmFastModeAsync()
    {
        bool ok = await _messages!.ConfirmAsync(
            Loc.Text(LangKey.RealtimeBargeInFastConfirm), Loc.Text(LangKey.RealtimeBargeInFast));
        if (!ok)
        {
            using (_writeBack.BeginLoad()) BargeInFastMode = false;
            OnPropertyChanged(nameof(IsBargeInFastNotDefault));
            return;
        }
        _fastModeConfirmed = true;
        try
        {
            _writeBack.Save();
            OnPropertyChanged(nameof(IsBargeInFastNotDefault));
        }
        finally
        {
            _fastModeConfirmed = false;
        }
    }

    /// <summary>恢复默认静音时长（1.2 秒）</summary>
    [RelayCommand]
    private void ResetCommitSilence() => CommitSilenceMs = RealtimeVoiceSettingConfig.DefaultCommitSilenceMs;

    /// <summary>恢复默认打断方式（仅按钮，语音打断关闭）</summary>
    [RelayCommand]
    private void ResetBargeIn() => BargeInEnabled = false;

    /// <summary>恢复默认极速打断（关闭）</summary>
    [RelayCommand]
    private void ResetBargeInFast() => BargeInFastMode = false;

    /// <summary>恢复默认打断时机（立即打断）</summary>
    [RelayCommand]
    private void ResetBargeInTiming() => BargeInTimingIndex = (int)ERealtimeBargeInTiming.Immediate;

    private void Apply()
    {
        _settings.CommitSilenceMs = (int)Math.Clamp(Math.Round(CommitSilenceMs),
            RealtimeVoiceSettingConfig.CommitSilenceMinMs, RealtimeVoiceSettingConfig.CommitSilenceMaxMs);
        _settings.BargeInMode = BargeInEnabled
            ? ERealtimeBargeInMode.VoiceWithHeadphones
            : ERealtimeBargeInMode.ButtonOnly;
        _settings.BargeInTiming =
            (ERealtimeBargeInTiming)Math.Clamp(BargeInTimingIndex, 0, (int)ERealtimeBargeInTiming.AfterRecognition);
        _settings.BargeInFastMode = BargeInFastMode;
        _settings.BargeInWakeWords = ParseWakeWords(ExtraWakeWordsText);
        _settings.Save();
    }

    // 额外唤醒词：支持中英文逗号、顿号、分号分隔；去空去重（大小写不敏感）
    private static string[] ParseWakeWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Split([',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
