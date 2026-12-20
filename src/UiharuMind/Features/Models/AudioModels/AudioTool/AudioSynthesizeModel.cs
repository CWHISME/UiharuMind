using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Models.AudioModels.Voices;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 音色试听：与消息朗读同一路（点同一音色再点是停，新的会打断旧的）。由组装入口备齐，
/// 数据层只认「怎么念」和「停」，不碰界面
/// </summary>
/// <param name="ToggleAsync">念一句；owner 用来认「再点一次是停」</param>
/// <param name="Stop">停掉在念的（换了音色时调）</param>
public sealed record AudioToolPreview(Func<object, string, SpeechStyle?, Task<bool>> ToggleAsync, Action Stop);

/// <summary>
/// 文字转语音页的数据：输入、音色/模型选择、合成结果与试听，以及这一页自己的后台队列。
/// 与转写页不共享任何可变状态，切页签、关窗口都不会动这里在跑的活
/// </summary>
public partial class AudioSynthesizeModel : ObservableObject, IDisposable
{
    private readonly Func<string, SpeechStyle?, string, IProgress<AudioWorkProgress>?, CancellationToken,
        Task<SpeechFile>> _synthesize;
    private readonly Func<Task<string?>> _pickText;
    private readonly Func<string, Task<string?>> _saveAudio;
    private readonly IMessageService _messages;
    private readonly VoiceClipPlayer _clips;
    private readonly AudioToolJobQueue _queue;
    private readonly AudioToolPreview? _preview;
    private readonly string _outputDirectory;

    private string? _synthesizedFrom; //最新结果对应的文字；文字改过就不能拿它当新文字的结果直接存
    private object? _voicePreviewOwner; //音色试听归属，认「再点一次是停」
    private int _clipCount; //结果序号，只增不减

