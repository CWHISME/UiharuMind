using SoundFlow.Abstracts.Devices;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Providers;
using SoundFlow.Structs;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 打开一个常驻播放会话：设备只开一次、启动一次，返回一个可反复入队、可立即清空的 <see cref="IAudioOutput"/>。
/// 与一次性 <see cref="SoundFlowAudioPlayer"/> 并列，互不干扰。
/// </summary>
public sealed class SoundFlowStreamingAudioPlayer : IStreamingAudioPlayer
{
    private static readonly AudioFormat DeviceFormat = SoundFlowRuntime.FloatFormat(48000, 2);

    /// <summary>打开设备并启动播放会话</summary>
    public Task<IAudioOutput> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run<IAudioOutput>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            AudioPlaybackDevice device;
            try
            {
                device = SoundFlowRuntime.Engine.InitializePlaybackDevice(null, DeviceFormat);
            }
            catch (Exception e) when (e is not AudioDeviceException)
            {
                throw new AudioDeviceException($"No playback device: {e.Message}", e);
            }
            return new SoundFlowAudioOutput(device, device.MasterMixer, DeviceFormat);
        }, cancellationToken);
    }
}

/// <summary>
/// 常驻输出会话：<see cref="QueueDataProvider"/> 常驻挂到播放器上，入队即播，Clear 立即静音。
/// 设备可以是独立播放设备，也可以是全双工设备（取其 MasterMixer 与启停，声道数取 format）。
/// </summary>
internal sealed class SoundFlowAudioOutput : IAudioOutput
{
    private static readonly TimeSpan TailDrain = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(5); // 排空等待的余量上限：设备卡住也不无限等
    private readonly AudioDevice _device;
    private readonly Mixer _mixer;
    private readonly int _channels;
    private readonly QueueDataProvider _provider;
    private readonly SoundPlayer _player;
    private readonly object _gate = new(); // 要配合 Monitor.Wait/PulseAll 用，不能用 System.Threading.Lock
    private float _playbackSpeed = 1f; //残差语速，设给播放器 WSOLA
    private int _clearCount; // Clear 次数：等排空的一方据此提前退出
    private int _enqueueActive; // 正在入队的调用数（可能阻塞在满队列上）
    private bool _paused; // 暂停中：播放器停转，队列与位置保留
    private volatile bool _disposed;

    /// <summary></summary>
    public SoundFlowAudioOutput(AudioDevice device, Mixer mixer, AudioFormat format)
    {
        _device = device;
        _mixer = mixer;
        _channels = format.Channels;
        _provider = new QueueDataProvider(format, format.SampleRate * 30, QueueFullBehavior.Block);
        _player = new SoundPlayer(SoundFlowRuntime.Engine, format, _provider);
        _mixer.AddComponent(_player);
        _device.Start();
        _player.Play();
    }

    /// <summary>是否仍有已入队未播完的音频（诊断用）</summary>
    internal bool IsPlaying
    {
        get
        {
            lock (_gate) return !_disposed && _provider.SamplesAvailable > 0;
        }
    }

