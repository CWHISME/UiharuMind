using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Models.AudioModels.Voices;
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
/// 音频工具里要走界面的动作，由组装入口备齐
/// </summary>
/// <param name="PickAudio">挑一个音频文件；取消为 null</param>
/// <param name="PickTextFile">挑一个文本文件并按内容探测编码读出正文；取消或不是文本为 null</param>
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
/// 音频工具：把音频转成文字，或把文字合成语音。两条路都走 AudioExtension 用的那套服务，
/// 结果先在窗里预览，再另存成文件
/// </summary>
public partial class AudioToolViewData : ObservableObject, IDisposable
{
    private readonly Func<string, bool, CancellationToken, Task<Transcript>> _transcribe;
    private readonly Func<string, SpeechStyle?, string, CancellationToken, Task<SpeechFile>> _synthesize;
    private readonly AudioToolActions _actions;
    private readonly IMessageService _messages;
    private readonly VoiceClipPlayer _clips;
    private readonly object _previewOwner = new(); //试听合成结果的播放归属
    private readonly string _outputDirectory;
    private CancellationTokenSource? _work; //转写、合成这些后台活，关窗时取消
    private int _generation; //代际号：取消后在途回调即便照常返回也丢弃
    private Transcript? _transcript;
    private byte[]? _previewWav;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranscribeMode), nameof(IsSynthesizeMode), nameof(SelectedModeOption))]
    private EAudioToolMode _mode = EAudioToolMode.Synthesize; //默认停在第一个页签：文字转语音

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTranscribe))]
    [NotifyCanExecuteChangedFor(nameof(TranscribeCommand), nameof(TranscribeAndSaveCommand))]
    private string _audioPath = "";

    [ObservableProperty] private bool _subtitles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranscript), nameof(CanSaveText))]
    [NotifyCanExecuteChangedFor(nameof(SaveTextCommand))]
    private string _transcriptText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSynthesize))]
    [NotifyCanExecuteChangedFor(nameof(SynthesizeCommand), nameof(SynthesizeAndSaveCommand))]
    private string _speakText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTranscribe), nameof(CanSynthesize))]
    [NotifyCanExecuteChangedFor(nameof(TranscribeCommand), nameof(TranscribeAndSaveCommand), nameof(SynthesizeCommand),
        nameof(SynthesizeAndSaveCommand), nameof(SaveTextCommand), nameof(SaveAudioCommand))]
    private bool _isWorking;

    [ObservableProperty] private string _statusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult), nameof(CanSaveAudio), nameof(ResultName))]
    [NotifyCanExecuteChangedFor(nameof(SaveAudioCommand))]
    private string? _resultPath;

    [ObservableProperty] private string _resultDurationText = "";
    [ObservableProperty] private bool _isPlaying;

    /// <summary>构造音频工具的数据，所有服务与系统调用都由组装入口备齐</summary>
    /// <param name="transcribe">转写：文件、要不要字幕时间轴、取消 → 结果</param>
    /// <param name="synthesize">合成：文字、声音、存到哪、取消 → 结果</param>
    /// <param name="player">试听合成结果</param>
    /// <param name="actions">界面上挑文件、存文件、开目录的动作</param>
    /// <param name="voiceOptions">可选音色（音色库 + 模型页配过的）；空为默认</param>
    /// <param name="outputDirectory">合成结果先落在这，用户另存才成资产</param>
    /// <param name="messages">提示</param>
    public AudioToolViewData(Func<string, bool, CancellationToken, Task<Transcript>> transcribe,
        Func<string, SpeechStyle?, string, CancellationToken, Task<SpeechFile>> synthesize, IAudioPlayer player,
        AudioToolActions actions, IReadOnlyList<string> voiceOptions, string outputDirectory,
        IMessageService messages)
    {
        _transcribe = transcribe;
        _synthesize = synthesize;
        _actions = actions;
        _outputDirectory = outputDirectory;
        _messages = messages;
        _clips = new VoiceClipPlayer(player);
        _clips.Changed += OnClipsChanged;
        Voices =
        [
            new AudioToolVoiceOption("", Loc.Text(LangKey.AudioVoiceDefault)),
            .. voiceOptions.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal)
                .Select(x => new AudioToolVoiceOption(x, x))
        ];
        _selectedVoice = Voices[0];
    }

    /// <summary>
    /// 音色候选：第一项是「默认」，后面是音色库和模型已配音色
    /// </summary>
    public IReadOnlyList<AudioToolVoiceOption> Voices { get; }

    [ObservableProperty] private AudioToolVoiceOption _selectedVoice;

    /// <summary>
    /// 模式切换
    /// </summary>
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

    public bool HasTranscript => TranscriptText.Length > 0;

    public bool HasResult => ResultPath != null;

    /// <summary>结果卡片上显示的名字：友好标签，完整路径放提示里</summary>
    public string ResultName => ResultPath == null ? "" : Loc.Text(LangKey.AudioToolResultName);

    public bool CanTranscribe => AudioPath.Length > 0 && !IsWorking;

    public bool CanSynthesize => SpeakText.Trim().Length > 0 && !IsWorking;

    public bool CanSaveText => HasTranscript && !IsWorking;

    public bool CanSaveAudio => ResultPath != null && !IsWorking;

    partial void OnModeChanged(EAudioToolMode value)
    {
        _generation++; //在途结果作废，即便底层不理 cancel 也不写进新模式的界面
        _work?.Cancel();
        _clips.Stop();
    }

    /// <summary>
    /// 关窗：停试听、取消后台活
    /// </summary>
    public void Dispose()
    {
        _work?.Cancel();
        _clips.Stop();
        _clips.Changed -= OnClipsChanged;
    }

    [RelayCommand]
    private async Task PickAudio()
    {
        if (IsWorking) return;
        string? path = await _actions.PickAudio();
        if (path == null) return;
        AudioPath = path;
        _transcript = null;
        TranscriptText = "";
        StatusText = "";
    }

    // 挑文本文件：内容由组装入口按编码探测读出，不看后缀；换文件就作废上一次的结果
    [RelayCommand]
    private async Task PickText()
    {
        if (IsWorking) return;
        string? text = await _actions.PickTextFile();
        if (text == null) return;
        SpeakText = text;
        ResultPath = null;
        ResultDurationText = "";
        _previewWav = null;
        StatusText = "";
    }

    // 先问存哪再转写，一步到位落盘；不做预览
    [RelayCommand(CanExecute = nameof(CanTranscribe))]
    private async Task TranscribeAndSave()
    {
        if (!CanTranscribe) return;
        string stem = Path.GetFileNameWithoutExtension(AudioPath) is { Length: > 0 } value ? value : "transcript";
        string? target = await _actions.SaveText(stem + ".txt");
        if (target == null) return;
        await Run(async (token, generation) =>
        {
            Transcript result = await _transcribe(AudioPath, Subtitles, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            await WriteTranscript(result, result.Text, target, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            StatusText = Loc.Text(LangKey.AudioToolSaved, target);
        }, LangKey.AudioToolTranscribeFailed);
    }

    [RelayCommand(CanExecute = nameof(CanTranscribe))]
    private async Task Transcribe() => await Run(async (token, generation) =>
    {
        Transcript result = await _transcribe(AudioPath, Subtitles, token);
        if (token.IsCancellationRequested || generation != _generation) return;
        _transcript = result;
        TranscriptText = result.Text;
        StatusText = Loc.Text(LangKey.AudioToolTranscribed, result.Duration.TotalSeconds.ToString("0.0"));
    }, LangKey.AudioToolTranscribeFailed);

    // 先问存哪再合成，一步到位落盘；不做预览、不占临时目录
    [RelayCommand(CanExecute = nameof(CanSynthesize))]
    private async Task SynthesizeAndSave()
    {
        if (!CanSynthesize) return;
        string? target = await _actions.SaveAudio(Path.GetFileNameWithoutExtension(SpeakText) + ".wav");
        if (target == null) return;
        SpeechStyle style = new() { Voice = string.IsNullOrWhiteSpace(SelectedVoice?.Id) ? null : SelectedVoice.Id.Trim() };
        await Run(async (token, generation) =>
        {
            SpeechFile file = await _synthesize(SpeakText, style, target, token);
            if (token.IsCancellationRequested || generation != _generation) return;
            StatusText = Loc.Text(LangKey.AudioToolSaved, target);
        }, LangKey.AudioToolSynthesizeFailed);
    }

    [RelayCommand(CanExecute = nameof(CanSynthesize))]
    private async Task Synthesize() => await Run(async (token, generation) =>
    {
        Directory.CreateDirectory(_outputDirectory);
        string name = $"speech-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav";
        SpeechStyle style = new() { Voice = string.IsNullOrWhiteSpace(SelectedVoice?.Id) ? null : SelectedVoice.Id.Trim() };
        SpeechFile file = await _synthesize(SpeakText, style, Path.Combine(_outputDirectory, name), token);
        if (token.IsCancellationRequested || generation != _generation) return;
        ResultPath = file.Path;
        ResultDurationText = Loc.Text(LangKey.VoiceSeconds, file.Duration.TotalSeconds.ToString("0.0"));
        _previewWav = await File.ReadAllBytesAsync(file.Path, token);
        if (token.IsCancellationRequested || generation != _generation) return;
        StatusText = Loc.Text(LangKey.AudioToolSynthesized, file.Duration.TotalSeconds.ToString("0.0"));
        await Play();
    }, LangKey.AudioToolSynthesizeFailed);

    [RelayCommand(CanExecute = nameof(CanSaveText))]
    private async Task SaveText()
    {
        if (!CanSaveText) return;
        string stem = Path.GetFileNameWithoutExtension(AudioPath) is { Length: > 0 } value ? value : "transcript";
        string? path = await _actions.SaveText(stem + ".txt");
        if (path == null) return;
        try
        {
            await WriteTranscript(_transcript, TranscriptText, path, CancellationToken.None);
            _messages.ShowNotification(Loc.Text(LangKey.AudioToolSaved, path), severity: MessageSeverity.Success);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _messages.ShowNotification(e.Message, severity: MessageSeverity.Error);
        }
    }

    // text 是实际要存的全文（预览保存时是用户改过的），有段落就再写一份同名 srt
    private static async Task WriteTranscript(Transcript? transcript, string text, string path,
        CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(path, text, cancellationToken);
        if (transcript is { Segments.Count: > 0 })
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".srt"), TranscribeAudioTool.ToSrt(transcript.Segments),
                cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanSaveAudio))]
    private async Task SaveAudio()
    {
        if (!CanSaveAudio || ResultPath is not { } source) return;
        string? path = await _actions.SaveAudio(Path.GetFileName(source));
        if (path == null) return;
        try
        {
            File.Copy(source, path, true);
            _messages.ShowNotification(Loc.Text(LangKey.AudioToolSaved, path), severity: MessageSeverity.Success);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _messages.ShowNotification(e.Message, severity: MessageSeverity.Error);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Play()
    {
        if (_previewWav == null) return;
        try
        {
            await _clips.ToggleAsync(_previewOwner, _previewWav);
        }
        catch (Exception e) when (e is AudioDeviceException or InvalidOperationException)
        {
            _messages.ShowNotification(AudioErrorText.Describe(e), severity: MessageSeverity.Error);
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _generation++;
        _work?.Cancel();
        _clips.Stop();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(_outputDirectory);
        _actions.OpenFolder(_outputDirectory);
    }

    private async Task Run(Func<CancellationToken, int, Task> work, LangKey failure)
    {
        if (IsWorking) return;
        _clips.Stop();
        using CancellationTokenSource source = new();
        _work = source;
        int generation = ++_generation;
        IsWorking = true;
        StatusText = Loc.Text(LangKey.AudioToolWorking);
        try
        {
            await work(source.Token, generation);
        }
        catch (OperationCanceledException)
        {
            StatusText = "";
        }
        catch (Exception e)
        {
            _messages.ShowNotification(Loc.Text(failure, e.Message), severity: MessageSeverity.Error);
            StatusText = "";
        }
        finally
        {
            IsWorking = false;
            _work = null;
        }
    }

    private void OnClipsChanged() => IsPlaying = ReferenceEquals(_clips.Owner, _previewOwner);
}
