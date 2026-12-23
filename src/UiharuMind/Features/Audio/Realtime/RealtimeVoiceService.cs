using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.Instances;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 全局唯一的实时语音入口：闸门、确认、预热与就绪检查、启动/停止、对外状态事件。不直接做 VAD/播放。
/// </summary>
public sealed class RealtimeVoiceService : IRealtimeVoiceService
{
    private readonly IAudioCapture _capture;
    private readonly IStreamingAudioPlayer _player;
    private readonly IFullDuplexAudioFactory _fullDuplex;
    private readonly AudioRouter _router;
    private readonly IDictationService _dictation;
    private readonly IReadAloudService _readAloud;
    private readonly RealtimeVoiceGate _gate;
    private readonly Func<IVadDetector> _vadFactory;
    private readonly Func<IStreamingTranscriber?> _transcriberFactory;
    private readonly Func<IAudioProvider, IStreamingAudioSynthesizer?> _synthesizerFactory;
    private readonly Action<Action> _post;
    private readonly RealtimeVoiceSettingConfig _settings;
    private readonly Func<float>? _speed; //全局朗读语速；交给会话做角色语速的回退
    private readonly Func<ISemanticTurnDetector?>? _semanticFactory; //语义判停检测器工厂（无模型时返回 null）
    private readonly SemaphoreSlim _gateLock = new(1, 1);

    private RealtimeVoiceSession? _session;
    private IRealtimeVoiceBinding? _activeBinding; // 正在承载会话的那份绑定（IsHosting 的判据）
    private IDisposable? _crossProcessLease; // 跨进程独占：另一实例进入实时会被拒；崩溃时系统自动释放
    private ERealtimeVoiceState _state = ERealtimeVoiceState.Idle;
    private double _level;
    private string _heardText = "";

    /// <summary></summary>
    public RealtimeVoiceService(
        IAudioCapture capture, IStreamingAudioPlayer player, IFullDuplexAudioFactory fullDuplex, AudioRouter router,
        IDictationService dictation, IReadAloudService readAloud, RealtimeVoiceGate gate,
        Action<Action> post, Func<IVadDetector> vadFactory, Func<IStreamingTranscriber?> transcriberFactory,
        Func<IAudioProvider, IStreamingAudioSynthesizer?> synthesizerFactory, RealtimeVoiceSettingConfig settings,
        Func<float>? speed, Func<ISemanticTurnDetector?>? semanticFactory = null)
    {
        _capture = capture;
        _player = player;
        _fullDuplex = fullDuplex;
        _router = router;
        _dictation = dictation;
        _readAloud = readAloud;
        _gate = gate;
        _post = post;
        _vadFactory = vadFactory;
        _transcriberFactory = transcriberFactory;
        _synthesizerFactory = synthesizerFactory;
        _settings = settings;
        _speed = speed;
        _semanticFactory = semanticFactory;
    }

    /// <summary>当前状态</summary>
    public ERealtimeVoiceState State => _state;

    /// <summary>是否正在进行</summary>
    public bool IsActive => _gate.IsActive;

    /// <summary>这份绑定是不是当前正在承载会话的那一份</summary>
    public bool IsHosting(IRealtimeVoiceBinding binding) =>
        _session != null && ReferenceEquals(_activeBinding, binding);

    /// <summary>当前音量</summary>
    public double Level => _level;

    /// <summary>听到的文字</summary>
    public string HeardText => _heardText;

    /// <summary>状态变化</summary>
    public event Action? StateChanged;

    /// <summary>音量变化</summary>
    public event Action<double>? LevelChanged;

    /// <summary>字幕变化</summary>
    public event Action<string>? TranscriptChanged;

    /// <summary>首次降级的轻提示（简化 VAD / 整段识别 / 整句合成）</summary>
    public event Action<string>? Notice;

