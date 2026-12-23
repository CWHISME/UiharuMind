using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Audio;

/// <summary>实时语音状态条的绑定数据：状态文案、音量、字幕、提交/打断/结束按钮</summary>
public partial class RealtimeVoiceViewData : ObservableObject, IDisposable
{
    private readonly IRealtimeVoiceService _service;
    private readonly Func<bool>? _approvalProvider;
    private bool _wasActive;

    /// <summary></summary>
    public RealtimeVoiceViewData(IRealtimeVoiceService service, Func<bool>? approvalProvider = null)
    {
        _service = service;
        _approvalProvider = approvalProvider;
        _wasActive = service.IsActive;
        _service.StateChanged += OnChanged;
        _service.LevelChanged += OnLevel;
        _service.TranscriptChanged += OnTranscript;
        _service.Notice += OnNotice;
        UpdateState();
    }

    /// <summary>该显示 / 该收起变了（界面线程上触发），供全局面板跟随服务显隐</summary>
    public event Action? ActiveChanged;

    /// <summary>会话是否在运行</summary>
    public bool IsActive => _service.IsActive;

    /// <summary>状态文案</summary>
    public string StateText { get; private set; } = "";

    /// <summary>音量（0..1）</summary>
    public double Level { get; private set; }

    /// <summary>听到的文字/提示</summary>
    public string HeardText => _service.HeardText;

    /// <summary>字幕区是否已有听到的文字（有则显示字幕，否则显示操作提示）</summary>
    public bool HasHeardText => HeardText.Length > 0;

    /// <summary>首次降级提示（简化 VAD / 整段识别 / 整句合成），只在状态条小字显示</summary>
    public string NoticeText { get; private set; } = "";

    /// <summary>是否有降级提示</summary>
    public bool HasNotice => NoticeText.Length > 0;

    /// <summary>能否立刻发送（Listening 直接提交；Thinking/Speaking 打断并提交忙态语音）</summary>
    public bool CanCommit => _service.State is ERealtimeVoiceState.Listening or ERealtimeVoiceState.Thinking
        or ERealtimeVoiceState.Speaking;

    /// <summary>能否打断（Thinking/Speaking）</summary>
    public bool CanInterrupt => _service.State is ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking;

    /// <summary>是否有可选操作（立刻发送/打断）；都没有时整行收起，避免空占位</summary>
    public bool HasAction => CanCommit || CanInterrupt;

    /// <summary>立刻发送（忙态则先打断并提交忙态语音）</summary>
    [RelayCommand(CanExecute = nameof(CanCommit))]
    private async Task Commit() => await _service.RequestForceSend();

    /// <summary>打断</summary>
    [RelayCommand(CanExecute = nameof(CanInterrupt))]
    private async Task Interrupt() => await _service.RequestInterrupt();

    /// <summary>结束实时</summary>
    [RelayCommand]
    private async Task Stop() => await _service.StopAsync();

    private void OnChanged()
    {
        UpdateState();
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanInterrupt));
        OnPropertyChanged(nameof(HasAction));
        CommitCommand.NotifyCanExecuteChanged();
        InterruptCommand.NotifyCanExecuteChanged();
        if (IsActive == _wasActive) return;
        _wasActive = IsActive;
        if (!IsActive) ClearNotice(); // 上一轮会话的降级提示不能带到下一轮（例如装好 VAD 后仍显示「简化语音检测」）
        ActiveChanged?.Invoke();
    }

    private void ClearNotice()
    {
        if (NoticeText.Length == 0) return;
        NoticeText = "";
        OnPropertyChanged(nameof(NoticeText));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void UpdateState()
    {
        // 审批待决优先于其它状态（方案 11.3：切为"等待你确认操作"）
        if (_approvalProvider?.Invoke() == true)
        {
            StateText = Loc.Text(LangKey.RealtimeVoiceApprovalPending);
            OnPropertyChanged(nameof(StateText));
            return;
        }
        StateText = _service.State switch
        {
            ERealtimeVoiceState.Idle => Loc.Text(LangKey.RealtimeStateIdle),
            ERealtimeVoiceState.Listening => Loc.Text(LangKey.RealtimeStateListening),
            ERealtimeVoiceState.Transcribing => Loc.Text(LangKey.RealtimeStateTranscribing),
            ERealtimeVoiceState.Thinking => Loc.Text(LangKey.RealtimeStateThinking),
            ERealtimeVoiceState.Speaking => Loc.Text(LangKey.RealtimeStateSpeaking),
            ERealtimeVoiceState.Interrupted => Loc.Text(LangKey.RealtimeStateInterrupted),
            _ => ""
        };
        OnPropertyChanged(nameof(StateText));
    }

    private void OnLevel(double level)
    {
        Level = level;
        OnPropertyChanged(nameof(Level));
    }

    private void OnTranscript(string text)
    {
        OnPropertyChanged(nameof(HeardText));
        OnPropertyChanged(nameof(HasHeardText));
    }

    private void OnNotice(string text)
    {
        NoticeText = text;
        OnPropertyChanged(nameof(NoticeText));
        OnPropertyChanged(nameof(HasNotice));
    }

    /// <summary>释放</summary>
    public void Dispose()
    {
        _service.StateChanged -= OnChanged;
        _service.LevelChanged -= OnLevel;
        _service.TranscriptChanged -= OnTranscript;
        _service.Notice -= OnNotice;
    }
}
