using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 音频工具做什么
/// </summary>
public enum EAudioToolMode
{
    /// <summary>把音频转成文字</summary>
    Transcribe,

    /// <summary>把文字合成语音</summary>
    Synthesize
}

/// <summary>
/// 模式切换里的一项
/// </summary>
/// <param name="Mode">模式</param>
/// <param name="Title">显示名</param>
public sealed record AudioToolModeOption(EAudioToolMode Mode, string Title);

/// <summary>
/// 音色下拉里的一项：Id 为空表示默认
/// </summary>
/// <param name="Id">音色 id</param>
/// <param name="DisplayName">显示名</param>
public sealed record AudioToolVoiceOption(string Id, string DisplayName);

/// <summary>
/// 模型下拉里的一项：Provider 与 Model 都为空表示「默认」（用哪个跟应用设置走）；
/// 本地模型两个都填（Provider 指到本地引擎），在线服务只填 Provider
/// </summary>
/// <param name="Provider">用哪个：本地引擎 id 或在线服务 id；null 跟默认</param>
/// <param name="Model">本地模型 id；null 由引擎按语种挑</param>
/// <param name="DisplayName">显示名</param>
public sealed record AudioToolModelOption(string? Provider, string? Model, string DisplayName);

/// <summary>
/// 音频工具里要走界面的动作，由组装入口备齐
/// </summary>
/// <param name="PickAudio">挑一个音频文件；取消为 null</param>
/// <param name="PickTextFile">挑一个文本文件并按编码探测读出正文；取消或不是文本为 null</param>
/// <param name="SaveText">存文本，参数是建议文件名；返回路径，取消为 null</param>
/// <param name="SaveAudio">存音频，参数是建议文件名；返回路径，取消为 null</param>
/// <param name="OpenFolder">打开目录</param>
public sealed record AudioToolActions(
    Func<Task<string?>> PickAudio,
    Func<Task<string?>> PickTextFile,
    Func<string, Task<string?>> SaveText,
    Func<string, Task<string?>> SaveAudio,
    Action<string> OpenFolder);

