using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Models.AudioModels.AudioTool;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.App.Tests.Audio;

/// <summary>
/// 音频工具：转写与合成都走 AudioExtension 用的那套服务，结果先预览再另存；
/// 转写按同一套段落时间轴写 SRT，合成完自动放一遍
/// </summary>
public class AudioToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"uiharu-audio-tool-{Guid.NewGuid():N}");
    private readonly RecordingMessageService _messages = new();
    private readonly RecordingAudioPlayer _player = new();
    private readonly List<(string Path, bool Subtitles)> _transcribed = [];
    private readonly List<(string Text, SpeechStyle? Style, string Path)> _synthesized = [];

    public AudioToolTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Transcribe_ShowsText_AndSavesTextAndSrt()
    {
        AudioToolViewData tool = Create();
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        Assert.True(tool.IsTranscribeMode);
        Assert.False(tool.CanTranscribe);

        await tool.PickAudioCommand.ExecuteAsync(null);
        Assert.Equal("/music/talk.mp3", tool.AudioPath);
        Assert.True(tool.CanTranscribe);

        tool.Subtitles = true;
        await tool.TranscribeCommand.ExecuteAsync(null);

        Assert.Equal("第一句第二句", tool.TranscriptText);
        Assert.Equal(("/music/talk.mp3", true), Assert.Single(_transcribed));
        Assert.Contains("转写完成", tool.StatusText);
        Assert.True(tool.CanSaveText);

        await tool.SaveTextCommand.ExecuteAsync(null);

        Assert.Equal("第一句第二句", File.ReadAllText(Path.Combine(_root, "out.txt")));
        string srt = File.ReadAllText(Path.Combine(_root, "out.srt"));
        Assert.Contains("00:00:00,000 --> 00:00:02,000", srt);
        Assert.Contains("第二句", srt);
    }

    [Fact]
    public async Task Synthesize_PlaysPreview_AndSavesToChosenFile()
    {
        AudioToolViewData tool = Create();
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        Assert.True(tool.IsSynthesizeMode);
        tool.SpeakText = "你好，世界。";

        await tool.SynthesizeCommand.ExecuteAsync(null);

        (string text, SpeechStyle? style, string path) = Assert.Single(_synthesized);
        Assert.Equal("你好，世界。", text);
        Assert.Null(style?.Voice); //没挑音色就走默认
        Assert.Equal(path, tool.ResultPath);
        Assert.Single(_player.Played); //念完自动放一遍
        Assert.Contains("合成完成", tool.StatusText);

        await tool.SaveAudioCommand.ExecuteAsync(null);
        Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(_root, "out.wav")));
    }

    [Fact]
    public async Task Commands_AndVisibility_UpdateWhenInputsChange()
    {
        AudioToolViewData tool = Create();
        Assert.True(tool.IsSynthesizeMode); //默认停在第一个页签：文字转语音
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        Assert.False(tool.TranscribeCommand.CanExecute(null));

        await tool.PickAudioCommand.ExecuteAsync(null);
        Assert.True(tool.TranscribeCommand.CanExecute(null)); //选了文件，转写按钮要亮

        bool hasTranscriptNotified = false;
        tool.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(tool.HasTranscript)) hasTranscriptNotified = true;
        };
        await tool.TranscribeCommand.ExecuteAsync(null);
        Assert.True(hasTranscriptNotified); //出了文字，结果区要显示

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        Assert.False(tool.SynthesizeCommand.CanExecute(null));
        tool.SpeakText = "你好";
        Assert.True(tool.SynthesizeCommand.CanExecute(null)); //填了文字，合成按钮要亮
    }

    [Fact]
    public async Task TranscribeAndSave_WritesDirectly_WithoutPreview()
    {
        string target = Path.Combine(_root, "result.txt");
        AudioToolViewData tool = Create(textTarget: target);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        await tool.PickAudioCommand.ExecuteAsync(null);
        Assert.True(tool.TranscribeAndSaveCommand.CanExecute(null));

        tool.Subtitles = true;
        await tool.TranscribeAndSaveCommand.ExecuteAsync(null);

        Assert.Equal("第一句第二句", File.ReadAllText(target)); //写的是用户选的路径
        Assert.Equal("", tool.TranscriptText); //没有先填预览
        Assert.False(tool.HasTranscript);
        Assert.True(File.Exists(Path.Combine(_root, "result.srt"))); //勾了字幕就一起落盘
    }

    [Fact]
    public async Task SynthesizeAndSave_WritesToChosenPath_WithoutPreview()
    {
        string target = Path.Combine(_root, "spoken.wav");
        AudioToolViewData tool = Create(audioTarget: target);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "你好";

        await tool.SynthesizeAndSaveCommand.ExecuteAsync(null);

        (_, _, string path) = Assert.Single(_synthesized);
        Assert.Equal(target, path); //直接合成到用户选的路径
        Assert.True(File.Exists(target));
        Assert.Null(tool.ResultPath); //没有预览结果
    }

    [Fact]
    public async Task PickText_LoadsFileContent_KeepsHistory_ButStopsReusingOldResult()
    {
        AudioToolViewData tool = Create(textFileContent: "从文件读来的文字。");
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "旧文字";
        await tool.SynthesizeCommand.ExecuteAsync(null);
        Assert.Single(tool.Clips);

        await tool.PickTextCommand.ExecuteAsync(null);

        Assert.Equal("从文件读来的文字。", tool.SpeakText);
        Assert.Single(tool.Clips); //换了文件，旧结果仍留在历史里，不覆盖不丢弃
        Assert.Equal("", tool.StatusText);
    }

    [Fact]
    public async Task PickText_Cancel_LeavesTextUntouched()
    {
        AudioToolViewData tool = Create();
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "保留的文字";

        await tool.PickTextCommand.ExecuteAsync(null); //PickTextFile 默认返回 null（取消）

        Assert.Equal("保留的文字", tool.SpeakText);
    }

    [Fact]
    public async Task SwitchingMode_KeepsInFlightWork()
    {
        TaskCompletionSource<SpeechFile> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string output = Path.Combine(_root, "late.wav");
        AudioToolViewData tool = Create(synthesize: (_, _, _, _, _) => pending.Task);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "你好";

        Task running = tool.SynthesizeCommand.ExecuteAsync(null);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe); //切走不取消
        pending.SetResult(new SpeechFile(output, TimeSpan.FromSeconds(1)));
        await running;

        // 在途的活照跑，结果落回合成页签；切出去看看别的不叫「取消」
        Assert.Equal(output, tool.ResultPath);
    }

    [Fact]
    public async Task Synthesize_UsesChosenVoice_FromLibrary()
    {
        AudioToolViewData tool = Create();
        Assert.Equal(["", "小雨", "alba"], tool.Voices.Select(x => x.Id)); //第一项是默认
        Assert.Equal(Loc.Text(LangKey.AudioVoiceDefault), tool.Voices[0].DisplayName);

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SelectedVoice = tool.Voices.Single(x => x.Id == "小雨");
        tool.SpeakText = "你好。";

        await tool.SynthesizeCommand.ExecuteAsync(null);

        (_, SpeechStyle? style, _) = Assert.Single(_synthesized);
        Assert.Equal("小雨", style?.Voice);
    }

    [Fact]
    public async Task Failure_ShowsNotification_AndLeavesStatusClean()
    {
        AudioToolViewData tool = Create(transcribe: (_, _, _, _, _) =>
            Task.FromException<Transcript>(new IOException("disk on fire")));
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        await tool.PickAudioCommand.ExecuteAsync(null);
        await tool.TranscribeCommand.ExecuteAsync(null);

        Assert.Single(_messages.Notifications);
        Assert.Equal("", tool.StatusText);
        Assert.False(tool.IsWorking);
    }

    /// <summary>
    /// 「开始合成」还在跑就点「合成并保存」：前一单不取消，后一单排队等它出结果、直接存那份，
    /// 不重合成一遍——先预览再落盘是这条工具最常见的路径
    /// </summary>
    [Fact]
    public async Task SynthesizeAndSave_WhilePreviewInFlight_KeepsAndReusesIt()
    {
        TaskCompletionSource<SpeechFile> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string previewPath = Path.Combine(_root, "preview.wav");
        File.WriteAllBytes(previewPath, WavEncoder.Encode(new float[24000], 24000, 1));
        int calls = 0;
        string target = Path.Combine(_root, "spoken.wav");
        AudioToolViewData tool = Create(
            synthesize: (_, _, path, _, _) =>
            {
                calls++;
                File.WriteAllBytes(path, WavEncoder.Encode(new float[24000], 24000, 1));
                return calls == 1 ? pending.Task : Task.FromResult(new SpeechFile(path, TimeSpan.FromSeconds(1)));
            },
            audioTarget: target);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "你好";

        Task preview = tool.SynthesizeCommand.ExecuteAsync(null);
        Task save = tool.SynthesizeAndSaveCommand.ExecuteAsync(null); //排队，不顶掉前一单
        pending.SetResult(new SpeechFile(previewPath, TimeSpan.FromSeconds(1)));
        await Task.WhenAll(preview, save);

        Assert.Equal(1, calls); //只合成一次：保存那单复用预览结果
        Assert.Equal(previewPath, tool.ResultPath); //前一单的结果还在
        Assert.True(File.Exists(target)); //存出去了
    }

    [Fact]
    public async Task Stop_DropsInFlightResult()
    {
        TaskCompletionSource<SpeechFile> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolViewData tool = Create(synthesize: (_, _, _, _, _) => pending.Task);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "你好";

        Task running = tool.SynthesizeCommand.ExecuteAsync(null);
        tool.StopCommand.Execute(null);
        pending.SetResult(new SpeechFile(Path.Combine(_root, "late.wav"), TimeSpan.FromSeconds(1))); //底层不理取消，照常返回
        await running;

        Assert.Null(tool.ResultPath); //点了停就不落界面——取消只此一处
        Assert.False(tool.IsWorking);
    }

    [Fact]
    public async Task SelectedModel_FlowsToSynthesisAndTranscription()
    {
        AudioToolModelOption local = new("AudioCpp", "vox-1", "vox-1");
        AudioToolModelOption service = new("service:edge", null, "edge");
        AudioToolModelOption? seen = null;
        AudioToolViewData tool = Create(
            transcribe: (_, _, model, _, _) =>
            {
                seen = model;
                return Task.FromResult(new Transcript([], TimeSpan.Zero, false));
            },
            ttsModels: [local, service], asrModels: [service]);
        Assert.Equal(3, tool.TtsModels.Count); //第一项是「默认」
        Assert.Equal(Loc.Text(LangKey.AudioVoiceDefault), tool.TtsModels[0].DisplayName);

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SelectedTtsModel = local;
        tool.SpeakText = "你好";
        await tool.SynthesizeCommand.ExecuteAsync(null);
        (_, SpeechStyle? style, _) = Assert.Single(_synthesized);
        // 本地模型要指到本地引擎：不指的话按路由默认可能落到在线服务，模型 id 就白带了
        Assert.Equal("AudioCpp", style?.Provider);
        Assert.Equal("vox-1", style?.Model);

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        tool.SelectedAsrModel = service;
        await tool.PickAudioCommand.ExecuteAsync(null);
        await tool.TranscribeCommand.ExecuteAsync(null);
        Assert.Same(service, seen); //识别单带着选好的模型进底层
    }

    [Fact]
    public void ApplyTextAndApplyAudio_ReplaceInputs_KeepSynthesisHistory()
    {
        AudioToolViewData tool = Create();
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "旧文字";
        tool.ResultPath = "/tmp/old.wav";
        tool.ApplyText("拖进来的新文字"); //拖文件进窗走的也是这
        Assert.Equal("拖进来的新文字", tool.SpeakText);
        Assert.True(tool.HasResult); //合成历史保留，换输入不再把它清掉

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        tool.TranscriptText = "旧转写";
        tool.ApplyAudio("/music/dropped.mp3");
        Assert.Equal("/music/dropped.mp3", tool.AudioPath);
        Assert.False(tool.HasTranscript); //转写仍是单结果，换文件就作废
    }

    [Fact]
    public async Task SynthesizeTwice_KeepsBothClips_NewestFirst_EachPlayableAndSavable()
    {
        AudioToolViewData tool = Create();
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);

        tool.SpeakText = "第一句";
        await tool.SynthesizeCommand.ExecuteAsync(null);
        string firstPath = tool.ResultPath!;

        tool.SpeakText = "第二句";
        await tool.SynthesizeCommand.ExecuteAsync(null);
        string secondPath = tool.ResultPath!;

        Assert.Equal(2, tool.Clips.Count);
        Assert.Equal(secondPath, tool.Clips[0].Path); //最新在最前
        Assert.Equal(firstPath, tool.Clips[1].Path);
        Assert.Equal("第二句", tool.Clips[0].SourceText);
        Assert.Equal("第一句", tool.Clips[1].SourceText);
        Assert.Equal(secondPath, tool.ResultPath); //快捷引用指向最新

        // 旧的那条仍可单独另存
        await tool.SaveClipCommand.ExecuteAsync(tool.Clips[1]);
        Assert.Equal(File.ReadAllBytes(firstPath), File.ReadAllBytes(Path.Combine(_root, "out.wav")));
    }

    private AudioToolViewData Create(
        Func<string, bool, AudioToolModelOption?, IProgress<AudioWorkProgress>, CancellationToken, Task<Transcript>>?
            transcribe = null,
        Func<string, SpeechStyle?, string, IProgress<AudioWorkProgress>, CancellationToken, Task<SpeechFile>>?
            synthesize = null,
        string? textTarget = null, string? audioTarget = null, string? textFileContent = null,
        IReadOnlyList<AudioToolModelOption>? ttsModels = null, IReadOnlyList<AudioToolModelOption>? asrModels = null,
        AudioToolPreview? preview = null) =>
        new(
            transcribe ?? ((path, subtitles, _, _, _) =>
            {
                _transcribed.Add((path, subtitles));
                return Task.FromResult(new Transcript(
                [
                    new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2), "第一句"),
                    new TranscriptSegment(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "第二句")
                ], TimeSpan.FromSeconds(4), false));
            }),
            synthesize ?? ((text, style, path, _, _) =>
            {
                _synthesized.Add((text, style, path));
                File.WriteAllBytes(path, WavEncoder.Encode(new float[24000], 24000, 1));
                return Task.FromResult(new SpeechFile(path, TimeSpan.FromSeconds(1)));
            }),
            _player,
            new AudioToolActions(
                () => Task.FromResult<string?>("/music/talk.mp3"),
                () => Task.FromResult<string?>(textFileContent),
                _ => Task.FromResult<string?>(textTarget ?? Path.Combine(_root, "out.txt")),
                _ => Task.FromResult<string?>(audioTarget ?? Path.Combine(_root, "out.wav")),
                _ => { }),
            ["小雨", "alba"],
            Path.Combine(_root, "preview"),
            _messages, ttsModels, asrModels, preview);

    [Fact]
    public async Task Synthesize_ReportsProgress_ThenClearsIt()
    {
        TaskCompletionSource<SpeechFile> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolViewData tool = Create(synthesize: (_, _, path, progress, _) =>
        {
            progress?.Report(new AudioWorkProgress(1, 3, "1 / 3"));
            progress?.Report(new AudioWorkProgress(2, 3, "2 / 3"));
            return gate.Task; //挂起，好在「合成中」检查界面状态
        });
        tool.SpeakText = "你好";

        Task running;
        using (new InlineSyncContext()) running = tool.SynthesizeCommand.ExecuteAsync(null);
        // Progress<T> 把回调调度到捕获的上下文，异步到达；等它落地
        SpinWait.SpinUntil(() => tool.ProgressDetail == "2 / 3", TimeSpan.FromSeconds(2));
        Assert.Equal("2 / 3", tool.ProgressDetail);
        Assert.Equal(3, tool.ProgressMaximum);
        Assert.Equal(2, tool.ProgressValue);
        Assert.False(tool.ProgressIndeterminate); //合成知道总句数，用确定进度条

        gate.SetResult(new SpeechFile("/tmp/done.wav", TimeSpan.FromSeconds(0.1)));
        await running;
        Assert.Equal("", tool.ProgressDetail); //跑完清零
        Assert.Equal(0, tool.ProgressValue);
    }

    [Fact]
    public async Task SynthesizeAndSave_ReportsProgress_WhenItActuallySynthesizes()
    {
        TaskCompletionSource<SpeechFile> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolViewData tool = Create(synthesize: (_, _, path, progress, _) =>
        {
            progress?.Report(new AudioWorkProgress(1, 2, "1 / 2"));
            return gate.Task;
        });
        tool.SpeakText = "你好"; //没有现成结果，这条会真合成

        Task running;
        using (new InlineSyncContext()) running = tool.SynthesizeAndSaveCommand.ExecuteAsync(null);
        SpinWait.SpinUntil(() => tool.ProgressDetail == "1 / 2", TimeSpan.FromSeconds(2));
        Assert.Equal("1 / 2", tool.ProgressDetail);
        Assert.Equal(2, tool.ProgressMaximum);

        gate.SetResult(new SpeechFile(Path.Combine(_root, "saved.wav"), TimeSpan.FromSeconds(0.1)));
        await running;
        Assert.Equal("", tool.ProgressDetail);
    }

    [Fact]
    public async Task Transcribe_ReportsIndeterminateProgress_ThenClearsIt()
    {
        TaskCompletionSource<Transcript> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolViewData tool = Create(transcribe: (_, _, _, progress, _) =>
        {
            progress?.Report(new AudioWorkProgress(65, 0, "01:05 · 3 段")); //总量未知
            return gate.Task;
        });
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        await tool.PickAudioCommand.ExecuteAsync(null);

        Task running;
        using (new InlineSyncContext()) running = tool.TranscribeCommand.ExecuteAsync(null);
        SpinWait.SpinUntil(() => tool.ProgressDetail == "01:05 · 3 段", TimeSpan.FromSeconds(2));
        Assert.Equal("01:05 · 3 段", tool.ProgressDetail);
        Assert.True(tool.ProgressIndeterminate); //转写不知道总时长，用不确定进度条
        Assert.Equal(0, tool.ProgressMaximum);

        gate.SetResult(new Transcript([], TimeSpan.Zero, false));
        await running;
        Assert.Equal("", tool.ProgressDetail);
        Assert.False(tool.ProgressIndeterminate);
    }

    [Fact]
    public async Task PreviewVoice_UsesSelectedVoice_AndStopOnSecondTap()
    {
        List<(object Owner, string Text, SpeechStyle? Style)> previews = [];
        TaskCompletionSource<bool> playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolPreview preview = new(
            (owner, text, style) =>
            {
                previews.Add((owner, text, style));
                return playing.Task; //朗读是播完才返回，保持「正在播」
            },
            () => { });
        AudioToolViewData tool = Create(preview: preview);
        tool.SelectedVoice = tool.Voices.Single(x => x.Id == "小雨");

        _ = tool.PreviewVoiceCommand.ExecuteAsync(null);
        Assert.Single(previews);
        Assert.Equal("小雨", previews[0].Style?.Voice);
        Assert.Same(tool.SelectedVoice, previews[0].Owner); //同一音色再点是停
        Assert.True(tool.IsPreviewingVoice);

        _ = tool.PreviewVoiceCommand.ExecuteAsync(null);
        Assert.Equal(2, previews.Count);
        Assert.False(tool.IsPreviewingVoice);
        playing.SetResult(true);
    }

    [Fact]
    public async Task ChangingVoice_StopsPreviousPreview()
    {
        int stops = 0;
        TaskCompletionSource<bool> playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolPreview preview = new((_, _, _) => playing.Task, () => stops++);
        AudioToolViewData tool = Create(preview: preview);

        _ = tool.PreviewVoiceCommand.ExecuteAsync(null); //默认音色试听中
        Assert.True(tool.IsPreviewingVoice);
        tool.SelectedVoice = tool.Voices.Single(x => x.Id == "alba");

        Assert.Equal(1, stops); //换了音色，旧的那段立刻停
        Assert.False(tool.IsPreviewingVoice);
        playing.SetResult(true);
    }

    [Fact]
    public async Task Tabs_KeepSeparateQueues_StopOnlyAffectsCurrentTab()
    {
        TaskCompletionSource<SpeechFile> pendingSynth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Transcript> pendingTrans = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioToolViewData tool = Create(
            synthesize: (_, _, _, _, _) => pendingSynth.Task,
            transcribe: (_, _, _, _, _) => pendingTrans.Task);
        tool.SpeakText = "你好";
        Task synth = tool.SynthesizeCommand.ExecuteAsync(null);

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        tool.AudioPath = "/music/talk.mp3";
        Task trans = tool.TranscribeCommand.ExecuteAsync(null);
        Assert.True(tool.IsWorking);

        tool.StopCommand.Execute(null); //停在转写页，只取消转写这一单
        pendingTrans.SetException(new OperationCanceledException());
        pendingSynth.SetResult(new SpeechFile("/tmp/keep.wav", TimeSpan.FromSeconds(1)));
        await Task.WhenAll(synth, trans);

        Assert.Equal("/tmp/keep.wav", tool.ResultPath); //合成那单照常落结果
        Assert.Equal("", tool.TranscriptText); //转写那单被停，没落结果

        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        Assert.False(tool.IsWorking);
    }

    /// <summary>
    /// 让 Progress&lt;T&gt; 的回调按 Report 顺序同步落地。测试线程没有 UI 的 SynchronizationContext，
    /// Progress&lt;T&gt; 会把每条 Report 各 post 到线程池，连续两条可能乱序（后到的旧进度盖掉新进度）；
    /// 真实 UI 线程的上下文是串行的，这里补上同样的语义。只包住命令启动那一刻即可——
    /// Progress&lt;T&gt; 在构造时捕获上下文，之后都往它 post。
    /// </summary>
    private sealed class InlineSyncContext : SynchronizationContext, IDisposable
    {
        private readonly SynchronizationContext? _previous = Current;

        public InlineSyncContext() => SetSynchronizationContext(this);

        public void Dispose() => SetSynchronizationContext(_previous);

        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }
}
