namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 常驻输出会话：一段段入队、边入边播，可立即清空。与一次性 <see cref="IAudioPlayer"/> 分开，
/// 实时语音要"首包即出声 + 随时打断静音"，一次性的开设备/关设备语义满足不了。
/// </summary>
public interface IAudioOutput : IAsyncDisposable
{
    /// <summary>设备是否仍打开</summary>
    bool IsOpen { get; }

    /// <summary>已入队未播完的剩余播放时长（按当前语速估算）</summary>
    TimeSpan Backlog { get; }

    /// <summary>已播放的累计采样帧数（按设备格式计）</summary>
    long PlayedSamples { get; }

    /// <summary>入队一段单声道 float；实现负责按源采样率转成设备格式，并按残差语速（模型没变速时要补的倍率）播放</summary>
    void Enqueue(ReadOnlySpan<float> mono, int sampleRateHz, float playbackSpeed = 1f);

    /// <summary>等队列清空且设备尾音排完</summary>
    Task WaitDrainedAsync(CancellationToken cancellationToken);

    /// <summary>临时静音/恢复输出（不改队列）：抢话回声探针用</summary>
    void SetMuted(bool muted);

    /// <summary>暂停播放并保留队列与播放位置；已暂停时重复调用无副作用</summary>
    void Pause();

    /// <summary>从暂停位置继续播放；未暂停时无副作用</summary>
    void Resume();

    /// <summary>立刻静音并丢弃未播内容；设备保持打开，暂停状态一并解除</summary>
    void Clear();
}

/// <summary>打开一个常驻输出会话</summary>
public interface IStreamingAudioPlayer
{
    /// <summary>打开设备并启动播放会话</summary>
    Task<IAudioOutput> OpenAsync(CancellationToken cancellationToken);
}
