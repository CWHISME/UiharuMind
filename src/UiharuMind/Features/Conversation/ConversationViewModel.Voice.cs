using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 实时语音与会话视图模型之间的窄口实现：提交走 SendAsMessageAsync、打断走 CancelRunningTurn、
/// 读回复用 VoiceReplySpeechReader 监听本轮新气泡切句。
/// 实时是后台服务：切去别的会话不停，对话照旧提交回承载它的那份会话；只在本实例被弃用（关窗、退出、会话被删）或手动停止时才退出。
/// </summary>
public sealed partial class ConversationViewModel
{
    private IRealtimeVoiceService? _realtimeVoice;
    private IRealtimeVoiceBinding? _voiceBinding; // 交给实时服务的那份（判「我是不是宿主」）

    /// <summary>注入实时语音服务（默认 null 时功能不可用，无头测试不挂容器）。
    /// 状态条数据在全局面板那一份，这里只留服务引用供提交/打断/退出用；
    /// 并订阅状态变化刷新输入框禁用态</summary>
    public void AttachRealtimeVoice(IRealtimeVoiceService service)
    {
        if (_realtimeVoice == service) return;
        if (_realtimeVoice != null) _realtimeVoice.StateChanged -= OnRealtimeStateChanged;
        _realtimeVoice = service;
        _realtimeVoice.StateChanged += OnRealtimeStateChanged;
    }

    private void OnRealtimeStateChanged() => OnPropertyChanged(nameof(IsRealtimeVoiceActive));

    /// <summary>实时语音服务是否已挂接且正在跑着本会话的实时</summary>
    public bool IsRealtimeVoiceActive => _realtimeVoice?.IsActive == true && IsRealtimeHost;

    // 实时是本会话起的才算（别的会话/浮窗起的实时不该把自己的输入框禁用）
    private bool IsRealtimeHost =>
        _voiceBinding is { } binding && _realtimeVoice?.IsHosting(binding) == true;

    /// <summary>
    /// 本实例要被弃用了（关窗/退出/会话被删）：实时若正由本会话承载就退出。只停听与念，不取消仍在跑的 Agent 轮
    /// （轮次自己会在取消分支里正常落盘，见方案 6.1 #16 与 11.4）。切去别的会话不调这里，实时留在后台
    /// </summary>
    private void StopRealtimeIfHosting()
    {
        if (!IsRealtimeHost) return;
        _ = _realtimeVoice!.StopAsync();
    }

    /// <summary>能否启动实时语音</summary>
    public bool CanStartRealtimeVoice(out string? reason)
    {
        if (_realtimeVoice != null) return _realtimeVoice.CanStart(out reason);
        reason = UiharuMind.Shared.Services.Loc.Text(UiharuMind.Generated.LangKey.RealtimeVoiceUnavailable);
        return false;
    }

    /// <summary>创建实时会话绑定（每次进入实时新建一个）</summary>
    public IRealtimeVoiceBinding CreateRealtimeBinding() => _voiceBinding = new VoiceTurnBinding(this);

    /// <summary>提交一条语音轮（走现有发送路径，乐观气泡/落盘全沿用）</summary>
    private Task SendVoiceTurnAsync(string text, CancellationToken cancellationToken) =>
        SendAsMessageAsync(text);

    /// <summary>打断当前 Agent 轮（复用停止按钮的取消核）</summary>
    private Task InterruptVoiceTurnAsync()
    {
        CancelRunningTurn();
        return Task.CompletedTask;
    }

    /// <summary>是否有待处理的审批卡</summary>
    private bool VoiceApprovalPending =>
        Items.Any(x => x is ApprovalRequestItem && !x.IsDone);

    private sealed class VoiceTurnBinding(ConversationViewModel owner) : IRealtimeVoiceBinding
    {
        public event Action? FirstTokenArrived;

        private bool _firstTokenFired;
        private FirstTokenProbe? _probe;

        /// <summary>首 token 只认第一次；探针与 reader 都走这里，避免重复计时</summary>
        private void FireFirstToken()
        {
            if (_firstTokenFired) return;
            _firstTokenFired = true;
            FirstTokenArrived?.Invoke();
        }

        public bool IsApprovalPending => owner.VoiceApprovalPending;

        public SpeechStyle? ReplyStyle => owner._speechStyles?.For(owner._currentCharacter?.CharacterId);

