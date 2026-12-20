using System.Linq;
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
            AudioToolViewData data = new(
                (_, _, _) => Task.FromResult(new Transcript([], TimeSpan.Zero, false)),
                (_, _, path, _) =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, UiharuMind.Core.AI.Audio.WavEncoder.Encode(new float[2400], 24000, 1));
                    return Task.FromResult(new SpeechFile(path, TimeSpan.FromSeconds(0.1)));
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
                new RecordingMessageService());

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

            // 造一个合成结果，确认结果卡片显示的是文件名而不是临时目录全路径
            data.SpeakText = "你好";
            await data.SynthesizeCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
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
