using System.Threading;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 无依赖的"实时语音是否占用"标志：听写、热键、朗读、自动朗读查询它来决定是否拒绝/抑制。
/// 本身不依赖任何服务，避免与 RealtimeVoiceService 形成 DI 环。
/// </summary>
public sealed class RealtimeVoiceGate
{
    private int _active;

    /// <summary>实时语音是否正在进行</summary>
    public bool IsActive => Volatile.Read(ref _active) != 0;

    /// <summary>占用</summary>
    public void Enter() => Interlocked.Exchange(ref _active, 1);

    /// <summary>释放</summary>
    public void Leave() => Interlocked.Exchange(ref _active, 0);
}
