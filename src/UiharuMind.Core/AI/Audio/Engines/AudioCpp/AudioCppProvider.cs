using System.Globalization;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 本地引擎 provider（ADR 0071 的 LocalEngine 类）：用哪个模型、哪个音色每次请求现取设置，
/// 进程归 <see cref="AudioCppEngine"/>，本类只管把请求打到服务上
/// </summary>
public sealed class AudioCppProvider : IAudioProvider, IStreamingTranscriber, IStreamingAudioSynthesizer, IDisposable
{
    private static readonly Lazy<AudioCppProvider> SharedInstance = new(() => new AudioCppProvider(AudioCppEngine.Shared));

    private readonly AudioCppEngine _engine;
    private readonly AudioCppVoiceResolver _voices;
    private readonly AudioCppStreamingFormatCache _streamingFormats; //流式 TTS 输出格式，按模型探测并缓存
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private OpenAiCompatibleAudioClient? _client; //随 server 地址换，共用 _http，换掉不影响在途请求

    private const string StreamingFormatProbeText = "嗯"; //探测只为一字出 WAV 头，越短越快
    private const string FallbackAsrMaxTokens = "8192"; //spec 没给上限时的兜底：带时间戳/说话人标记的输出容易顶到模型默认上限

    /// <summary>
    /// 走应用档案的那一个：朗读、听写、语音模型页签与智能体合成共用（第一次用才建）
    /// </summary>
    public static AudioCppProvider Shared => SharedInstance.Value;

    public AudioCppProvider(AudioCppEngine engine)
    {
        _engine = engine;
        _voices = new AudioCppVoiceResolver(engine);
        _streamingFormats = new AudioCppStreamingFormatCache(ProbeStreamingFormatAsync);
    }

    /// <summary>
    /// 本地引擎的 provider id（<see cref="SpeechStyle.Provider"/> 指定用本地时填它）
    /// </summary>
    public const string LocalId = "AudioCpp";

    public string Id => LocalId;
    public string DisplayName => "audio.cpp";
    public EAudioProviderKind Kind => EAudioProviderKind.LocalEngine;

    public IReadOnlySet<EAudioCapability> Capabilities { get; } =
        new HashSet<EAudioCapability> { EAudioCapability.Tts, EAudioCapability.Asr };

    public bool IsLocal => true;

    /// <summary>
    /// 合成。没指定音色时用设置里给这个模型选的；也没选就取模型自带的第一个（有的模型不给音色直接报错）；
    /// 会克隆却没自带音色的，第一次用时给它生成一个固定音色存进音色库
    /// </summary>
    /// <exception cref="AudioVoiceRequiredException">模型只会克隆，音色库却是空的</exception>
    public async Task<AudioSynthesisResult> SynthesizeAsync(
        AudioSynthesisRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ArgumentException("Text is required.", nameof(request));

        AudioCppModelEntry model = string.IsNullOrEmpty(request.Model)
            ? _engine.Models.Resolve(EAudioCppTask.Tts, request.Language)
            : FindModel(request.Model);
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        string? voice = await _voices.ResolveAsync(model, request.Voice, client, cancellationToken).ConfigureAwait(false);
        // 多数模型不会变速（server 对非 1 的 speed 直接报错），交给播放时变速；语气描述只给听得懂的
        AudioCppFamily? family = _engine.Models.GetFamily(model);
        float speed = request.Speed ?? 1f;
        bool native = speed != 1f && family?.AcceptsSpeed == true;
        Dictionary<string, string> options = TunedOptions(model, family, _engine.Settings);
        if (!string.IsNullOrWhiteSpace(request.Instruction) && family?.InstructionOption is { } option)
            options[option] = request.Instruction;
        AudioSynthesisResult result = await client.SynthesizeAsync(model.Id, request.Text, voice, EAudioFormat.Wav,
            cancellationToken, speed: native ? speed : null, options: options).ConfigureAwait(false);
        return WithResidualSpeed(result, family, request.Speed);
    }