    /// <summary>能否启动实时</summary>
    public bool CanStart(out string? reason)
    {
        if (_gate.IsActive) { reason = Loc.Text(LangKey.RealtimeAlreadyActive); return false; }
        if (_dictation.State != EDictationState.Idle) { reason = Loc.Text(LangKey.RealtimeDictationBusy); return false; }
        if (AudioCppEngine.Shared.Settings.MaxLoadedModels < 2)
        {
            reason = Loc.Text(LangKey.RealtimeNeedTwoModels);
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>启动实时会话</summary>
    public async Task<RealtimeStartResult> StartAsync(IRealtimeVoiceBinding binding, CancellationToken cancellationToken)
    {
        await _gateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!CanStart(out string? reason)) return RealtimeStartResult.Fail(reason ?? Loc.Text(LangKey.RealtimeVoiceCannotStart));
            // 宿主上下文检查（群聊/角色身份/生成中）——由 binding 实现，避免服务反向依赖 VM
            if (!binding.CanStartVoice(out string? ctxReason))
                return RealtimeStartResult.Fail(ctxReason ?? Loc.Text(LangKey.RealtimeVoiceCannotStart));
            // 跨进程独占：另一共享同档案的实例已在实时，或本进程已有锁，都拒绝
            IDisposable? lease = ExclusiveFileLock.TryAcquire(Path.Combine(AppInstance.RunDirectory, "realtime-voice.lock"));
            if (lease == null)
                return RealtimeStartResult.Fail(Loc.Text(LangKey.RealtimeVoiceOtherInstance));
            _crossProcessLease = lease;

            // 进入前停掉正在播的朗读/试听
            _readAloud.Stop();

            RealtimeVoiceSession session = new(
                _capture, _player, _fullDuplex, _router, _vadFactory, _transcriberFactory, _synthesizerFactory,
                _settings, _speed, binding, _post, OnSessionState, OnSessionLevel, OnSessionTranscript,
                _semanticFactory);
            session.Notice += message => _post(() => Notice?.Invoke(message));
            // 管道挂了就结束会话：否则闸门占着、界面还显示在听，却已经什么都没在做
            session.Failed += () =>
            {
                Log.Warning("Realtime audio pipeline failed; stopping the session.");
                _ = StopAsync();
            };
            try
            {
                await session.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // 启动半途失败也要收掉已开的设备（全双工/APM/采集），不能只 Dispose 留着设备占着；
                // 停止、释放、文件锁各自容错，一步失败不能跳过后面的清理
                try { await session.StopAsync().ConfigureAwait(false); }
                catch (Exception stopError) { Log.Warning($"Realtime voice rollback stop failed: {stopError.Message}"); }
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception disposeError) { Log.Warning($"Realtime voice rollback dispose failed: {disposeError.Message}"); }
                ReleaseCrossProcessLease();
                Log.Warning($"Realtime voice start failed: {e.Message}");
                return RealtimeStartResult.Fail(Loc.Text(LangKey.RealtimeStartFailed, e.Message));
            }

            _session = session;
            _activeBinding = binding;
            _gate.Enter();
            return RealtimeStartResult.Ok;
        }
        finally
        {
            _gateLock.Release();
        }
    }

    /// <summary>停止实时会话（不取消仍在跑的 Agent 轮）</summary>
    public async Task StopAsync()
    {
        await _gateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RealtimeVoiceSession? session = _session;
            _session = null;
            _activeBinding = null;
            try
            {
                if (session != null)
                {
                    // 停止与释放各自容错：任一步抛异常都不能跳过闸门与文件锁释放
                    try { await session.StopAsync().ConfigureAwait(false); }
                    catch (Exception e) { Log.Warning($"Realtime voice session stop failed: {e.Message}"); }
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception e) { Log.Warning($"Realtime voice session dispose failed: {e.Message}"); }
                }
            }
            finally
            {
                ReleaseGateAndLease();
                _state = ERealtimeVoiceState.Idle;
                try { _post(() => StateChanged?.Invoke()); }
                catch (Exception e) { Log.Warning($"Realtime voice idle notification failed: {e.Message}"); }
            }
        }
        finally
        {
            _gateLock.Release();
        }
    }

    // 闸门与跨进程锁必须无条件释放，否则之后的 CanStart 会永久拒绝
    private void ReleaseGateAndLease()
    {
        try { _gate.Leave(); }
        catch (Exception e) { Log.Warning($"Realtime voice gate release failed: {e.Message}"); }
        ReleaseCrossProcessLease();
    }

    private void ReleaseCrossProcessLease()
    {
        try { _crossProcessLease?.Dispose(); }
        catch (Exception e) { Log.Warning($"Realtime voice lease release failed: {e.Message}"); }
        _crossProcessLease = null;
    }

    /// <summary>手动立刻提交</summary>
    public Task RequestCommit() => _session?.RequestCommitAsync() ?? Task.CompletedTask;

    /// <summary>手动打断</summary>
    public Task RequestInterrupt() => _session?.RequestInterruptAsync() ?? Task.CompletedTask;

    /// <summary>立刻发送当前话轮（忙态则打断并提交忙态语音）</summary>
    public Task RequestForceSend() => _session?.RequestForceSendAsync() ?? Task.CompletedTask;

    private void OnSessionState(ERealtimeVoiceState state)
    {
        _state = state;
        StateChanged?.Invoke();
    }

    private void OnSessionLevel(double level)
    {
        _level = level;
        LevelChanged?.Invoke(level);
    }

    private void OnSessionTranscript(string text)
    {
        _heardText = text;
        TranscriptChanged?.Invoke(text);
    }
}
