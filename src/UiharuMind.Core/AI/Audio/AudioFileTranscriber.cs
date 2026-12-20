namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 一段识别结果：起止时间与文字
/// </summary>
/// <param name="Start">起</param>
/// <param name="End">止</param>
/// <param name="Text">文字</param>
public sealed record TranscriptSegment(TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// 一个音频文件的识别结果
/// </summary>
/// <param name="Segments">各段（无声、没认出字的段不在里面）</param>
/// <param name="Duration">整个音频多长</param>
/// <param name="Truncated">保留字段：现在不再截断，恒为 false</param>
public sealed record Transcript(IReadOnlyList<TranscriptSegment> Segments, TimeSpan Duration, bool Truncated)
{
    /// <summary>
    /// 全文（段间按语种接：两边有一边是中日韩文字就直接接，否则补个空格）
    /// </summary>
    public string Text => Segments.Aggregate("", (text, segment) =>
        text.Length == 0 ? segment.Text
        : IsCjk(text[^1]) || IsCjk(segment.Text[0]) ? text + segment.Text
        : text + " " + segment.Text);

    private static bool IsCjk(char c) => c >= '\u2E80';
}

/// <summary>
/// 音频文件的一块块读取器：逐窗读取并解码，长音频不必整段进内存
/// </summary>
public interface IAudioFileReader : IDisposable
{
    /// <summary>
    /// 读下一批单声道采样到缓冲区
    /// </summary>
    /// <param name="buffer">接收采样的缓冲区</param>
    /// <returns>实际读到的采样数；0 表示读完</returns>
    int Read(float[] buffer);
}

/// <summary>
/// 把音频文件转成文字（智能体用）：解成 16 kHz 单声道，按停顿切段逐段识别——段的起止就是字幕的时间轴，
/// 与用哪家识别无关。字幕模式切得短（一段一两句），纯文字模式切得长（少发几次请求）。
/// 文件按窗口流式读，窗口之间留一点重叠给切段，长音频不整段进内存、也没有时长上限
/// </summary>
public sealed class AudioFileTranscriber
{
    private const int SampleRate = IAudioRecorder.SpeechSampleRate;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(5);

    private readonly Func<IAudioProvider> _asr;
    private readonly Func<string, int, IAudioFileReader> _openReader;
    private readonly string? _model; //provider 自己的模型 id；null 用 provider 默认
    private readonly TimeSpan _window;
    private readonly TimeSpan _overlap; //窗长的 1/30：默认 5 分钟即 10 秒

    /// <param name="asr">识别用的 provider（每次现取）</param>
    /// <param name="openReader">打开流式读取器；null 用 SoundFlow</param>
    /// <param name="window">每窗多长；null 为 5 分钟（测试可用小值）</param>
    /// <param name="model">provider 自己的模型 id；null 用 provider 当前的默认</param>
    public AudioFileTranscriber(Func<IAudioProvider> asr,
        Func<string, int, IAudioFileReader>? openReader = null, TimeSpan? window = null, string? model = null)
    {
        _asr = asr;
        _openReader = openReader ?? SoundFlowAudioFile.OpenReader;
        _model = model;
        _window = window ?? WindowDuration;
        _overlap = _window / 30;
    }

    /// <summary>
    /// 走应用档案的那一个（听写默认用哪个就用哪个）
    /// </summary>
    public static AudioFileTranscriber Shared { get; } = new(() => AudioRouter.Shared.Resolve(EAudioCapability.Asr));

    /// <summary>
    /// 识别
    /// </summary>
    /// <param name="path">音频文件（wav / mp3 / flac）</param>
    /// <param name="subtitles">切成字幕长短的段</param>
    /// <param name="cancellationToken">取消</param>
    /// <param name="progress">逐段进度；总量事先未知，Done 报已处理的音频秒数</param>
    /// <returns>结果</returns>
    /// <exception cref="NotSupportedException">格式解不了</exception>
    public async Task<Transcript> TranscribeAsync(string path, bool subtitles, CancellationToken cancellationToken,
        IProgress<AudioWorkProgress>? progress = null)
    {
        using IAudioFileReader reader = _openReader(path, SampleRate);
        IAudioProvider asr = _asr();

        int windowSamples = (int)(SampleRate * _window.TotalSeconds);
        int overlapSamples = (int)(SampleRate * _overlap.TotalSeconds);
        float[] buffer = new float[windowSamples];
        List<float> pending = [];
        List<TranscriptSegment> segments = [];
        long offset = 0; //已经识别掉的采样数，给各段时间戳加偏移

        while (true)
        {
            int read = await Task.Run(() => reader.Read(buffer), cancellationToken).ConfigureAwait(false);
            if (read > 0) pending.AddRange(buffer.AsSpan(0, read));

            bool last = read == 0;
            if (!last && pending.Count < windowSamples) continue;

            if (pending.Count > 0)
            {
                // 末尾留一点给下一窗，免得把一句话切在窗口边上；读到头了就全处理。
                // 攒够两窗还没推进，说明是连续语音、切不出落在重叠区之前的段——这时放宽边界
                // 把已攒的段处理掉，宁可切在窗口边上，也不能让 pending 无界增长直到 OOM
                int boundary = last || pending.Count >= windowSamples * 2
                    ? pending.Count
                    : Math.Max(0, pending.Count - overlapSamples);
                float[] samples = pending.ToArray();
                IReadOnlyList<AudioSpan> spans = Split(samples, subtitles);
                int processed = 0;
                foreach (AudioSpan span in spans)
                {
                    if (span.End > boundary && !last) break;
                    if (span.End <= processed) continue;

                    using MemoryStream wav = new(WavEncoder.Encode(samples.AsSpan(span.Start, span.Length), SampleRate, 1), false);
                    AudioTranscriptionResult result = await asr.TranscribeAsync(
                        new AudioTranscriptionRequest(wav, EAudioFormat.Wav, _model), cancellationToken).ConfigureAwait(false);
                    string text = result.Text.Trim();
                    if (text.Length > 0)
                        segments.Add(new TranscriptSegment(At(offset + span.Start), At(offset + span.End), text));
                    processed = span.End;
                }

                // 只有整窗都没认出内容（比如全是静音）才往前丢；段落在重叠区是留给下一窗的，不能丢
                if (spans.Count == 0 && !last && pending.Count >= windowSamples * 2) processed = boundary;
                if (processed > 0)
                {
                    offset += processed;
                    pending.RemoveRange(0, processed);
                    // 流式读取事先不知道总时长，报已处理秒数；界面用不确定进度条配这段文字
                    TimeSpan done = At(offset);
                    progress?.Report(new AudioWorkProgress((int)done.TotalSeconds, 0,
                        $"{done:mm\\:ss} · {segments.Count} 段"));
                }
            }

            if (last) break;
        }

        return new Transcript(segments, At(offset + pending.Count), false);
    }

    private static IReadOnlyList<AudioSpan> Split(float[] samples, bool subtitles) =>
        subtitles
            ? SpeechSegmenter.Split(samples, SampleRate, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(8))
            : SpeechSegmenter.Split(samples, SampleRate, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));

    private static TimeSpan At(long sample) => TimeSpan.FromSeconds(sample / (double)SampleRate);
}
