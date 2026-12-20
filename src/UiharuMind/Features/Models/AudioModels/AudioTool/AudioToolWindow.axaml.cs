using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.Core.Utils;
using UiharuMind.Features.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 音频工具窗口：和画图窗口一样从语音模型页的工具条打开，后台代码只管备齐服务与系统调用
/// </summary>
public partial class AudioToolWindow : Window
{
    // 合成结果先落在这，用户另存才成资产；不放档案目录，免得污染
    private static readonly string PreviewDirectory = Path.Combine(Path.GetTempPath(), "UiharuMind", "AudioTool");

    /// <summary>构造窗口（经 <see cref="ShowWindow"/> 打开）</summary>
    public AudioToolWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 打开音频工具窗口（不模态，可以开着边听边改）
    /// </summary>
    /// <param name="owner">父窗口</param>
    /// <param name="audio">语音服务</param>
    public static void ShowWindow(Window owner, AudioServices audio)
    {
        AudioToolWindow window = new();
        AudioToolViewData data = new(
            (path, subtitles, token) => AudioFileTranscriber.Shared.TranscribeAsync(path, subtitles, token),
            (text, style, path, token) => SpeechFileSynthesizer.Shared.SynthesizeAsync(text, style, path, token),
            audio.Player,
            new AudioToolActions(
                async () => (await App.FilesService.SelectFilesAsync(window, Loc.Text(LangKey.AudioToolAudioFile),
                    "*.wav", "*.mp3", "*.flac")).FirstOrDefault(),
                async () =>
                {
                    // 不按后缀挑：任意文件都让它选，是否文本、什么编码交给 TextFileCodec 按内容判
                    string? path = (await App.FilesService.SelectFilesAsync(window,
                        Loc.Text(LangKey.AudioToolTextFile), "*")).FirstOrDefault();
                    if (path == null) return null;
                    TextFileReadResult result = await TextFileCodec.ReadTextAsync(path, default);
                    if (!result.Success || result.Text is not { } text)
                    {
                        App.Services.GetRequiredService<IMessageService>().ShowNotification(
                            Loc.Text(LangKey.AudioToolTextFileInvalid, Path.GetFileName(path)),
                            severity: MessageSeverity.Error);
                        return null;
                    }

                    return text;
                },
                async name => (await App.FilesService.SaveFileAsync(window, name))?.LocalPath,
                async name => (await App.FilesService.SaveFileAsync(window, name))?.LocalPath,
                path => App.FilesService.OpenFolder(path)),
            // 音色候选取「音色库 + 模型页里给各模型配过的音色」，都是用户自己配过的，比手输靠谱
            VoiceLibrary.Shared.List().Select(x => x.Name)
                .Concat(AudioCppSettingConfig.Current.TtsVoices.Values)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            PreviewDirectory,
            App.Services.GetRequiredService<IMessageService>());
        window.DataContext = data;
        window.Closed += (_, _) => data.Dispose();
        // 主窗口收在托盘时不挂父窗口，否则 Show 直接抛
        if (owner.IsVisible) window.Show(owner);
        else window.Show();
    }
}