/// <summary>
/// 音频工具的外壳：只管页签切换、界面动作与生命周期。合成、转写各有独立数据层模型，
/// 自己的队列、取消、结果互不干扰；切页签和关窗口都不会动在途的活
/// </summary>
public partial class AudioToolViewData : ObservableObject, IDisposable
{
    private readonly AudioSynthesizeModel _synthesize;
    private readonly AudioTranscribeModel _transcribe;
    private readonly Action<string> _openFolder;
    private readonly string _outputDirectory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranscribeMode), nameof(IsSynthesizeMode), nameof(SelectedModeOption),
        nameof(IsWorking), nameof(StatusText))]
    private EAudioToolMode _mode = EAudioToolMode.Synthesize; //默认停在第一个页签：文字转语音

    /// <summary>构造音频工具的数据，所有服务与系统调用都由组装入口备齐</summary>
    /// <param name="transcribe">转写：文件、要不要字幕时间轴、选了哪个模型、取消 → 结果</param>
    /// <param name="synthesize">合成：文字、声音、存到哪、取消 → 结果</param>
    /// <param name="player">放合成结果</param>
    /// <param name="actions">界面上挑文件、存文件、开目录的动作</param>
    /// <param name="voiceOptions">可选音色（音色库 + 模型页配过的）；空为默认</param>
    /// <param name="outputDirectory">合成结果先落在这，用户另存才成资产</param>
    /// <param name="messages">提示</param>
    /// <param name="ttsModelOptions">可选合成模型（本地模型 + 在线服务）；null 只剩「默认」</param>
    /// <param name="asrModelOptions">可选识别模型（本地模型 + 在线服务）；null 只剩「默认」</param>
    /// <param name="preview">音色试听；null 不显示试听按钮</param>
    public AudioToolViewData(
        Func<string, bool, AudioToolModelOption?, IProgress<AudioWorkProgress>?, CancellationToken, Task<Transcript>>
            transcribe,
        Func<string, SpeechStyle?, string, IProgress<AudioWorkProgress>?, CancellationToken, Task<SpeechFile>>
            synthesize, IAudioPlayer player,
        AudioToolActions actions, IReadOnlyList<string> voiceOptions, string outputDirectory,
        IMessageService messages, IReadOnlyList<AudioToolModelOption>? ttsModelOptions = null,
        IReadOnlyList<AudioToolModelOption>? asrModelOptions = null, AudioToolPreview? preview = null)
    {
        _openFolder = actions.OpenFolder;
        _outputDirectory = outputDirectory;
        AudioToolModelOption defaultModel = new(null, null, Loc.Text(LangKey.AudioVoiceDefault));
        _synthesize = new AudioSynthesizeModel(synthesize, actions.PickTextFile, actions.SaveAudio, player,
            voiceOptions, [defaultModel, .. ttsModelOptions ?? []], outputDirectory, messages, preview);
        _transcribe = new AudioTranscribeModel(transcribe, actions.PickAudio, actions.SaveText,
            [defaultModel, .. asrModelOptions ?? []], messages);
        _synthesize.PropertyChanged += OnChildChanged;
        _transcribe.PropertyChanged += OnChildChanged;
    }

    /// <summary>模式切换</summary>
    public IReadOnlyList<AudioToolModeOption> Modes { get; } =
    [
        new(EAudioToolMode.Synthesize, Loc.Text(LangKey.AudioToolSynthesizeMode)),
        new(EAudioToolMode.Transcribe, Loc.Text(LangKey.AudioToolTranscribeMode))
    ];

    public AudioToolModeOption SelectedModeOption
    {
        get => Modes.First(x => x.Mode == Mode);
        set
        {
            if (value != null) Mode = value.Mode;
        }
    }

    public bool IsTranscribeMode => Mode == EAudioToolMode.Transcribe;

    public bool IsSynthesizeMode => Mode == EAudioToolMode.Synthesize;

    // 状态栏跟随当前页签：两个子模型各报各的，互不覆盖
    public string StatusText => IsSynthesizeMode ? _synthesize.StatusText : _transcribe.StatusText;

    public bool IsWorking => IsSynthesizeMode ? _synthesize.IsWorking : _transcribe.IsWorking;

    // 进度跟随当前页签（与状态栏同一套）
    public string ProgressDetail => IsSynthesizeMode ? _synthesize.ProgressDetail : _transcribe.ProgressDetail;

    public double ProgressValue => IsSynthesizeMode ? _synthesize.ProgressValue : _transcribe.ProgressValue;

    public double ProgressMaximum => IsSynthesizeMode ? _synthesize.ProgressMaximum : _transcribe.ProgressMaximum;

    public bool ProgressIndeterminate =>
        IsSynthesizeMode ? _synthesize.ProgressIndeterminate : _transcribe.ProgressIndeterminate;

    /// <summary>
    /// 状态栏文字：跑动中把「处理中…」与进度并在一条，免得同一个意思分两行说两遍
    /// </summary>
    public string StatusDisplay => IsWorking && ProgressDetail.Length > 0
        ? StatusText + " · " + ProgressDetail
        : StatusText;

    /// <summary>真关窗（应用退出、LRU 清缓存）才停两边的活；普通关窗只是隐藏，活照跑</summary>
    public void Dispose()
    {
        _synthesize.PropertyChanged -= OnChildChanged;
        _transcribe.PropertyChanged -= OnChildChanged;
        _synthesize.Dispose();
        _transcribe.Dispose();
    }

    /// <summary>用一个音频文件当转写输入（拖进来也走这），作废转写页上一次结果</summary>
    /// <param name="path">音频文件</param>
    public void ApplyAudio(string path) => _transcribe.ApplyAudio(path);

    /// <summary>用一段文字当合成输入（拖文本文件进来也走这），作废合成页上一次结果</summary>
    /// <param name="text">要合成的文字</param>
    public void ApplyText(string text) => _synthesize.ApplyText(text);

    // -------- 合成页：属性与命令转发给独立的数据层模型 --------
    public IReadOnlyList<AudioToolVoiceOption> Voices => _synthesize.Voices;

    public AudioToolVoiceOption SelectedVoice
    {
        get => _synthesize.SelectedVoice;
        set => _synthesize.SelectedVoice = value;
    }

    public IReadOnlyList<AudioToolModelOption> TtsModels => _synthesize.TtsModels;

    public AudioToolModelOption SelectedTtsModel
    {
        get => _synthesize.SelectedTtsModel;
        set => _synthesize.SelectedTtsModel = value;
    }

    public string SpeakText
    {
        get => _synthesize.SpeakText;
        set => _synthesize.SpeakText = value;
    }

    /// <summary>合成结果列表，最新在最前；每条可独立试听、另存</summary>
    public System.Collections.ObjectModel.ObservableCollection<AudioToolClip> Clips => _synthesize.Clips;

    public string? ResultPath
    {
        get => _synthesize.ResultPath;
        set => _synthesize.ResultPath = value;
    }

    public string ResultDurationText
    {
        get => _synthesize.ResultDurationText;
        set => _synthesize.ResultDurationText = value;
    }

    public bool IsPlaying => _synthesize.IsPlaying;

    public bool IsPreviewingVoice => _synthesize.IsPreviewingVoice;

    public bool CanPreviewVoice => _synthesize.CanPreviewVoice;

    public bool HasResult => _synthesize.HasResult;

    public bool CanSynthesize => _synthesize.CanSynthesize;

    public bool CanSaveAudio => _synthesize.CanSaveAudio;

    public string ResultName => _synthesize.ResultName;

    public IAsyncRelayCommand PickTextCommand => _synthesize.PickTextCommand;

    public IAsyncRelayCommand SynthesizeCommand => _synthesize.SynthesizeCommand;

    public IAsyncRelayCommand SynthesizeAndSaveCommand => _synthesize.SynthesizeAndSaveCommand;

    public IAsyncRelayCommand SaveAudioCommand => _synthesize.SaveAudioCommand;

    public IAsyncRelayCommand PlayCommand => _synthesize.PlayCommand;

    // 列表里每条结果各自试听、另存（参数是那一条 AudioToolClip）
    public IAsyncRelayCommand<AudioToolClip> PlayClipCommand => _synthesize.PlayClipCommand;

    public IAsyncRelayCommand<AudioToolClip> SaveClipCommand => _synthesize.SaveClipCommand;

    public IAsyncRelayCommand PreviewVoiceCommand => _synthesize.PreviewVoiceCommand;

    // -------- 转写页 --------
    public IReadOnlyList<AudioToolModelOption> AsrModels => _transcribe.AsrModels;

    public AudioToolModelOption SelectedAsrModel
    {
        get => _transcribe.SelectedAsrModel;
        set => _transcribe.SelectedAsrModel = value;
    }

    public string AudioPath
    {
        get => _transcribe.AudioPath;
        set => _transcribe.AudioPath = value;
    }

    public bool Subtitles
    {
        get => _transcribe.Subtitles;
        set => _transcribe.Subtitles = value;
    }

    public string TranscriptText
    {
        get => _transcribe.TranscriptText;
        set => _transcribe.TranscriptText = value;
    }

    public bool HasTranscript => _transcribe.HasTranscript;

    public bool CanTranscribe => _transcribe.CanTranscribe;

    public bool CanSaveText => _transcribe.CanSaveText;

    public IAsyncRelayCommand PickAudioCommand => _transcribe.PickAudioCommand;

    public IAsyncRelayCommand TranscribeCommand => _transcribe.TranscribeCommand;

    public IAsyncRelayCommand TranscribeAndSaveCommand => _transcribe.TranscribeAndSaveCommand;

    public IAsyncRelayCommand SaveTextCommand => _transcribe.SaveTextCommand;

    /// <summary>只停当前页签的在途活，另一页照跑</summary>
    [RelayCommand]
    private void Stop()
    {
        if (IsSynthesizeMode) _synthesize.StopCommand.Execute(null);
        else _transcribe.StopCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        System.IO.Directory.CreateDirectory(_outputDirectory);
        _openFolder(_outputDirectory);
    }

    // 子模型的属性通知直接往外转；同名属性在界面上看到的就是对应页签那一套
    private void OnChildChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(e.PropertyName);
        // 这两个变了，合并出来的状态文字也得跟着变
        if (e.PropertyName is nameof(AudioSynthesizeModel.ProgressDetail) or nameof(AudioSynthesizeModel.StatusText))
            OnPropertyChanged(nameof(StatusDisplay));
    }
}
