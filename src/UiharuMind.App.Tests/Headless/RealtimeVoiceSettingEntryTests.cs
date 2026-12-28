using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 实时语音的判停静音滑条在语音设置页里要有入口，且双向绑到配置（真控件、真模板）
/// </summary>
[Collection(HeadlessCollection.Name)]
public class RealtimeVoiceSettingEntryTests
{
    [Fact]
    public void AudioSettingPage_ShowsSilenceSlider_AndWritesBack() => HeadlessUi.Run(() =>
    {
        RealtimeVoiceSettingConfig settings = new();
        AudioEngineSettingData data = TestSettingsPages.Audio(new RecordingMessageService(), settings);
        Window window = new() { Width = 900, Height = 700, Content = new AudioEngineSettingView(data) };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        RealtimeVoiceSettingsView rowView = window.GetVisualDescendants().OfType<RealtimeVoiceSettingsView>().First();
        Slider slider = rowView.GetVisualDescendants().OfType<Slider>().First();
        Assert.Equal(1200, slider.Value);
        Assert.Equal(400, slider.Minimum);
        Assert.Equal(10_000, slider.Maximum);
        Assert.Equal(100, slider.TickFrequency);

        slider.Value = 6000;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(6000, settings.CommitSilenceMs);

        window.Close();
    });
}