    /// <summary>设备是否仍打开</summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate) return !_disposed;
        }
    }

    /// <summary>已入队未播完的剩余播放时长（按当前语速估算）</summary>
    public TimeSpan Backlog
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? TimeSpan.Zero :
                    TimeSpan.FromSeconds(_provider.SamplesAvailable /
                                         (double)(_provider.SampleRate * _channels) / _playbackSpeed);
            }
        }
    }

    /// <summary>已播放的采样帧数（交错采样点）</summary>
    public long PlayedSamples
    {
        get
        {
            lock (_gate) return _disposed ? 0 : _provider.Position;
        }
    }

    /// <summary>入队一段单声道 float，内部转成设备格式；残差语速交给播放器 WSOLA（变速不变调，跨块连续）</summary>
    public void Enqueue(ReadOnlySpan<float> mono, int sampleRateHz, float playbackSpeed = 1f)
    {
        if (playbackSpeed <= 0f) playbackSpeed = 1f;
        float[] device = _channels == 1
            ? PcmFormatConverter.ToMono(mono, sampleRateHz, _provider.SampleRate)
            : PcmFormatConverter.ToDevice(mono, sampleRateHz);
        if (device.Length == 0) return;

        int clearsAtStart = Volatile.Read(ref _clearCount);
        lock (_gate)
        {
            if (_disposed) return;
            if (_playbackSpeed != playbackSpeed)
            {
                _playbackSpeed = playbackSpeed;
                _player.PlaybackSpeed = playbackSpeed;
            }

            _enqueueActive++;
        }

        try
        {
            // 不持 _gate 调 AddSamples：队列满时它会阻塞，Clear 必须还能 Reset 队列把这里叫醒，否则 UI 线程会死等
            // 大块按 100ms 切片追加，避免单块超过队列容量时永远等不到足够空间
            int slice = Math.Max(_channels, _provider.SampleRate * _channels / 10);
            for (int offset = 0; offset < device.Length; offset += slice)
            {
                if (Volatile.Read(ref _clearCount) != clearsAtStart) return; // 被 Clear：剩下半截不再入队
                _provider.AddSamples(device.AsSpan(offset, Math.Min(slice, device.Length - offset)));
                if (Volatile.Read(ref _clearCount) != clearsAtStart)
                {
                    // 阻塞期间被 Clear：可能刚塞进的那片也清掉，别在停止后漏出尾音
                    try { _provider.Reset(); }
                    catch (ObjectDisposedException) { }
                    return;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // 并发释放，丢弃即可
        }
        finally
        {
            lock (_gate)
            {
                _enqueueActive--;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>等队列清空且设备尾音排完；上限为当前入队时长 + 余量，Clear 会提前放行</summary>
    public async Task WaitDrainedAsync(CancellationToken cancellationToken)
    {
        int startClears = Volatile.Read(ref _clearCount);
        long deadline = Environment.TickCount64 + (long)(Backlog + TailDrain + DrainGrace).TotalMilliseconds;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _clearCount) != startClears) return; // 被 Clear 打断：已静音，无尾音可等
            bool drained;
            bool paused;
            lock (_gate)
            {
                if (_disposed) return;
                paused = _paused;
                drained = _provider.SamplesAvailable == 0 && _provider.Position >= _provider.TotalSamplesEnqueued;
            }
            if (paused)
            {
                // 暂停期间队列不会排空，也不该按超时收尾；等恢复后再重新计时
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                deadline = Environment.TickCount64 + (long)(Backlog + TailDrain + DrainGrace).TotalMilliseconds;
                continue;
            }
            if (drained) break;
            if (Environment.TickCount64 >= deadline)
            {
                Log.Warning("Streaming output drain timed out; treating playback as finished.");
                return;
            }
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
        await Task.Delay(TailDrain, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>临时静音/恢复输出（不改队列）：抢话回声探针用</summary>
    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _player.Volume = muted ? 0f : 1f;
        }
    }

    /// <summary>暂停播放并保留队列与播放位置</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _paused) return;
            _paused = true;
            _player.Pause();
        }
    }

    /// <summary>从暂停位置继续播放</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || !_paused) return;
            _paused = false;
            _player.Play();
        }
    }

    /// <summary>立刻静音并丢弃未播内容；暂停状态一并解除。先 Reset 叫醒可能阻塞在满队列上的入队调用，再切回播放</summary>
    public void Clear()
    {
        Interlocked.Increment(ref _clearCount);
        try
        {
            _provider.Reset();
        }
        catch (ObjectDisposedException)
        {
            // 已经收尾
        }
        lock (_gate)
        {
            if (_disposed || !_paused) return;
            _paused = false;
            _player.Play();
        }
    }

    /// <summary>释放：停播放器、关设备</summary>
    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _clearCount);
        try
        {
            if (!_provider.IsDisposed) _provider.Reset(); // 叫醒可能还卡在满队列里的入队调用
        }
        catch (ObjectDisposedException)
        {
        }

        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            while (_enqueueActive > 0) Monitor.Wait(_gate);
            _player.Stop();
            _mixer.RemoveComponent(_player);
            _device.Stop();
            _player.Dispose();
            _provider.Dispose();
            _device.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