        // 群壳/群成员/化身、以角色身份发送、正在生成/压缩时都不允许进入实时
        public bool CanStartVoice(out string? reason)
        {
            reason = null;
            if (owner.IsGroupSession || owner.IsGroupMemberSession)
                reason = UiharuMind.Shared.Services.Loc.Text(UiharuMind.Generated.LangKey.RealtimeVoiceUnsupportedGroup);
            else if (owner.SenderMode == SendMode.Assistant)
                reason = UiharuMind.Shared.Services.Loc.Text(UiharuMind.Generated.LangKey.RealtimeVoiceUnsupportedSender);
            else if (owner.IsGenerating || owner.IsCompacting)
                reason = UiharuMind.Shared.Services.Loc.Text(UiharuMind.Generated.LangKey.RealtimeVoiceBusy);
            return reason == null;
        }

        public Task SubmitAsync(string text, CancellationToken cancellationToken)
        {
            // 只发起、不等整轮（LLM 流 + 工具 + 审批可能要跑很久，等它就是堵住调用方的流水）。
            // Items 是 UI 集合，探针与发送必须落在 UI 线程
            if (Dispatcher.UIThread.CheckAccess()) StartSubmit(text, cancellationToken);
            else Dispatcher.UIThread.Post(() => StartSubmit(text, cancellationToken));
            return Task.CompletedTask;
        }

        // 首 token 可能在 reader 启动前就到，所以探针在提交这一刻就挂上，覆盖 reader 启动前的窗口
        private void StartSubmit(string text, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return;
            _firstTokenFired = false;
            _probe?.Dispose();
            _probe = new FirstTokenProbe(owner.Items, FireFirstToken);
            _ = SendTurnAsync(text, cancellationToken);
        }

        private async Task SendTurnAsync(string text, CancellationToken cancellationToken)
        {
            try
            {
                await owner.SendVoiceTurnAsync(text, cancellationToken);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Log.Warning($"Realtime voice submit failed: {e.Message}");
            }
        }

        public Task InterruptTurnAsync()
        {
            _probe?.Dispose(); // 本轮没等到首 token 就被打断，撤掉探针
            _probe = null;
            return owner.InterruptVoiceTurnAsync();
        }

        // 基线在这一刻同步快照：必须在发起提交之前调用，之后出现的助手气泡才算本轮回复
        public IAsyncEnumerable<string> ReadSpokenChunksAsync(CancellationToken cancellationToken) =>
            new VoiceReplySpeechReader(owner.Items, () => owner.IsGenerating, FireFirstToken)
                .ReadAsync(cancellationToken);
    }

    /// <summary>
    /// 首 token 探针：提交那一刻就挂上，监听本轮新气泡的正文首次出现。
    /// 不依赖 VoiceReplySpeechReader 的启动时机——后者在 SubmitAsync 返回后才跑，
    /// 极快生成的首 token 会落在它 TakeBaseline 之前而漏记 ttft。
    /// </summary>
    private sealed class FirstTokenProbe : IDisposable
    {
        private readonly ObservableCollection<ConversationItemBase> _items;
        private readonly Action _onFirst;
        private readonly HashSet<ConversationItemBase> _seen = new();
        private readonly List<TextConversationItem> _watched = [];
        private bool _done;

        public FirstTokenProbe(ObservableCollection<ConversationItemBase> items, Action onFirst)
        {
            _items = items;
            _onFirst = onFirst;
            foreach (ConversationItemBase item in items) _seen.Add(item); // 提交前已有的不算本轮
            _items.CollectionChanged += OnItemsChanged;
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems == null) return;
            foreach (object item in e.NewItems)
            {
                if (item is not TextConversationItem text || !_seen.Add(text)) continue;
                if (text.IsUser || text.IsNarration) continue;
                _watched.Add(text);
                text.PropertyChanged += OnItemChanged;
                if (text.Message.Length > 0) Fire(); // 入队时已带正文
            }
        }

        private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TextConversationItem.Message) && sender is TextConversationItem { Message.Length: > 0 })
                Fire();
        }

        private void Fire()
        {
            if (_done) return;
            _done = true;
            _onFirst();
            Dispose(); // 触发后不再需要监听
        }

        public void Dispose()
        {
            _items.CollectionChanged -= OnItemsChanged;
            foreach (TextConversationItem item in _watched) item.PropertyChanged -= OnItemChanged;
            _watched.Clear();
        }
    }
}