    public async Task<AudioTranscriptionResult> TranscribeAsync(
        AudioTranscriptionRequest request, CancellationToken cancellationToken)
    {
        AudioCppModelEntry model = string.IsNullOrEmpty(request.Model)
            ? _engine.Models.Resolve(EAudioCppTask.Asr)
            : FindModel(request.Model, EAudioCppTask.Asr);
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string> options = AsrOptions(model, _engine.Models.GetFamily(model), _engine.Settings);
        if (options.Count == 0)
            return await client.TranscribeAsync(model.Id, request.Audio, request.Format, cancellationToken)
                .ConfigureAwait(false);

        // 上传录音的请求不带参数，改过参数的落成临时文件、把路径交给本机的 server
        string path = Path.Combine(Path.GetTempPath(), $"uiharu-asr-{Guid.NewGuid():N}.wav");
        try
        {
            await using (FileStream file = File.Create(path))
                await request.Audio.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            return await client.TranscribeFileAsync(model.Id, path, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // 识别请求的参数：声明了 max_tokens 的家族按 spec 上限兜底（没给上限用宽裕值），用户改过的值优先
    internal static Dictionary<string, string> AsrOptions(AudioCppModelEntry model, AudioCppFamily? family,
        AudioCppSettingConfig settings)
    {
        Dictionary<string, string> options = TunedOptions(model, family, settings);
        if (family?.RequestOptions.FirstOrDefault(x => x.Name == "max_tokens") is { } option &&
            !options.ContainsKey("max_tokens"))
            options["max_tokens"] = option.Max is { } max && max >= 1 && max <= int.MaxValue
                ? ((int)max).ToString(CultureInfo.InvariantCulture)
                : FallbackAsrMaxTokens;
        return options;
    }

    // 用户在参数窗里改过的；spec 已不认的（引擎升级后改了名）不发，免得 server 整个请求报错
    internal static Dictionary<string, string> TunedOptions(AudioCppModelEntry model, AudioCppFamily? family,
        AudioCppSettingConfig settings)
    {
        Dictionary<string, string> options = new(StringComparer.Ordinal);
        if (family == null || settings.ModelOptions.GetValueOrDefault(model.Id) is not { } tuned) return options;
        foreach ((string name, string value) in tuned)
            if (family.Accepts(name))
                options[name] = value;
        return options;
    }

    /// <summary>
    /// 打开流式识别会话：模型家族须含 streaming 能力，否则抛 NotSupportedException 由会话回退整段。
    /// </summary>
    public async Task<IStreamingAsrSession> OpenAsync(StreamingAsrOptions options, CancellationToken cancellationToken)
    {
        AudioCppModelEntry model = string.IsNullOrEmpty(options.Model)
            ? _engine.Models.Resolve(EAudioCppTask.Asr)
            : FindModel(options.Model, EAudioCppTask.Asr);
        AudioCppFamily? family = _engine.Models.GetFamily(model);
        if (family == null || !family.Modes.Contains("streaming", StringComparer.OrdinalIgnoreCase))
            throw new NotSupportedException($"模型 {model.Id} 不支持流式识别。");
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        return await client.OpenLiveTranscriptionAsync(model.Id, options.SampleRateHz, options.Channels, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 流式合成一段文本：模型家族须含 streaming 能力；audio.cpp 的 SSE 包里没有采样率/声道元数据，
    /// 输出格式按模型探测并缓存（第一次用该模型时发一次极短的离线 WAV 合成读 WAV 头）
    /// </summary>
    public async Task<AudioSynthesisResult> SynthesizeStreamingAsync(
        AudioSynthesisRequest request, CancellationToken cancellationToken)
    {
        AudioCppModelEntry model = string.IsNullOrEmpty(request.Model)
            ? _engine.Models.Resolve(EAudioCppTask.Tts, request.Language)
            : FindModel(request.Model);
        AudioCppFamily? family = _engine.Models.GetFamily(model);
        if (family == null || !family.Modes.Contains("streaming", StringComparer.OrdinalIgnoreCase))
            throw new NotSupportedException($"模型 {model.Id} 不支持流式合成。");

        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        string? voice = await _voices.ResolveAsync(model, request.Voice, client, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string> options = StreamingOptions(model, family, request.Instruction);
        // 先探测再起流：离线合成会占模型槽，顺序做免得和流式请求抢锁
        AudioCppStreamingFormat format = await _streamingFormats.GetAsync(model.Id, voice, cancellationToken)
            .ConfigureAwait(false);
        Log.Debug($"audio.cpp tts stream model={model.Id} voice_req={request.Voice ?? "-"} voice_used={voice ?? "-"} " +
                  $"rate={format.SampleRateHz} ch={format.Channels} text_chars={request.Text.Length} head={HeadOf(request.Text)}");

        AudioSynthesisResult result = await client.SynthesizeStreamingAsync(model.Id, request.Text, voice,
            EAudioCppStreamFormat.Sse, format.SampleRateHz, cancellationToken,
            seed: null, speed: family.AcceptsSpeed ? request.Speed : null, options: options).ConfigureAwait(false);
        return WithResidualSpeed(result with { Channels = format.Channels }, family, request.Speed);
    }

    // 模型自己不会变速时把残差写进结果、由播放端 WSOLA 补；整段与流式同口径
    private static AudioSynthesisResult WithResidualSpeed(AudioSynthesisResult result, AudioCppFamily? family,
        float? requestedSpeed)
    {
        float speed = requestedSpeed ?? 1f;
        bool native = speed != 1f && family?.AcceptsSpeed == true;
        return native || speed == 1f ? result : result with { PlaybackSpeed = speed };
    }

    /// <summary>
    /// 流式合成请求的模型参数：用户改过的 + voxcpm2 必须关掉 retry_badcase（spec 默认 true，仅离线可用）+ 语气描述
    /// </summary>
    private Dictionary<string, string> StreamingOptions(AudioCppModelEntry model, AudioCppFamily family,
        string? instruction)
    {
        Dictionary<string, string> options = TunedOptions(model, family, _engine.Settings);
        if (family.Family == "voxcpm2") options["retry_badcase"] = "false";
        if (!string.IsNullOrWhiteSpace(instruction) && family.InstructionOption is { } option)
            options[option] = instruction;
        return options;
    }

    // 探测某模型的流式输出格式：直接用已解析的音色发一次极短的离线 WAV 合成，读 WAV 头（流式 PCM 的格式与离线 WAV 一致）
    private async Task<AudioCppStreamingFormat?> ProbeStreamingFormatAsync(string modelId, string? voice,
        CancellationToken cancellationToken)
    {
        AudioCppModelEntry model = FindModel(modelId);
        AudioCppFamily? family = _engine.Models.GetFamily(model);
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        Dictionary<string, string> options = family == null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : StreamingOptions(model, family, null);
        return await ProbeFormatAsync(client, model.Id, options, voice, cancellationToken).ConfigureAwait(false);
    }

    // 日志只带开头一小截，不打整句
    private static string HeadOf(string text) => text.Length <= 20 ? text : text[..20];

    private static async Task<AudioCppStreamingFormat?> ProbeFormatAsync(OpenAiCompatibleAudioClient client,
        string modelId, Dictionary<string, string> options, string? voice, CancellationToken cancellationToken)
    {
        try
        {
            AudioSynthesisResult result = await client.SynthesizeAsync(modelId, StreamingFormatProbeText, voice,
                EAudioFormat.Wav, cancellationToken, options: options).ConfigureAwait(false);
            await using Stream audio = result.Audio;
            using MemoryStream buffer = new();
            await audio.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return WavDecoder.TryReadFormat(buffer.GetBuffer().AsSpan(0, (int)buffer.Length),
                out int sampleRate, out int channels)
                ? new AudioCppStreamingFormat(sampleRate, channels)
                : null;
        }
        catch (Exception e)
        {
            Log.Debug($"audio.cpp streaming format probe request failed model={modelId}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 当前合成模型的音色
    /// </summary>
    public Task<IReadOnlyList<string>> GetVoicesAsync(CancellationToken cancellationToken) =>
        GetVoicesAsync(_engine.Models.Resolve(EAudioCppTask.Tts), cancellationToken);

    /// <summary>
    /// 某个本地合成模型自带的音色，不含音色库（会按需拉起引擎）
    /// </summary>
    /// <param name="modelId">模型 id</param>
    /// <param name="cancellationToken">取消</param>
    /// <returns>音色 id</returns>
    /// <exception cref="AudioModelMissingException">本机没有这个模型</exception>
    public Task<IReadOnlyList<string>> GetVoicesAsync(string modelId, CancellationToken cancellationToken) =>
        GetVoicesAsync(FindModel(modelId), cancellationToken);

    // 缓存里没有就重扫一次（可能刚下完）
    private AudioCppModelEntry FindModel(string modelId, EAudioCppTask task = EAudioCppTask.Tts) =>
        _engine.Models.GetModels().FirstOrDefault(x => x.Id == modelId) ??
        _engine.Models.GetModels(true).FirstOrDefault(x => x.Id == modelId) ??
        throw new AudioModelMissingException(task);

    /// <summary>
    /// 抽一个音色：让模型不带参考音频、用随机种子念一句参考句。满意就存进音色库，之后照它克隆，声音就固定了
    /// </summary>
    /// <param name="modelId">会克隆的合成模型</param>
    /// <param name="seed">随机种子：换一个就是另一个声音，同一个种子抽出来的一样</param>
    /// <param name="cancellationToken">取消</param>
    /// <param name="text">想让它念的句子；为空按种子从参考句库里挑</param>
    /// <returns>抽到的音色</returns>
    public async Task<VoiceDraft> DrawVoiceAsync(string modelId, int seed, CancellationToken cancellationToken,
        string? text = null)
    {
        AudioCppModelEntry model = FindModel(modelId);
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        return await _voices.DrawAsync(model, seed, client, cancellationToken, text).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> GetVoicesAsync(AudioCppModelEntry model, CancellationToken cancellationToken)
    {
        OpenAiCompatibleAudioClient client = await GetClientAsync(model, cancellationToken).ConfigureAwait(false);
        return await _voices.ListNativeAsync(model, client, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    private async Task<OpenAiCompatibleAudioClient> GetClientAsync(
        AudioCppModelEntry model, CancellationToken cancellationToken)
    {
        Uri baseUri = await _engine.GetServerAsync(model, cancellationToken).ConfigureAwait(false);
        OpenAiCompatibleAudioClient? client = _client;
        if (client?.BaseUrl == baseUri.AbsoluteUri) return client;
        client = new OpenAiCompatibleAudioClient(new OpenAiAudioEndpoint(baseUri.AbsoluteUri), _http);
        _client = client;
        return client;
    }
}
