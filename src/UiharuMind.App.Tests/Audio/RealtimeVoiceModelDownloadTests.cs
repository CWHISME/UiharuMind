using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Settings.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Audio;

/// <summary>
/// 实时语音模型包入口：两个 audio_tools 包（FireRed Stream-VAD / Smart Turn v3.2）的状态与下载请求
/// </summary>
public class RealtimeVoiceModelDownloadTests
{
    private const string VadId = "firered_stream_vad_f32";
    private const string SmartTurnId = "smart_turn_v3_2_f32";

    [Fact]
    public async Task MissingModels_ButtonEnabled_AndDownloadEnqueuesBothPackages()
    {
        using TestAudioEngine audio = new(realtimeSpecs: true);
        RecordingPackageStore store = new();
        RecordingMessageService messages = new();
        using RealtimeVoiceSettingsViewData data = NewData(audio, store, messages);

        await data.RefreshAsync();

        Assert.True(data.CanDownloadRealtimeModels);
        Assert.False(data.IsRealtimeModelsDownloading);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsDownload), data.RealtimeModelActionText);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsNotInstalled), data.VadModelStatus);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsNotInstalled), data.SmartTurnModelStatus);

        await data.DownloadRealtimeModelsCommand.ExecuteAsync(null);

        Assert.Equal([VadId, SmartTurnId], store.EnqueueCalls.Select(x => x.Id));
        Assert.Empty(messages.Notifications);
    }

    [Fact]
    public async Task PartialInstalled_SkipsInstalledPackage_AndEnqueuesMissingOne()
    {
        using TestAudioEngine audio = new(realtimeSpecs: true);
        RecordingPackageStore store = new();
        store.MarkInstalled(VadId);
        using RealtimeVoiceSettingsViewData data = NewData(audio, store, new RecordingMessageService());

        await data.RefreshAsync();

        Assert.True(data.CanDownloadRealtimeModels);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsInstalled), data.VadModelStatus);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsNotInstalled), data.SmartTurnModelStatus);

        await data.DownloadRealtimeModelsCommand.ExecuteAsync(null);

        Assert.Equal([SmartTurnId], store.EnqueueCalls.Select(x => x.Id));
    }

    [Fact]
    public async Task AllInstalled_ShowsInstalled_AndDisablesDownload()
    {
        using TestAudioEngine audio = new(realtimeSpecs: true);
        RecordingPackageStore store = new();
        store.MarkInstalled(VadId, SmartTurnId);
        using RealtimeVoiceSettingsViewData data = NewData(audio, store, new RecordingMessageService());

        await data.RefreshAsync();

        Assert.Equal(Loc.Text(LangKey.RealtimeModelsInstalled), data.VadModelStatus);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsInstalled), data.SmartTurnModelStatus);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsInstalled), data.RealtimeModelActionText);
        Assert.False(data.CanDownloadRealtimeModels);

        await data.DownloadRealtimeModelsCommand.ExecuteAsync(null);

        Assert.Empty(store.EnqueueCalls);
    }

    [Fact]
    public async Task EnqueueFailure_ShowsErrorNotification_AndKeepsButtonAvailable()
    {
        using TestAudioEngine audio = new(realtimeSpecs: true);
        RecordingPackageStore store = new()
        {
            EnqueueError = new InvalidDataException("Package 'firered_stream_vad_f32' is incomplete in the repository.")
        };
        RecordingMessageService messages = new();
        using RealtimeVoiceSettingsViewData data = NewData(audio, store, messages);

        await data.RefreshAsync();
        await data.DownloadRealtimeModelsCommand.ExecuteAsync(null);

        Assert.Equal(2, store.EnqueueCalls.Count);
        Assert.Equal(2, messages.Notifications.Count);
        Assert.All(messages.Notifications, x => Assert.Equal(MessageSeverity.Error, x.Severity));
        Assert.Contains("incomplete", messages.Notifications[0].Message);
        Assert.True(data.CanDownloadRealtimeModels);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsNotInstalled), data.VadModelStatus);
    }

    [Fact]
    public async Task MissingPackagesInSpec_ShowsMissingStatus_AndMissingPackageNotification()
    {
        using TestAudioEngine audio = new(); // spec 里没有实时语音两个 audio_tools 家族
        RecordingPackageStore store = new();
        RecordingMessageService messages = new();
        using RealtimeVoiceSettingsViewData data = NewData(audio, store, messages);

        await data.RefreshAsync();

        Assert.Equal(Loc.Text(LangKey.RealtimeModelsMissing), data.VadModelStatus);
        Assert.Equal(Loc.Text(LangKey.RealtimeModelsMissing), data.SmartTurnModelStatus);

        await data.DownloadRealtimeModelsCommand.ExecuteAsync(null);

        Assert.Empty(store.EnqueueCalls);
        (string message, MessageSeverity severity) = Assert.Single(messages.Notifications);
        Assert.Equal(MessageSeverity.Error, severity);
        Assert.Contains("FireRed Stream-VAD", message);
        Assert.Contains("Smart Turn v3.2", message);
    }

    private static RealtimeVoiceSettingsViewData NewData(TestAudioEngine audio, RecordingPackageStore store,
        RecordingMessageService messages) =>
        new(new RealtimeVoiceSettingConfig(), messages, audio.Engine, store, post: action => action());
}
