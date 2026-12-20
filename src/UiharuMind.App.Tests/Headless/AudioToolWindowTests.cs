using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Models.AudioModels.AudioTool;
using UiharuMind.Shared.Controls;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 音频工具窗口：真控件真模板跑一遍，确认两种模式的界面都能起、切换不炸
/// </summary>
[Collection(HeadlessCollection.Name)]
public class AudioToolWindowTests : IDisposable
{
    private Window? _window;

    public void Dispose() => HeadlessUi.Run(() => _window?.Close());

    [Fact]
    public void Renders_AndSwitchesModes()
    {
        HeadlessUi.RunAsync(async () =>
        {
            AudioToolViewData data = CreateData();

            _window = new AudioToolWindow { DataContext = data };
            _window.Show();
            Dispatcher.UIThread.RunJobs();

            // 默认停在第一个页签：文字转语音；两个页签的正文都用 LongTextView 扛长文本
            Assert.True(data.IsSynthesizeMode);
            Assert.NotEmpty(_window.GetVisualDescendants().OfType<LongTextView>());
            Capture("audio-tool-synthesize");

            // 文字转语音多了「选文本文件」按钮，点了把文件正文填进去
            await data.PickTextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("从文件读来的文字。", data.SpeakText);

            // 连造两个合成结果：两条都留在列表里，最新在最上，各自可试听/另存
            data.SpeakText = "你好";
            await data.SynthesizeCommand.ExecuteAsync(null);
            data.SpeakText = "今天天气不错";
            await data.SynthesizeCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, data.Clips.Count);
            Assert.True(data.HasResult);
            Capture("audio-tool-synthesize-result");

            // 切到第二个页签：语音转文字的结果同样是 LongTextView
            data.SelectedModeOption = data.Modes.Single(x => x.Mode == EAudioToolMode.Transcribe);
            Dispatcher.UIThread.RunJobs();
            Assert.True(data.IsTranscribeMode);
            Assert.False(data.IsSynthesizeMode);
            Capture("audio-tool-transcribe");
        });
    }

    /// <summary>
    /// 大文本（选文件后填入正文）必须仍被窗口高度约束住，LongTextView 才能按行虚拟化。
    /// 若外层再套 ScrollViewer 或只给 MinHeight，控件会拿到无限测量高度、把几十万行全量排版 → 卡死。
    /// 这条断言守住「编辑器的高度来自窗口，而不是来自正文」这个不变量。
    /// </summary>
    [Fact]
    public void LargeText_EditorHeightIsBoundedByWindow()
    {
        HeadlessUi.Run(() =>
        {
            AudioToolViewData data = CreateData();
            // 造一份"大文件"：3 万行，足以让无虚拟化的排版慢到不可用
            StringBuilder big = new();
            for (int i = 0; i < 30_000; i++) big.Append("这是第 ").Append(i).Append(" 行的朗读文本。\n");
            data.SpeakText = big.ToString();

            _window = new AudioToolWindow { DataContext = data };
            _window.Show();
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();

            // 当前可见的合成页编辑器：高度必须远小于正文全量高度，说明 viewport 有限、虚拟化生效
            LongTextView editor = _window.GetVisualDescendants().OfType<LongTextView>()
                .First(v => v.IsVisible && v.Bounds.Height > 0);
            Assert.True(editor.Bounds.Height < _window.Height,
                $"编辑器高 {editor.Bounds.Height}，应受窗口（{_window.Height}）约束，而非被正文撑开");
        });
    }

    /// <summary>
    /// 音色试听的 play / stop 两个 icon 必须互斥：以前 play 绑的是「有没有试听服务」常为真，
    /// 试听时两个叠在一块。点一下后只该剩 stop
    /// </summary>
    [Fact]
    public void PreviewIcon_SwitchesToStop_WhilePreviewing()
    {
        HeadlessUi.Run(() =>
        {
            TaskCompletionSource<bool> playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AudioToolViewData data = CreateData(
                preview: new AudioToolPreview((_, _, _) => playing.Task, () => { }));
            _window = new AudioToolWindow { DataContext = data };
            _window.Show();
            Dispatcher.UIThread.RunJobs();

            ThemedIconButton play = _window.GetVisualDescendants().OfType<ThemedIconButton>()
                .Single(x => x.IconName == "play" && ReferenceEquals(x.Command, data.PreviewVoiceCommand));
            ThemedIconButton stop = _window.GetVisualDescendants().OfType<ThemedIconButton>()
                .Single(x => x.IconName == "stop" && ReferenceEquals(x.Command, data.PreviewVoiceCommand));
            Assert.True(play.IsVisible);
            Assert.False(stop.IsVisible);

            _ = data.PreviewVoiceCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(play.IsVisible);
            Assert.True(stop.IsVisible); //试听中只显示停止
            Capture("audio-tool-previewing");

            playing.SetResult(true);
        });
    }

    /// <summary>
    /// 合成中进度条与状态同屏：合成按句报已知总数，进度条该是确定型
    /// </summary>
    [Fact]
    public void ShowsProgress_WhileSynthesizing()
    {
        HeadlessUi.RunAsync(async () =>
        {
            TaskCompletionSource<SpeechFile> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AudioToolViewData data = CreateData(synthesizeGate: () => gate.Task);
            _window = new AudioToolWindow { DataContext = data };
            _window.Show();

            data.SpeakText = "你好";
            Task running = data.SynthesizeCommand.ExecuteAsync(null);
            SpinWait.SpinUntil(() => data.ProgressDetail == "2 / 3", TimeSpan.FromSeconds(2));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, data.ProgressMaximum);
            Assert.Equal(2, data.ProgressValue);
            Assert.True(data.IsWorking);
            Capture("audio-tool-progress");

            gate.SetResult(new SpeechFile(Path.Combine(Path.GetTempPath(), "progress-done.wav"),
                TimeSpan.FromSeconds(0.1)));
            await running;
        });
    }

    private static AudioToolViewData CreateData(AudioToolPreview? preview = null,
        Func<Task<SpeechFile>>? synthesizeGate = null) => new(
        (_, _, _, _, _) => Task.FromResult(new Transcript([], TimeSpan.Zero, false)),
        (_, _, path, progress, _) =>
        {
            progress?.Report(new AudioWorkProgress(2, 3, "2 / 3"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, UiharuMind.Core.AI.Audio.WavEncoder.Encode(new float[2400], 24000, 1));
            return synthesizeGate?.Invoke()
                   ?? Task.FromResult(new SpeechFile(path, TimeSpan.FromSeconds(0.1)));
        },
        new RecordingAudioPlayer(),
        new AudioToolActions(
            () => Task.FromResult<string?>("talk.wav"),
            () => Task.FromResult<string?>("从文件读来的文字。"),
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            _ => { }),
        [],
        Path.Combine(Path.GetTempPath(), "uiharu-audio-tool-headless"),
        new RecordingMessageService(),
        preview: preview ?? new AudioToolPreview((_, _, _) => Task.FromResult(true), () => { }));

    private void Capture(string name)
    {
        string dir = Environment.GetEnvironmentVariable("MODEL_DOWNLOAD_SHOTS_DIR") ?? Path.GetTempPath();
        Directory.CreateDirectory(dir);
        _window!.UpdateLayout();
        using Bitmap frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(_window)
                             ?? throw new InvalidOperationException("空帧");
        frame.Save(Path.Combine(dir, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}
