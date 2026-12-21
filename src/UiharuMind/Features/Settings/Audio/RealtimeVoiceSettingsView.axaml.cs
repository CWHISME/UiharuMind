using Avalonia.Controls;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 实时语音判停档位那一行（放进引擎页的「运行参数」节，跟在 audio.cpp 参数后面）
/// </summary>
public partial class RealtimeVoiceSettingsView : UserControl
{
    public RealtimeVoiceSettingsView()
    {
        InitializeComponent();
    }
}
