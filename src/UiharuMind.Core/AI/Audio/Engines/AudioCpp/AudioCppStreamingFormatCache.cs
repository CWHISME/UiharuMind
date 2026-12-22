using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>audio.cpp 流式 TTS 每包 PCM 的输出格式（采样率 + 声道数）</summary>
/// <param name="SampleRateHz">采样率</param>
/// <param name="Channels">声道数</param>
internal readonly record struct AudioCppStreamingFormat(int SampleRateHz, int Channels);

/// <summary>
/// 按模型探测并缓存 audio.cpp 流式 TTS 的输出格式。audio.cpp 的 SSE 事件与响应头里没有采样率/声道元数据，
/// 各模型输出格式又不同（voxcpm1 16 kHz 单声道、voxcpm2 48 kHz 单声道、moss_tts_nano 48 kHz 双声道），
/// 所以第一次用某模型流式合成前先探一次；同一模型只探一次，并发触发也只探一次
/// </summary>
internal sealed class AudioCppStreamingFormatCache
{
    /// <summary>探测失败时的兜底采样率：只是兜底，不代表模型正确格式（M0 按 moss_tts_nano 测的是 48 kHz）</summary>
    public const int FallbackSampleRateHz = 48000;

    /// <summary>探测失败时的兜底声道数：只是兜底，不代表模型正确格式（M0 按 moss_tts_nano 测的是双声道）</summary>
    public const int FallbackChannels = 2;

    private readonly Func<string, string?, CancellationToken, Task<AudioCppStreamingFormat?>> _probe; //探测某模型的输出格式；null = 探测失败
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<AudioCppStreamingFormat?>> _formats = new(StringComparer.Ordinal); //按 model.Id 缓存

    /// <param name="probe">探测委托：入参是 model.Id 与可供重试的音色，返回 null 表示没探出来</param>
    public AudioCppStreamingFormatCache(Func<string, string?, CancellationToken, Task<AudioCppStreamingFormat?>> probe)
    {
        _probe = probe;
    }

    /// <summary>
    /// 某模型的流式输出格式：没探过就先探一次（并发同时触发只探一次）；探测失败回退兜底值，且不缓存失败、下次再试
    /// </summary>
    /// <param name="modelId">模型 id</param>
    /// <param name="voice">探测时模型非要音色才肯合成的话用这个（只用于探测）</param>
    /// <param name="cancellationToken">取消本次等待（探测本身不随之取消，并发等待方还要用它的结果）</param>
    /// <returns>该模型的流式输出格式</returns>
    public async Task<AudioCppStreamingFormat> GetAsync(string modelId, string? voice, CancellationToken cancellationToken)
    {
        Task<AudioCppStreamingFormat?> task;
        lock (_gate)
        {
            if (!_formats.TryGetValue(modelId, out task!))
            {
                task = ProbeAsync(modelId, voice);
                _formats[modelId] = task;
            }
        }

        AudioCppStreamingFormat? format;
        try
        {
            format = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }

        if (format is { } known) return known;

        lock (_gate)
        {
            if (_formats.TryGetValue(modelId, out Task<AudioCppStreamingFormat?>? cached) && ReferenceEquals(cached, task))
                _formats.Remove(modelId);
        }
        return new AudioCppStreamingFormat(FallbackSampleRateHz, FallbackChannels);
    }

    // 探测不向外抛异常：失败打警告返回 null，由 GetAsync 兜底并在下次重试
    private async Task<AudioCppStreamingFormat?> ProbeAsync(string modelId, string? voice)
    {
        try
        {
            AudioCppStreamingFormat? format = await _probe(modelId, voice, CancellationToken.None).ConfigureAwait(false);
            if (format is { } known)
            {
                Log.Debug($"audio.cpp streaming format model={modelId} rate={known.SampleRateHz} channels={known.Channels}");
                return known;
            }
            Log.Warning($"audio.cpp streaming format probe failed model={modelId}; fallback {FallbackSampleRateHz} Hz {FallbackChannels} ch (not the model's real format).");
            return null;
        }
        catch (Exception e)
        {
            Log.Warning($"audio.cpp streaming format probe failed model={modelId}; fallback {FallbackSampleRateHz} Hz {FallbackChannels} ch (not the model's real format): {e.Message}");
            return null;
        }
    }
}
