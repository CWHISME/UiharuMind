using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>
/// 输入框旁的麦克风按钮：组合听写（短按）与实时语音（长按），不继承听写视图数据以免混状态。
/// 实时中短按=退出；长按=确认后进入实时。
/// </summary>
public partial class ComposerMicViewData : ObservableObject, IDisposable
{
    private readonly ComposerDictationViewData _dictation;
    private readonly IRealtimeVoiceService _realtime;
    private readonly IMessageService _messages;
    private readonly Func<IRealtimeVoiceBinding?> _bindingFactory;
    private readonly Func<RealtimeStartResult, Task> _showFailure;
    private readonly RealtimeVoiceSettingConfig _settings;

    /// <summary></summary>
    public ComposerMicViewData(ComposerDictationViewData dictation, IRealtimeVoiceService realtime,
        IMessageService messages, Func<IRealtimeVoiceBinding?> bindingFactory,
        Func<RealtimeStartResult, Task> showFailure, RealtimeVoiceSettingConfig? settings = null)
    {
        _dictation = dictation;
        _realtime = realtime;
        _messages = messages;
        _bindingFactory = bindingFactory;
        _showFailure = showFailure;
        _settings = settings ?? RealtimeVoiceSettingConfig.Current;
        _realtime.StateChanged += OnRealtimeChanged;
        _realtime.LevelChanged += OnLevelChanged;
        // 听写那几个属性是代理过去的，必须转发它的通知，否则短按听写启动了、按钮却不变色/不出标志
        _dictation.PropertyChanged += OnDictationChanged;
    }

    private void OnDictationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 组合层只代理了这四个；Tooltip 用组合层自己的（实时/听写提示各一套）
        if (e.PropertyName is nameof(ComposerDictationViewData.IsRecording)
            or nameof(ComposerDictationViewData.IsTranscribing)
            or nameof(ComposerDictationViewData.IsIdle)
            or nameof(ComposerDictationViewData.Level))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    /// <summary>听写空闲且实时未占用</summary>
    public bool IsIdle => _dictation.IsIdle && !_realtime.IsActive;

    /// <summary>听写录音中</summary>
    public bool IsRecording => _dictation.IsRecording;

    /// <summary>听写识别中</summary>
    public bool IsTranscribing => _dictation.IsTranscribing;

    /// <summary>实时语音进行中</summary>
    public bool IsRealtime => _realtime.IsActive;

    /// <summary>实时状态文案</summary>
    public string RealtimeStateText => _realtime.State switch
    {
        ERealtimeVoiceState.Idle => Loc.Text(LangKey.RealtimeStateIdle),
        ERealtimeVoiceState.Listening => Loc.Text(LangKey.RealtimeStateListening),
        ERealtimeVoiceState.Transcribing => Loc.Text(LangKey.RealtimeStateTranscribing),
        ERealtimeVoiceState.Thinking => Loc.Text(LangKey.RealtimeStateThinking),
        ERealtimeVoiceState.Speaking => Loc.Text(LangKey.RealtimeStateSpeaking),
        ERealtimeVoiceState.Interrupted => Loc.Text(LangKey.RealtimeStateInterrupted),
        _ => ""
    };

    /// <summary>音量（实时用实时音量，听写用听写音量）</summary>
    public double Level => _realtime.IsActive ? _realtime.Level : _dictation.Level;

    /// <summary>悬停提示</summary>
    public string Tooltip => _realtime.IsActive
        ? Loc.Text(LangKey.RealtimeMicActiveTip)
        : Loc.Text(LangKey.RealtimeMicTip);

    /// <summary>短按：实时中立刻发送当前话轮（长按才是结束），否则听写切换</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Toggle()
    {
        if (_realtime.IsActive)
        {
            await _realtime.RequestForceSend();
            return;
        }
        // ToggleCommand 内部已按 录音→停止 / 空闲→开始 分派
        if (_dictation.IsIdle || _dictation.IsRecording) await _dictation.ToggleCommand.ExecuteAsync(null);
    }

    /// <summary>长按：确认后进入实时语音</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Hold()
    {
        if (_realtime.IsActive)
        {
            await _realtime.StopAsync();
            return;
        }
        if (!_realtime.CanStart(out string? reason))
        {
            await _showFailure(RealtimeStartResult.Fail(reason ?? Loc.Text(LangKey.RealtimeStartFailed, "")));
            return;
        }
        // 宿主上下文检查（群聊/角色身份/生成中）前移到确认框之前：这些情况直接提示，不弹确认
        IRealtimeVoiceBinding? binding = _bindingFactory();
        if (binding == null) return;
        if (!binding.CanStartVoice(out string? ctxReason))
        {
            await _showFailure(RealtimeStartResult.Fail(ctxReason ?? Loc.Text(LangKey.RealtimeVoiceCannotStart)));
            return;
        }
        if (_settings.ConfirmOnStart)
        {
            // 回声消除默认开：AEC 生效时外放也能语音打断，确认文案不再提耳机；只有关掉 AEC 才沿用带耳机的那套
            string confirmText = _settings.BargeInMode == ERealtimeBargeInMode.VoiceWithHeadphones && !_settings.AecEnabled
                ? Loc.Text(LangKey.RealtimeConfirmTextBargeIn)
                : Loc.Text(LangKey.RealtimeConfirmText);
            bool ok = await _messages.ConfirmAsync(confirmText, Loc.Text(LangKey.RealtimeConfirmTitle));
            if (!ok) return;
        }

        RealtimeStartResult result = await _realtime.StartAsync(binding, default);
        if (!result.Success) await _showFailure(result);
    }

    private void OnRealtimeChanged()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsRealtime));
        OnPropertyChanged(nameof(RealtimeStateText));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(Level));
    }

    private void OnLevelChanged(double level) => OnPropertyChanged(nameof(Level));

    /// <summary>释放</summary>
    public void Dispose()
    {
        _realtime.StateChanged -= OnRealtimeChanged;
        _realtime.LevelChanged -= OnLevelChanged;
        _dictation.PropertyChanged -= OnDictationChanged;
        _dictation.Dispose();
    }
}
