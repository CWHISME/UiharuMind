using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 转写：按停顿切段（不超上限、在安静处下刀、无声段不送）；逐段识别拼全文、存 txt，字幕模式另存 SRT；
/// 格式不对、文件不在给出能照做的提示
/// </summary>
public sealed class TranscribeAudioToolTests : IDisposable
{
    private const int Rate = 16000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uiharu-transcribe-" + Guid.NewGuid().ToString("N"));
    private readonly List<int> _sentLengths = []; //每次送去识别的采样数

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Segmenter_CutsInPauses_DropsSilence_AndRespectsTheMaximum()
    {
        // 说 3 秒、停 1 秒、说 3 秒、静 5 秒、说 12 秒（中间没停顿）
        float[] audio = [.. Speech(3), .. Silence(1), .. Speech(3), .. Silence(5), .. Speech(12)];

        IReadOnlyList<AudioSpan> spans = SpeechSegmenter.Split(audio, Rate, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(8));

        Assert.All(spans, x => Assert.True(x.Length <= 8 * Rate));
        Assert.InRange(spans[0].End, 3 * Rate, 4 * Rate); //第一刀落在第一次停顿里
        Assert.DoesNotContain(spans, x => x.Start >= 7 * Rate + Rate && x.End <= 12 * Rate); //整段无声的没送
        Assert.Equal(audio.Length, spans[^1].End);
    }

    [Fact]
    public async Task Subtitles_WriteTextAndSrt_AndReturnAnExcerpt()
    {
        string result = await Invoke("talk.wav", subtitles: true,
            [.. Speech(3), .. Silence(1), .. Speech(3), .. Silence(1), .. Speech(3)]);

        Assert.StartsWith("已转写 11 秒音频。", result);
        Assert.Contains("字幕: $DRAFT/transcripts/talk.srt", result);
        string srt = await File.ReadAllTextAsync(Path.Combine(_root, "draft", "transcripts", "talk.srt"),
            TestContext.Current.CancellationToken);
        Assert.StartsWith("1\n00:00:00,000 --> 00:00:0", srt);
        Assert.Contains("\n2\n", srt);
        string text = await File.ReadAllTextAsync(Path.Combine(_root, "draft", "transcripts", "talk.txt"),
            TestContext.Current.CancellationToken);
        Assert.Equal("第1段第2段第3段", text); //中文段间不补空格
        Assert.EndsWith(text, result);
    }

    [Fact]
    public async Task PlainMode_UsesShortSegments_WithoutWritingSrt()
    {
        await Invoke("talk.wav", subtitles: false, [.. Speech(3), .. Silence(1), .. Speech(3), .. Silence(1), .. Speech(3)]);

        Assert.True(_sentLengths.Count > 1); //与字幕模式一样按短段切，避免单次输出过长
        Assert.All(_sentLengths, x => Assert.True(x <= 8 * Rate));
        Assert.False(File.Exists(Path.Combine(_root, "draft", "transcripts", "talk.srt")));
    }

    [Fact]
    public async Task WrongFormatOrMissingFile_SaysWhatToDo()
    {
        Assert.Contains("ffmpeg", await Invoke("clip.mp4", subtitles: false, Speech(1)));
        Assert.StartsWith("Error: 找不到文件：", await Invoke("nope.wav", subtitles: false, Speech(1), create: false));
        Assert.Empty(_sentLengths);
    }

    private async Task<string> Invoke(string file, bool subtitles, float[] audio, bool create = true)
    {
        string workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        if (create) await File.WriteAllBytesAsync(Path.Combine(workspace, file), [0], TestContext.Current.CancellationToken);
        AudioFileTranscriber transcriber = new(() => new CountingAsr(_sentLengths),
            (_, _) => new MemoryAudioFileReader(audio));
        AIFunction tool = (AIFunction)TranscribeAudioTool.Create(new AgentPathResolver(workspace, Path.Combine(_root, "draft")),
            transcriber);
        return (await tool.InvokeAsync(new AIFunctionArguments { ["path"] = file, ["subtitles"] = subtitles },
            TestContext.Current.CancellationToken))?.ToString() ?? "";
    }

    private static float[] Speech(double seconds) =>
        Enumerable.Range(0, (int)(seconds * Rate)).Select(i => 0.3f * MathF.Sin(2 * MathF.PI * 200 * i / Rate)).ToArray();

    private static float[] Silence(double seconds) => new float[(int)(seconds * Rate)];

    [Fact]
    public async Task LongAudio_StreamsInWindows_WithContinuousTimeline()
    {
        List<float> audio = [];
        for (int i = 0; i < 8; i++)
        {
            audio.AddRange(Speech(4));
            if (i < 7) audio.AddRange(Silence(1));
        }

        List<int> sent = [];
        AudioFileTranscriber transcriber = new(() => new CountingAsr(sent),
            (_, _) => new MemoryAudioFileReader(audio.ToArray()), TimeSpan.FromSeconds(5));

        Transcript result = await transcriber.TranscribeAsync("long.wav", false, TestContext.Current.CancellationToken);

        Assert.True(sent.Count >= 3); //超过一窗，分了多批识别
        Assert.Equal(TimeSpan.FromSeconds(39), result.Duration);
        Assert.NotEmpty(result.Segments);
        for (int i = 1; i < result.Segments.Count; i++)
            Assert.True(result.Segments[i].Start >= result.Segments[i - 1].End); //跨窗不倒退、不重复
        Assert.True(result.Segments[^1].End <= result.Duration);
    }

    [Fact]
    public async Task ContinuousSpeech_WithSmallWindow_StillProgresses()
    {
        // 全是语音、没有静音可下刀：段长卡在 maxLength=8s，窗口比它小，
        // 每个候选段的 End 都越过重叠边界。不能让待处理区无限涨，也不能丢文本。
        float[] audio = Speech(40);
        List<int> sent = [];
        AudioFileTranscriber transcriber = new(() => new CountingAsr(sent),
            (_, _) => new MemoryAudioFileReader(audio), TimeSpan.FromSeconds(5));

        Transcript result = await transcriber.TranscribeAsync("continuous.wav", false, TestContext.Current.CancellationToken);

        Assert.True(sent.Count >= 3); //确实按窗口推进了，没有卡在第一窗
        Assert.Equal(TimeSpan.FromSeconds(40), result.Duration);
        Assert.Equal(sent.Count, result.Segments.Count); //每段都识别了，没丢
    }

    // 把一段内存音频当作文件读，读空为止
    private sealed class MemoryAudioFileReader : IAudioFileReader
    {
        private readonly float[] _samples;
        private int _position;

        public MemoryAudioFileReader(float[] samples)
        {
            _samples = samples;
        }

        public int Read(float[] buffer)
        {
            int count = Math.Min(buffer.Length, _samples.Length - _position);
            _samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public void Dispose()
        {
        }
    }

    // 第几次识别就回「第 N 段」
    private sealed class CountingAsr(List<int> sent) : IAudioProvider
    {
        public string Id => "asr";
        public string DisplayName => "asr";
        public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;
        public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability> { EAudioCapability.Asr };
        public bool IsLocal => true;

        public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
            CancellationToken cancellationToken)
        {
            sent.Add((int)((request.Audio.Length - 44) / 2));
            return Task.FromResult(new AudioTranscriptionResult($"第{sent.Count}段"));
        }
    }
}
