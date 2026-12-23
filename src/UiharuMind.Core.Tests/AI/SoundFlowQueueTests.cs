using SoundFlow.Enums;
using SoundFlow.Providers;
using SoundFlow.Structs;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.Tests.AI;

/// <summary>
/// 流式输出依赖的队列行为：满队列上阻塞的 AddSamples 必须能被 Reset 叫醒（停止朗读时用），
/// 否则 UI 线程停止播放会卡在锁上
/// </summary>
public class SoundFlowQueueTests
{
    [Fact]
    public async Task QueueFullBlock_UnblockedByReset()
    {
        AudioFormat format = SoundFlowRuntime.FloatFormat(48000, 2);
        using QueueDataProvider provider = new(format, 1000, QueueFullBehavior.Block);
        provider.AddSamples(new float[900]);
        Task add = Task.Run(() => provider.AddSamples(new float[500])); // 队列只剩 100，放不下 500 → 阻塞
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(add.IsCompleted);

        provider.Reset();
        await add.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }
}
