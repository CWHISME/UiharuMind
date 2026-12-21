using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 实时读回复：监听本轮新出现的助手文本气泡，用 <see cref="SpeechChunkCursor"/> 切句（不复制分句逻辑），
/// 一条气泡 IsDone 后收尾剩余文本再看下一条；本轮 IsGenerating 结束且所有气泡读完才结束。
/// 基线在<strong>构造时</strong>快照（调用方在提交前就取好读句枚举），提交之后出现的助手气泡才算本轮回复。
/// 读句在后台任务里跑（气泡正文在 UI 线程按节拍刷新）。
/// </summary>
internal sealed class VoiceReplySpeechReader
{
    private const int TurnStartGraceMs = 3000; // 提交是异步发起的：还没看到本轮开始前，别急着判定「没回复」
    private const int FirstChunkLength = 40; // 实时读句的首句上限比朗读（60）更短：第一句先出声更快（方案 12.2）

    private readonly ObservableCollection<ConversationItemBase> _items;
    private readonly Func<bool> _isGenerating;
    private readonly Action? _onFirstText; // 首个正文到达（ttft 埋点），只触发一次
    private readonly long _createdTick = Environment.TickCount64;
    private readonly HashSet<ConversationItemBase> _seen = new();
    private readonly Queue<TextConversationItem> _pending = new();
    private TaskCompletionSource _changed = NewTcs();
    private TextConversationItem? _current;
    private SpeechChunkCursor? _cursor;
    private volatile bool _turnObserved; // 已经见过本轮开始（生成中或新气泡）

    /// <summary></summary>
    public VoiceReplySpeechReader(ObservableCollection<ConversationItemBase> items, Func<bool> isGenerating,
        Action? onFirstText = null)
    {
        _items = items;
        _isGenerating = isGenerating;
        _onFirstText = onFirstText;
        // 构造即快照：读句枚举要在提交前取好，否则本轮回复气泡会被记成旧消息
        TakeBaseline();
    }

    /// <summary>逐个交出可念句段</summary>
    public async IAsyncEnumerable<string> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _items.CollectionChanged += OnItemsChanged;
        try
        {
            CatchUpBaseline();
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_current == null) Advance();

                if (_current != null && _cursor != null)
                {
                    IReadOnlyList<string> chunks = _cursor.Read(_current.Message, _current.IsDone);
                    foreach (string chunk in chunks) yield return chunk;
                    if (chunks.Count > 0) continue;
                    if (_current.IsDone)
                    {
                        DetachCurrent(); // 收尾后直接重判，不靠 idleTurns 计数
                        continue;
                    }
                    // 气泡还没写完：等正文变化
                    await WaitSignalOrPollAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // 没有当前气泡：本轮结束 = 不在生成 且 无待处理气泡。
                // IsGenerating 是计算属性、不发 PropertyChanged，气泡 IsDone 后不会再有信号，
                // 靠 WaitSignalOrPoll 的轮询兜底才能醒来收尾（否则卡在 Speaking 永不回 Idle）。
                bool generating = _isGenerating();
                if (generating) _turnObserved = true;
                if (!generating && _pending.Count == 0 && (_turnObserved || TurnStartGraceElapsed()))
                    yield break;
                await WaitSignalOrPollAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _items.CollectionChanged -= OnItemsChanged;
            DetachCurrent();
        }
    }

    private void TakeBaseline()
    {
        foreach (ConversationItemBase item in _items) _seen.Add(item);
    }

    // 构造（已快照基线）到开始读之间新增的气泡：本轮回复可能已经来了，这里补收
    private void CatchUpBaseline()
    {
        foreach (ConversationItemBase item in _items)
        {
            if (!_seen.Add(item)) continue;
            _turnObserved = true;
            if (item is TextConversationItem text) _pending.Enqueue(text);
        }
    }

    private bool TurnStartGraceElapsed() => Environment.TickCount64 - _createdTick >= TurnStartGraceMs;

    // 从队列取下一条助手气泡（本轮新建的）
    private bool Advance()
    {
        while (_pending.Count > 0)
        {
            TextConversationItem item = _pending.Dequeue();
            if (item.IsUser || item.IsNarration) continue;
            _current = item;
            _cursor = new SpeechChunkCursor(FirstChunkLength);
            item.PropertyChanged += OnItemChanged;
            // 气泡入队时已带正文（回放/快生成）：同样算首 token
            if (!_firstTextNoted && item.Message.Length > 0)
            {
                _firstTextNoted = true;
                _onFirstText?.Invoke();
            }
            return true;
        }
        return false;
    }

    private void DetachCurrent()
    {
        if (_current != null) _current.PropertyChanged -= OnItemChanged;
        _current = null;
        _cursor = null;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems == null) return;
        foreach (object item in e.NewItems)
        {
            if (item is not ConversationItemBase baseItem || !_seen.Add(baseItem)) continue;
            _turnObserved = true;
            if (baseItem is TextConversationItem text) _pending.Enqueue(text);
        }
        Signal();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Message 首次出现正文 = LLM 首 token 到达（ttft 埋点），比切出完整句更早
        if (e.PropertyName == nameof(TextConversationItem.Message) && !_firstTextNoted &&
            sender is TextConversationItem { Message.Length: > 0 })
        {
            _firstTextNoted = true;
            _onFirstText?.Invoke();
        }
        if (e.PropertyName is nameof(TextConversationItem.Message) or nameof(ConversationItemBase.IsDone))
            Signal();
    }

    private bool _firstTextNoted;

    private void Signal() => _changed.TrySetResult();

    /// <summary>
    /// 等气泡/集合变化；同时用短轮询兜底。<see cref="_isGenerating"/> 是计算属性，
    /// 生成结束时不发任何集合/属性事件，没有轮询就会永久挂起。
    /// </summary>
    private async Task WaitSignalOrPollAsync(CancellationToken cancellationToken)
    {
        Task changed = _changed.Task;
        _changed = NewTcs();
        Task poll = Task.Delay(100, cancellationToken);
        await Task.WhenAny(changed, poll).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static TaskCompletionSource NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
