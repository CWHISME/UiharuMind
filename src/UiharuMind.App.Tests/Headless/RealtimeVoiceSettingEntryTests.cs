using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// M2：实时语音的判停档位在语音设置页里要有入口，且下拉框双向绑到配置（真控件、真模板）
/// </summary>
[Collection(HeadlessCollection.Name)]
public class RealtimeVoiceSettingEntryTests
{
    [Fact]
    public void AudioSettingPage_ShowsSilencePreset_AndWritesBack() => HeadlessUi.Run(() =>
    {
        RealtimeVoiceSettingConfig settings = new();
        AudioEngineSettingData data = TestSettingsPages.Audio(new RecordingMessageService(), settings);
        Window window = new() { Width = 900, Height = 700, Content = new AudioEngineSettingView(data) };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        RealtimeVoiceSettingsView rowView = window.GetVisualDescendants().OfType<RealtimeVoiceSettingsView>().First();
        ComboBox combo = rowView.GetVisualDescendants().OfType<ComboBox>().First();
        Assert.Equal((int)ECommitSilencePreset.Steady, combo.SelectedIndex); // 默认稳

        combo.SelectedIndex = (int)ECommitSilencePreset.Balanced;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ECommitSilencePreset.Balanced, settings.CommitSilencePreset);
        Assert.Equal(900, settings.CommitSilenceMs);

        window.Close();
    });
}
