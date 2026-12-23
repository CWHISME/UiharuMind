using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 实时语音判停档位与实时语音模型包那一组设置行（放进引擎页的「运行参数」节，跟在 audio.cpp 参数后面）
/// </summary>
public partial class RealtimeVoiceSettingsView : UserControl
{
    public RealtimeVoiceSettingsView()
    {
        InitializeComponent();
    }

    // 每次进入设置页都重读引擎 spec 与本机安装状态（可能在别处装过、删过模型包）
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (DataContext is RealtimeVoiceSettingsViewData data) _ = data.RefreshAsync();
    }
}
