using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// 流式 TTS 输出格式按模型探测并缓存：一个模型只探一次、并发只探一次、
/// 探测失败回退兜底（且下次再试）、调用方取消不污染共享探测
/// </summary>
public class AudioCppStreamingFormatCacheTests
{
    [Fact]
    public async Task Get_ProbesOncePerModel_ThenCaches()
    {
        int calls = 0;
        AudioCppStreamingFormatCache cache = new((_, _, _) =>
        {
            calls++;
            return Task.FromResult<AudioCppStreamingFormat?>(new AudioCppStreamingFormat(16000, 1));
        });

        AudioCppStreamingFormat first = await cache.GetAsync("voxcpm1", null, CancellationToken.None);
        AudioCppStreamingFormat second = await cache.GetAsync("voxcpm1", "some-voice", CancellationToken.None);

        Assert.Equal(new AudioCppStreamingFormat(16000, 1), first);
        Assert.Equal(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Get_DifferentModels_HaveTheirOwnFormats()
    {
        AudioCppStreamingFormatCache cache = new((modelId, _, _) => Task.FromResult<AudioCppStreamingFormat?>(
            modelId switch
            {
                "voxcpm1" => new AudioCppStreamingFormat(16000, 1),
                "voxcpm2" => new AudioCppStreamingFormat(48000, 1),
                _ => new AudioCppStreamingFormat(48000, 2)
            }));

        Assert.Equal(new AudioCppStreamingFormat(16000, 1), await cache.GetAsync("voxcpm1", null, CancellationToken.None));
        Assert.Equal(new AudioCppStreamingFormat(48000, 1), await cache.GetAsync("voxcpm2", null, CancellationToken.None));
        Assert.Equal(new AudioCppStreamingFormat(48000, 2), await cache.GetAsync("moss-tts-nano-q8_0", null, CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentGet_SameModel_ProbesOnce()
    {
        int calls = 0;
        TaskCompletionSource<AudioCppStreamingFormat?> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioCppStreamingFormatCache cache = new((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return gate.Task;
        });

        Task<AudioCppStreamingFormat> first = cache.GetAsync("voxcpm1", null, CancellationToken.None);
        Task<AudioCppStreamingFormat> second = cache.GetAsync("voxcpm1", null, CancellationToken.None);
        gate.SetResult(new AudioCppStreamingFormat(16000, 1));

        Assert.Equal(new AudioCppStreamingFormat(16000, 1), await first);
        Assert.Equal(new AudioCppStreamingFormat(16000, 1), await second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancelledCaller_DoesNotCancelSharedProbe()
    {
        bool probeCancelled = false;
        TaskCompletionSource<AudioCppStreamingFormat?> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AudioCppStreamingFormatCache cache = new((_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => probeCancelled = true);
            return gate.Task;
        });

        using CancellationTokenSource cancel = new();
        Task<AudioCppStreamingFormat> cancelled = cache.GetAsync("voxcpm1", null, cancel.Token);
        Task<AudioCppStreamingFormat> waiting = cache.GetAsync("voxcpm1", null, CancellationToken.None);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        gate.SetResult(new AudioCppStreamingFormat(16000, 1));

        Assert.Equal(new AudioCppStreamingFormat(16000, 1), await waiting);
        Assert.False(probeCancelled);
    }

    [Fact]
    public async Task ProbeReturnsNothing_FallsBackToDefault_AndRetriesNextTime()
    {
        int calls = 0;
        AudioCppStreamingFormatCache cache = new((_, _, _) =>
        {
            calls++;
            return Task.FromResult<AudioCppStreamingFormat?>(calls == 1
                ? null
                : new AudioCppStreamingFormat(16000, 1));
        });

        AudioCppStreamingFormat fallback = await cache.GetAsync("voxcpm1", null, CancellationToken.None);
        Assert.Equal(AudioCppStreamingFormatCache.FallbackSampleRateHz, fallback.SampleRateHz);
        Assert.Equal(AudioCppStreamingFormatCache.FallbackChannels, fallback.Channels);
        Assert.Equal(48000, fallback.SampleRateHz); //M0 按 moss_tts_nano 测的兜底值
        Assert.Equal(2, fallback.Channels);

        AudioCppStreamingFormat retried = await cache.GetAsync("voxcpm1", null, CancellationToken.None);
        Assert.Equal(new AudioCppStreamingFormat(16000, 1), retried);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ProbeThrows_FallsBackInsteadOfFailingStream()
    {
        AudioCppStreamingFormatCache cache = new((_, _, _) =>
            Task.FromException<AudioCppStreamingFormat?>(new InvalidOperationException("server down")));

        AudioCppStreamingFormat format = await cache.GetAsync("voxcpm1", null, CancellationToken.None);

        Assert.Equal(AudioCppStreamingFormatCache.FallbackSampleRateHz, format.SampleRateHz);
        Assert.Equal(AudioCppStreamingFormatCache.FallbackChannels, format.Channels);
    }
}
