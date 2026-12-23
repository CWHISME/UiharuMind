using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 语音设置页的实时语音模型一栏：进入页面即读状态，点下载把两个未装的包入队（真控件、真绑定）
/// </summary>
[Collection(HeadlessCollection.Name)]
public class RealtimeVoiceModelEntryTests
{
    [Fact]
    public void AudioSettingPage_ShowsRealtimeModels_AndDownloadEnqueuesBoth() =>
        HeadlessUi.RunAsync(async () =>
        {
            using TestAudioEngine audio = new(realtimeSpecs: true);
            RecordingPackageStore store = new();
            RecordingMessageService messages = new();
            AudioEngineSettingData data = new(messages, audio.Engine, _ => { }, new RealtimeVoiceSettingConfig(), store);
            Window window = new() { Width = 900, Height = 700, Content = new AudioEngineSettingView(data) };
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            RealtimeVoiceSettingsView view = window.GetVisualDescendants().OfType<RealtimeVoiceSettingsView>().Single();
            await Settle(() => data.Realtime.VadModelStatus == Loc.Text(LangKey.RealtimeModelsNotInstalled));
            Assert.Equal(Loc.Text(LangKey.RealtimeModelsNotInstalled), data.Realtime.SmartTurnModelStatus);

            Button button = view.GetVisualDescendants().OfType<Button>()
                .Single(x => x.Content is string text && text == Loc.Text(LangKey.RealtimeModelsDownload));
            Assert.True(button.IsEnabled);

            button.Command!.Execute(button.CommandParameter);
            await Settle(() => store.EnqueueCalls.Count == 2);
            Assert.Equal(["firered_stream_vad_f32", "smart_turn_v3_2_f32"], store.EnqueueCalls.Select(x => x.Id));
            window.Close();
        });

    private static async Task Settle(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }

        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "界面没在 2 秒内到位");
    }
}
