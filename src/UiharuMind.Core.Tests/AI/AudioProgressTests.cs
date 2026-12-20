using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// 音频活的进度：合成按句报（总量已知），转写按段报（总量未知，Total 为 0）
/// </summary>
public class AudioProgressTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"uiharu-audio-progress-{Guid.NewGuid():N}");

    public AudioProgressTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Synthesizer_ReportsEachSentence_WithKnownTotal()
    {
        CountingProvider provider = new();
        SpeechFileSynthesizer synthesizer = new(_ => provider);
        List<AudioWorkProgress> reports = [];
        Progress<AudioWorkProgress> progress = new(reports.Add);

        await synthesizer.SynthesizeAsync(
            "这是第一句比较长一点的中文，用来让分句器切成段。" +
            "这是第二句同样比较长的中文，确保不只切成一句。" +
            "这是第三句也是比较长的中文，这样就能验证进度逐句上报。",
            null, Path.Combine(_root, "out.wav"), default, progress);

        Assert.True(provider.Calls > 1); //确实切成了多句
        Assert.Equal(provider.Calls + 1, reports.Count); //起点 0 + 每句一条
        Assert.Equal(0, reports[0].Done);
        Assert.Equal(Enumerable.Range(1, provider.Calls), reports.Skip(1).Select(x => x.Done));
        Assert.All(reports, x => Assert.Equal(provider.Calls, x.Total));
    }

    [Fact]
    public async Task Transcriber_ReportsProcessedTime_WithUnknownTotal()
    {
        // 喂有声音的采样（全零会被切段器当静音，认不出段、就不会上报进度）
        CountingAsr asr = new();
        AudioFileTranscriber transcriber = new(() => asr, (_, _) => new TwoWindowReader(),
            window: TimeSpan.FromSeconds(6));
        List<AudioWorkProgress> reports = [];
        Progress<AudioWorkProgress> progress = new(reports.Add);

        await transcriber.TranscribeAsync("fake.wav", false, default, progress);

        Assert.True(asr.Calls > 0);
        Assert.NotEmpty(reports);
        Assert.All(reports, x => Assert.Equal(0, x.Total)); //总量事先未知
        Assert.All(reports, x => Assert.Contains("段", x.Detail)); //带已处理时长与段数
        Assert.Equal(reports.Select(x => x.Done), reports.Select(x => x.Done).Order()); //单调递增
    }

    private sealed class CountingProvider : IAudioProvider
    {
        public int Calls { get; private set; }
        public string Id => "fake";
        public string DisplayName => "fake";
        public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;
        public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability>();
        public bool IsLocal => true;

        public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new AudioSynthesisResult(
                new MemoryStream(WavEncoder.Encode(new float[160], 16000, 1)), EAudioFormat.Wav));
        }

        public Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CountingAsr : IAudioProvider
    {
        public int Calls { get; private set; }
        public string Id => "fake";
        public string DisplayName => "fake";
        public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;
        public IReadOnlySet<EAudioCapability> Capabilities { get; } = new HashSet<EAudioCapability>();
        public bool IsLocal => true;

        public Task<AudioSynthesisResult> SynthesizeAsync(AudioSynthesisRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<AudioTranscriptionResult> TranscribeAsync(AudioTranscriptionRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            using MemoryStream sink = new();
            await request.Audio.CopyToAsync(sink, cancellationToken);
            return new AudioTranscriptionResult("你好");
        }
    }

    // 先给满一窗有声采样，再给半窗，最后读完
    private sealed class TwoWindowReader : IAudioFileReader
    {
        private int _read;
        public int Read(float[] buffer)
        {
            _read++;
            int count = _read switch { 1 => buffer.Length, 2 => buffer.Length / 2, _ => 0 };
            for (int i = 0; i < count; i++) buffer[i] = 0.5f * MathF.Sin(2 * MathF.PI * 220 * i / 16000);
            return count;
        }

        public void Dispose() { }
    }
}
