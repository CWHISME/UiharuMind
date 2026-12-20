using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 语音转文字页的数据：输入、识别模型、转写结果与保存，以及这一页自己的后台队列。
/// 与合成页不共享任何可变状态，切页签、关窗口都不会动这里在跑的活
/// </summary>
public partial class AudioTranscribeModel : ObservableObject, IDisposable
{
    private readonly Func<string, bool, AudioToolModelOption?, IProgress<AudioWorkProgress>?, CancellationToken,
        Task<Transcript>> _transcribe;
    private readonly Func<Task<string?>> _pickAudio;
    private readonly Func<string, Task<string?>> _saveText;
    private readonly IMessageService _messages;
    private readonly AudioToolJobQueue _queue;

    private string? _transcribedFrom; //结果对应的音频文件
    private bool _transcribedWithSubtitles;
    private Transcript? _transcript;

    /// <param name="transcribe">转写：文件、要不要字幕时间轴、选了哪个模型、取消 → 结果</param>
    /// <param name="pickAudio">挑一个音频文件；取消为 null</param>
    /// <param name="saveText">存文本，参数是建议文件名；返回路径，取消为 null</param>
    /// <param name="asrModelOptions">识别模型候选，已含「默认」项</param>
    /// <param name="messages">提示</param>
    public AudioTranscribeModel(
        Func<string, bool, AudioToolModelOption?, IProgress<AudioWorkProgress>?, CancellationToken, Task<Transcript>>
            transcribe,
        Func<Task<string?>> pickAudio,
        Func<string, Task<string?>> saveText,
        IReadOnlyList<AudioToolModelOption> asrModelOptions,
        IMessageService messages)
    {
        _transcribe = transcribe;
        _pickAudio = pickAudio;
        _saveText = saveText;
        _messages = messages;
        _queue = new AudioToolJobQueue(messages);
        _queue.StateChanged += OnQueueStateChanged;
        AsrModels = asrModelOptions;
        _selectedAsrModel = AsrModels[0];
    }

    /// <summary>识别模型候选：第一项是「默认」（跟应用设置走）</summary>
    public IReadOnlyList<AudioToolModelOption> AsrModels { get; }

    [ObservableProperty] private AudioToolModelOption _selectedAsrModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTranscribe))]
    [NotifyCanExecuteChangedFor(nameof(TranscribeCommand), nameof(TranscribeAndSaveCommand))]
    private string _audioPath = "";

    [ObservableProperty] private bool _subtitles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranscript), nameof(CanSaveText))]
    [NotifyCanExecuteChangedFor(nameof(SaveTextCommand))]
    private string _transcriptText = "";

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _progressDetail = "";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum;
    [ObservableProperty] private bool _progressIndeterminate;

    public bool HasTranscript => TranscriptText.Length > 0;

    public bool CanTranscribe => AudioPath.Length > 0;

    public bool CanSaveText => HasTranscript;

    public bool IsWorking => _queue.IsWorking;

    /// <summary>关窗（真关，非缓存隐藏）：丢掉在途的活</summary>
    public void Dispose()
    {
        _queue.CancelAll();
        _queue.StateChanged -= OnQueueStateChanged;
    }

    /// <summary>用一个音频文件当转写输入（拖进来也走这），作废上一次结果</summary>
    /// <param name="path">音频文件</param>
    public void ApplyAudio(string path)
    {
        AudioPath = path;
        _transcript = null;
        _transcribedFrom = null;
        TranscriptText = "";
        StatusText = "";
    }

    [RelayCommand]
    private async Task PickAudio()
    {
        string? path = await _pickAudio();
        if (path == null) return;
        ApplyAudio(path);
    }

    // 先问存哪再转写，一步到位落盘；已有同一份转写结果就直接存它（含改过的字），不重转
    [RelayCommand(CanExecute = nameof(CanTranscribe))]
    private async Task TranscribeAndSave()
    {
        if (!CanTranscribe) return;
        string path = AudioPath;
        bool subtitles = Subtitles;
        string stem = Path.GetFileNameWithoutExtension(path) is { Length: > 0 } value ? value : "transcript";
        string? target = await _saveText(stem + ".txt");
        if (target == null) return;
        Progress<AudioWorkProgress> progress = new(OnProgress);
        await _queue.RunAsync(async token =>
        {
            if (_transcript is { } known && _transcribedFrom == path && _transcribedWithSubtitles == subtitles &&
                TranscriptText.Length > 0)
            {
                await WriteTranscript(known, TranscriptText, target, token);
            }
            else
            {
                Transcript result = await _transcribe(path, subtitles, SelectedAsrModel, progress, token);
                if (token.IsCancellationRequested) return;
                await WriteTranscript(result, result.Text, target, token);
            }

            if (token.IsCancellationRequested) return;
            StatusText = Loc.Text(LangKey.AudioToolSaved, target);
        }, LangKey.AudioToolTranscribeFailed);
    }

    [RelayCommand(CanExecute = nameof(CanTranscribe))]
    private async Task Transcribe()
    {
        string path = AudioPath;
        bool subtitles = Subtitles;
        Progress<AudioWorkProgress> progress = new(OnProgress);
        await _queue.RunAsync(async token =>
        {
            Transcript result = await _transcribe(path, subtitles, SelectedAsrModel, progress, token);
            // 输入已经换过就不落界面：结果是给旧输入的，落在新输入上只会误导
            if (token.IsCancellationRequested || path != AudioPath || subtitles != Subtitles) return;
            _transcript = result;
            _transcribedFrom = path;
            _transcribedWithSubtitles = subtitles;
            TranscriptText = result.Text;
            StatusText = Loc.Text(LangKey.AudioToolTranscribed, result.Duration.TotalSeconds.ToString("0.0"));
        }, LangKey.AudioToolTranscribeFailed);
    }

    [RelayCommand(CanExecute = nameof(CanSaveText))]
    private async Task SaveText()
    {
        if (!CanSaveText) return;
        string stem = Path.GetFileNameWithoutExtension(AudioPath) is { Length: > 0 } value ? value : "transcript";
        string? path = await _saveText(stem + ".txt");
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

    [RelayCommand]
    private void Stop() => _queue.CancelAll(); //只停这一页的在途活，另一页不受影响

    // text 是实际要存的全文（预览保存时是用户改过的），有段落就再写一份同名 srt
    private static async Task WriteTranscript(Transcript? transcript, string text, string path,
        CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(path, text, cancellationToken);
        if (transcript is { Segments.Count: > 0 })
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".srt"), TranscribeAudioTool.ToSrt(transcript.Segments),
                cancellationToken);
    }

    private void OnProgress(AudioWorkProgress value)
    {
        ProgressDetail = value.Detail;
        ProgressIndeterminate = value.Total == 0;
        ProgressMaximum = value.Total;
        ProgressValue = value.Done;
    }

    private void OnQueueStateChanged()
    {
        OnPropertyChanged(nameof(IsWorking));
        if (_queue.IsWorking) StatusText = Loc.Text(LangKey.AudioToolWorking);
        else
        {
            if (StatusText == Loc.Text(LangKey.AudioToolWorking)) StatusText = "";
            ClearProgress(); //这单跑完（或被停），进度条收起
        }
    }

    private void ClearProgress()
    {
        ProgressDetail = "";
        ProgressValue = 0;
        ProgressMaximum = 0;
        ProgressIndeterminate = false;
    }
}