    /// <param name="synthesize">合成：文字、声音、存到哪、取消 → 结果</param>
    /// <param name="pickText">挑文本文件并按编码探测读出正文；取消为 null</param>
    /// <param name="saveAudio">存音频，参数是建议文件名；取消为 null</param>
    /// <param name="player">放合成结果</param>
    /// <param name="voiceOptions">可选音色</param>
    /// <param name="ttsModelOptions">合成模型候选，已含「默认」项</param>
    /// <param name="outputDirectory">合成结果先落在这，用户另存才成资产</param>
    /// <param name="messages">提示</param>
    /// <param name="preview">音色试听；null 不显示试听按钮</param>
    public AudioSynthesizeModel(
        Func<string, SpeechStyle?, string, IProgress<AudioWorkProgress>?, CancellationToken, Task<SpeechFile>> synthesize,
        Func<Task<string?>> pickText,
        Func<string, Task<string?>> saveAudio,
        IAudioPlayer player,
        IReadOnlyList<string> voiceOptions,
        IReadOnlyList<AudioToolModelOption> ttsModelOptions,
        string outputDirectory,
        IMessageService messages,
        AudioToolPreview? preview = null)
    {
        _synthesize = synthesize;
        _pickText = pickText;
        _saveAudio = saveAudio;
        _outputDirectory = outputDirectory;
        _messages = messages;
        _preview = preview;
        _clips = new VoiceClipPlayer(player);
        _clips.Changed += OnClipsChanged;
        _queue = new AudioToolJobQueue(messages);
        _queue.StateChanged += OnQueueStateChanged;
        Voices =
        [
            new AudioToolVoiceOption("", Loc.Text(LangKey.AudioVoiceDefault)),
            .. voiceOptions.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal)
                .Select(x => new AudioToolVoiceOption(x, x))
        ];
        _selectedVoice = Voices[0];
        TtsModels = ttsModelOptions;
        _selectedTtsModel = TtsModels[0];
    }

    /// <summary>音色候选：第一项是「默认」，后面是音色库和模型已配音色</summary>
    public IReadOnlyList<AudioToolVoiceOption> Voices { get; }

    [ObservableProperty] private AudioToolVoiceOption _selectedVoice;

    /// <summary>合成模型候选：第一项是「默认」（跟应用设置走）</summary>
    public IReadOnlyList<AudioToolModelOption> TtsModels { get; }

    [ObservableProperty] private AudioToolModelOption _selectedTtsModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSynthesize))]
    [NotifyCanExecuteChangedFor(nameof(SynthesizeCommand), nameof(SynthesizeAndSaveCommand))]
    private string _speakText = "";

    /// <summary>合成结果，最新在最前；每条独立试听、另存，互不覆盖</summary>
    public ObservableCollection<AudioToolClip> Clips { get; } = [];

    // ResultPath 仍是「最新一条」的快捷引用：门面与既有用例都认它，历史另存在 Clips 里
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult), nameof(CanSaveAudio), nameof(ResultName))]
    [NotifyCanExecuteChangedFor(nameof(SaveAudioCommand))]
    private string? _resultPath;

    [ObservableProperty] private string _resultDurationText = "";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isPreviewingVoice;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _progressDetail = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum;
    [ObservableProperty] private bool _progressIndeterminate;

    public bool HasResult => ResultPath != null;

    public bool CanSynthesize => SpeakText.Trim().Length > 0;

    public bool CanSaveAudio => ResultPath != null;

    public bool CanPreviewVoice => _preview != null;

    /// <summary>结果卡片上显示的名字：友好标签，完整路径放提示里</summary>
    public string ResultName => ResultPath == null ? "" : Loc.Text(LangKey.AudioToolResultName);

    public bool IsWorking => _queue.IsWorking;

    /// <summary>关窗（真关，非缓存隐藏）：停试听、丢掉在途的活</summary>
    public void Dispose()
    {
        _clips.Stop();
        _queue.CancelAll();
        _clips.Changed -= OnClipsChanged;
        _queue.StateChanged -= OnQueueStateChanged;
        _preview?.Stop();
    }

    /// <summary>用一段文字当合成输入（拖文本文件进来也走这）。历史结果保留，但不再当作当前文字的结果</summary>
    /// <param name="text">要合成的文字</param>
    public void ApplyText(string text)
    {
        SpeakText = text;
        _synthesizedFrom = null;
        StatusText = "";
    }

    [RelayCommand]
    private async Task PickText()
    {
        string? text = await _pickText();
        if (text == null) return;
        ApplyText(text);
    }

    // 先问存哪再合成，一步到位落盘；最新结果就是当前文字合成的就直接存它，不重合成
    [RelayCommand(CanExecute = nameof(CanSynthesize))]
    private async Task SynthesizeAndSave()
    {
        if (!CanSynthesize) return;
        string text = SpeakText;
        SpeechStyle style = BuildStyle();
        string? target = await _saveAudio(Loc.Text(LangKey.AudioToolResultName));
        if (target == null) return;
        Progress<AudioWorkProgress> progress = new(OnProgress);
        await _queue.RunAsync(async token =>
        {
            if (ResultPath is { } fresh && _synthesizedFrom == text)
            {
                File.Copy(fresh, target, true); //复用现成结果，瞬时完成，不用进度
            }
            else
            {
                await _synthesize(text, style, target, progress, token);
            }

            if (token.IsCancellationRequested) return;
            StatusText = Loc.Text(LangKey.AudioToolSaved, target);
        }, LangKey.AudioToolSynthesizeFailed);
    }

    [RelayCommand(CanExecute = nameof(CanSynthesize))]
    private async Task Synthesize()
    {
        string text = SpeakText;
        SpeechStyle style = BuildStyle();
        AudioToolClip? landed = null;
        Progress<AudioWorkProgress> progress = new(OnProgress);
        await _queue.RunAsync(async token =>
        {
            Directory.CreateDirectory(_outputDirectory);
            string name = $"speech-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav";
            SpeechFile file = await _synthesize(text, style, Path.Combine(_outputDirectory, name), progress, token);
            if (token.IsCancellationRequested || text != SpeakText) return;
            AudioToolClip clip = new()
            {
                Path = file.Path,
                SourceText = text,
                Index = ++_clipCount,
                DurationText = Loc.Text(LangKey.VoiceSeconds, file.Duration.TotalSeconds.ToString("0.0"))
            };
            Clips.Insert(0, clip); //最新在最前，旧结果一条不丢
            ResultPath = file.Path;
            ResultDurationText = clip.DurationText;
            _synthesizedFrom = text;
            if (token.IsCancellationRequested) return;
            StatusText = Loc.Text(LangKey.AudioToolSynthesized, file.Duration.TotalSeconds.ToString("0.0"));
            landed = clip;
        }, LangKey.AudioToolSynthesizeFailed);
        // 自动放一遍放在活外：播放器放完才返回，进队列会把后面排队的活堵住
        if (landed != null) _ = PlayClip(landed);
    }

    private void OnProgress(AudioWorkProgress value)
    {
        ProgressDetail = value.Detail;
        ProgressIndeterminate = value.Total == 0;
        ProgressMaximum = value.Total;
        ProgressValue = value.Done;
    }

    [RelayCommand(CanExecute = nameof(CanSaveAudio))]
    private Task SaveAudio() => SaveClip(Clips.FirstOrDefault());

    [RelayCommand]
    private async Task SaveClip(AudioToolClip? clip)
    {
        if (clip == null) return;
        string? path = await _saveAudio(Path.GetFileName(clip.Path));
        if (path == null) return;
        try
        {
            File.Copy(clip.Path, path, true);
            _messages.ShowNotification(Loc.Text(LangKey.AudioToolSaved, path), severity: MessageSeverity.Success);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _messages.ShowNotification(e.Message, severity: MessageSeverity.Error);
        }
    }

    // 无参命令放最新一条（旧绑定与自动播放用）；列表里每条按自己那条目播放
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Play() => PlayClip(Clips.FirstOrDefault());

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PlayClip(AudioToolClip? clip)
    {
        if (clip == null || !File.Exists(clip.Path)) return;
        try
        {
            byte[] wav = await File.ReadAllBytesAsync(clip.Path);
            await _clips.ToggleAsync(clip, wav); //owner 是条目自己，哪条在响就亮哪条的停止键
        }
        catch (Exception e) when (e is AudioDeviceException or InvalidOperationException or IOException)
        {
            _messages.ShowNotification(AudioErrorText.Describe(e), severity: MessageSeverity.Error);
        }
    }

    // 试听当前音色：拿同一条朗读路，点同一音色再点是停；朗读服务播完才返回，不能进任务队列
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PreviewVoice()
    {
        if (_preview == null) return;
        object owner = SelectedVoice;
        IsPreviewingVoice = !ReferenceEquals(_voicePreviewOwner, owner) || !IsPreviewingVoice;
        _voicePreviewOwner = owner;
        await _preview.ToggleAsync(owner, Loc.Text(LangKey.AudioPreviewText), BuildStyle());
        if (ReferenceEquals(_voicePreviewOwner, owner))
        {
            _voicePreviewOwner = null;
            IsPreviewingVoice = false;
        }
    }

    // 换了音色，正在念的已经不是当前选择，停掉
    partial void OnSelectedVoiceChanged(AudioToolVoiceOption value)
    {
        if (!IsPreviewingVoice) return;
        _preview?.Stop();
        _voicePreviewOwner = null;
        IsPreviewingVoice = false;
    }

    [RelayCommand]
    private void Stop()
    {
        _queue.CancelAll(); //排队的不放了，在跑的取消；只此一处会取消在途的活
        _clips.Stop();
        if (IsPreviewingVoice) _preview?.Stop();
    }

    private SpeechStyle BuildStyle() => new()
    {
        Provider = SelectedTtsModel?.Provider,
        Model = SelectedTtsModel?.Model,
        Voice = string.IsNullOrWhiteSpace(SelectedVoice?.Id) ? null : SelectedVoice.Id.Trim()
    };

    private void OnClipsChanged()
    {
        foreach (AudioToolClip clip in Clips) clip.IsPlaying = ReferenceEquals(_clips.Owner, clip);
        IsPlaying = Clips.FirstOrDefault() is { } newest && newest.IsPlaying;
    }

    private void OnQueueStateChanged()
    {
        OnPropertyChanged(nameof(IsWorking));
        if (_queue.IsWorking) StatusText = Loc.Text(LangKey.AudioToolWorking);
        else
        {
            if (StatusText == Loc.Text(LangKey.AudioToolWorking)) StatusText = "";
            ProgressDetail = "";
            ProgressValue = 0;
            ProgressMaximum = 0;
            ProgressIndeterminate = false;
        }
    }
}
