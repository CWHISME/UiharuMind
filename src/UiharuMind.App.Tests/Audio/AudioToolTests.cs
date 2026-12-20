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
    public async Task PickText_LoadsFileContent_AndClearsPreviousResult()
    {
        AudioToolViewData tool = Create(textFileContent: "从文件读来的文字。");
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "旧文字";
        await tool.SynthesizeCommand.ExecuteAsync(null);
        Assert.True(tool.HasResult);

        await tool.PickTextCommand.ExecuteAsync(null);

        Assert.Equal("从文件读来的文字。", tool.SpeakText);
        Assert.False(tool.HasResult); //换了文件，上一次的合成结果作废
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
    public async Task SwitchingMode_DiscardsInFlightResult()
    {
        TaskCompletionSource<SpeechFile> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string output = Path.Combine(_root, "late.wav");
        AudioToolViewData tool = Create(synthesize: (_, _, _, _) => pending.Task);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Synthesize);
        tool.SpeakText = "你好";

        Task running = tool.SynthesizeCommand.ExecuteAsync(null);
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe); //切走，代际作废
        pending.SetResult(new SpeechFile(output, TimeSpan.FromSeconds(1))); //底层不理取消，照常返回
        await running;

        Assert.Null(tool.ResultPath); //过期结果没写进界面
        Assert.False(tool.IsPlaying);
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
        AudioToolViewData tool = Create(transcribe: (_, _, _) =>
            Task.FromException<Transcript>(new IOException("disk on fire")));
        tool.SelectedModeOption = tool.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
        await tool.PickAudioCommand.ExecuteAsync(null);
        await tool.TranscribeCommand.ExecuteAsync(null);

        Assert.Single(_messages.Notifications);
        Assert.Equal("", tool.StatusText);
        Assert.False(tool.IsWorking);
    }

    private AudioToolViewData Create(
        Func<string, bool, CancellationToken, Task<Transcript>>? transcribe = null,
        Func<string, SpeechStyle?, string, CancellationToken, Task<SpeechFile>>? synthesize = null,
        string? textTarget = null, string? audioTarget = null, string? textFileContent = null) =>
        new(
            transcribe ?? ((path, subtitles, _) =>
            {
                _transcribed.Add((path, subtitles));
                return Task.FromResult(new Transcript(
                [
                    new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2), "第一句"),
                    new TranscriptSegment(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "第二句")
                ], TimeSpan.FromSeconds(4), false));
            }),
            synthesize ?? ((text, style, path, _) =>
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
            _messages);
}
