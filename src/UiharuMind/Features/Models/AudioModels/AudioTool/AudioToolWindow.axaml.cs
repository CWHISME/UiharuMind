using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.Core.Utils;
using UiharuMind.Features.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.WindowManagement;
using UiharuMind.Shared.Windows;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 音频工具窗口：和画图窗口一样从语音模型页的工具条打开。走 <see cref="UIManager"/> 复用，
/// 关窗只是隐藏——在途的活与试听照旧，只有应用退出才真停。后台代码只管备齐服务与系统调用
/// </summary>
public partial class AudioToolWindow : UiharuWindowBase
{
    // 合成结果先落在这，用户另存才成资产；不放档案目录，免得污染
    private static readonly string PreviewDirectory = Path.Combine(Path.GetTempPath(), "UiharuMind", "AudioTool");

    public override bool IsCacheWindow => true;

    /// <summary>构造窗口（经 <see cref="ShowWindow"/> 打开）</summary>
    public AudioToolWindow()
    {
        InitializeComponent();
        // 整窗接拖放：音频文件当转写输入，文本文件当合成输入
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>
    /// 打开音频工具窗口（复用同一扇，不模态，可以开着边听边改）
    /// </summary>
    /// <param name="audio">语音服务</param>
    public static void ShowWindow(AudioServices audio) =>
        UIManager.ShowWindow<AudioToolWindow>(onCreateCallback: window => window.CreateData(audio));

    // 只在首次创建时装数据；复用时不重建，免得把两个页签在跑的活丢掉
    private void CreateData(AudioServices audio)
    {
        AudioToolViewData data = new(
            async (path, subtitles, model, progress, token) =>
            {
                IAudioProvider provider = AudioRouter.Shared.Resolve(EAudioCapability.Asr, model?.Provider);
                return await new AudioFileTranscriber(() => provider, model: model?.Model)
                    .TranscribeAsync(path, subtitles, token, progress);
            },
            (text, style, path, progress, token) =>
                SpeechFileSynthesizer.Shared.SynthesizeAsync(text, style, path, token, progress),
            audio.Player,
            new AudioToolActions(
                async () => (await App.FilesService.SelectFilesAsync(this, Loc.Text(LangKey.AudioToolAudioFile),
                    "*.wav", "*.mp3", "*.flac")).FirstOrDefault(),
                async () =>
                {
                    // 不按后缀挑：任意文件都让它选，是否文本、什么编码交给 TextFileCodec 按内容判
                    string? path = (await App.FilesService.SelectFilesAsync(this,
                        Loc.Text(LangKey.AudioToolTextFile), "*")).FirstOrDefault();
                    return path == null ? null : await ReadTextFileAsync(path);
                },
                async name => (await App.FilesService.SaveFileAsync(this, name))?.LocalPath,
                async name => (await App.FilesService.SaveFileAsync(this, name))?.LocalPath,
                path => App.FilesService.OpenFolder(path)),
            // 音色候选取「音色库 + 模型页里给各模型配过的音色」，都是用户自己配过的，比手输靠谱
            VoiceLibrary.Shared.List().Select(x => x.Name)
                .Concat(AudioCppSettingConfig.Current.TtsVoices.Values)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            PreviewDirectory,
            App.Services.GetRequiredService<IMessageService>(),
            BuildModelOptions(EAudioCapability.Tts, EAudioCppTask.Tts),
            BuildModelOptions(EAudioCapability.Asr, EAudioCppTask.Asr),
            // 音色试听跟模型页、消息朗读同一路：点同一音色再点是停，新的打断旧的
            new AudioToolPreview(
                (owner, text, style) => audio.ReadAloud.ToggleAsync(owner, text, style, preview: true),
                audio.ReadAloud.Stop));
        DataContext = data;
        Closed += (_, _) => data.Dispose(); //只有真关才停活；缓存隐藏不触发 Closed
    }

    // 模型候选：本地模型（指到本地引擎）+ 配置好的在线服务；「默认」那项由数据自己补
    private static List<AudioToolModelOption> BuildModelOptions(EAudioCapability task, EAudioCppTask cppTask)
    {
        List<AudioToolModelOption> options = [];
        options.AddRange(AudioCppEngine.Shared.Models.GetModels()
            .Where(x => x.Task == cppTask.ToConfigName())
            .Select(x => new AudioToolModelOption(AudioCppProvider.LocalId, x.Id, x.Id)));
        options.AddRange(AudioRouter.Shared.Services(task)
            .Where(x => x.IsConfigured)
            .Select(x => new AudioToolModelOption(x.Id, null, x.Name)));
        return options;
    }

    // 按内容探测编码读正文；不是文本给提示并返回 null
    private static async Task<string?> ReadTextFileAsync(string path)
    {
        TextFileReadResult result = await TextFileCodec.ReadTextAsync(path, default);
        if (result.Success && result.Text is { } text) return text;
        App.Services.GetRequiredService<IMessageService>().ShowNotification(
            Loc.Text(LangKey.AudioToolTextFileInvalid, Path.GetFileName(path)),
            severity: MessageSeverity.Error);
        return null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Formats.Any(f => f == DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    // 按文件类型落位：音频文件进转写页，其余按文本进合成页，正好用它填哪个页签不用问
    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not AudioToolViewData data) return;
        string? path = e.DataTransfer.Items
            .Select(x => (x.TryGetRaw(DataFormat.File) as IStorageItem)?.TryGetLocalPath())
            .OfType<string>().FirstOrDefault();
        e.Handled = true;
        if (path == null) return;
        if (IsAudioFile(path))
        {
            data.Mode = EAudioToolMode.Transcribe;
            data.ApplyAudio(path);
        }
        else if (await ReadTextFileAsync(path) is { } text)
        {
            data.Mode = EAudioToolMode.Synthesize;
            data.ApplyText(text);
        }
    }

    private static bool IsAudioFile(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);
    }
}
