using Avalonia.Controls;
using UiharuMind.Features.Models;
using UiharuMind.Features.Settings.Engines;
using UiharuMind.Generated;
using UiharuMind.Shared.Shell;

namespace UiharuMind.Features.Settings.Audio;

/// <summary>
/// 本地模型（语音）页：骨架见 <see cref="LocalEngineSettingView"/>，这里只给文案、运行参数与实时语音档位
/// </summary>
public sealed class AudioEngineSettingView : LocalEngineSettingView
{
    private static readonly LocalEngineSettingTexts Texts = new(LangKey.AudioEngineTitle, LangKey.AudioEngineDesc,
        LangKey.AudioModelsTitle, LangKey.AudioModelsDesc, LangKey.AudioManageModels, LangKey.AudioManageModelsDesc,
        LangKey.AudioManageModelsBtn, LangKey.AudioRuntimeTitle, LangKey.AudioRuntimeDesc);

    public AudioEngineSettingView() : this(App.ViewModel.GetViewModel<SettingViewModel>().AudioEngineSettingData)
    {
    }

    /// <param name="viewModel">页数据（无头测试自备）</param>
    public AudioEngineSettingView(AudioEngineSettingData viewModel) : base(Texts, "AudioEngineSetting", viewModel.Engine,
        ComposeRuntime(viewModel),
        () => App.ShowMainPage<ModelPageData>(MenuPages.MenuModelKey)?.ShowAudioModels())
    {
    }

    // 「运行参数」节里先 audio.cpp 的启动参数，再跟实时语音的判停档位（各管一份配置，所以分成两个控件）
    private static Control ComposeRuntime(AudioEngineSettingData viewModel)
    {
        StackPanel panel = new();
        panel.Children.Add(new AudioCppRuntimeSettingsView { DataContext = viewModel.Runtime });
        panel.Children.Add(new RealtimeVoiceSettingsView { DataContext = viewModel.Realtime });
        return panel;
    }
}
