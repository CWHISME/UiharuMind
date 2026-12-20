using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Session;

/// <summary>
/// 给会话里的文本气泡接上朗读，并把朗读服务的状态映回正在念的那一条；按说话的角色取声音。
/// 开了「新回复自动朗读」的角色，回复边生成边念（攒够一句就念），别处来的新落盘回复排队念
/// （连着几条按顺序，被停就不再往下念）；智能体用 Speak 工具开口也排进同一队。
/// 朗读不改历史，所以不和编辑 / 删除那组动作放在一起；条目进集合即接，不等一轮结束
/// </summary>
public sealed class ConversationReadAloud : IDisposable
{
    private const int MaxLive = 16;

    private readonly ObservableCollection<ConversationItemBase> _items;
    private readonly IReadAloudService _service;
    private readonly CharacterSpeechStyles? _styles;
    private readonly Func<bool>? _readsLive;
    private readonly Func<bool>? _suppressed; //实时语音占用时抑制自动朗读
    private readonly List<LiveSpeechSource> _live = []; //边生成边念的气泡，落盘时据此认出已经念过的
    private readonly Queue<PendingSpeech> _pending = new(); //等着念的（自动朗读、智能体开口）
    private ConversationItemBase? _active; //上次标成在念的那一条
    private TaskCompletionSource? _idle; //等别处的朗读念完
    private object? _autoOwner; //正在自动念的那一条
    private bool _isDraining;

    /// <param name="items">界面条目集合（与视图模型共用）</param>
    /// <param name="service">朗读服务</param>
    /// <param name="styles">角色的声音与自动朗读开关（念时现取，改了角色声音旧消息也跟着变）；null 一律用默认、不自动念</param>
    /// <param name="readsLive">此刻能不能边生成边念（会话正显示着、不是群壳）；null 不边生成边念，只念落盘的</param>
    /// <param name="suppressed">实时语音占用时抑制自动朗读；null 不抑制</param>
    public ConversationReadAloud(ObservableCollection<ConversationItemBase> items, IReadAloudService service,
        CharacterSpeechStyles? styles = null, Func<bool>? readsLive = null, Func<bool>? suppressed = null)
    {
        _items = items;
        _service = service;
        _styles = styles;
        _readsLive = readsLive;
        _suppressed = suppressed;
        foreach (ConversationItemBase item in items) Attach(item);
        items.CollectionChanged += OnItemsChanged;
        service.StateChanged += OnStateChanged;
        OnStateChanged();
    }

    public void Dispose()
    {
        _items.CollectionChanged -= OnItemsChanged;
        _service.StateChanged -= OnStateChanged;
        DropPending();
        foreach (LiveSpeechSource live in _live) live.Dispose();
        _live.Clear();
    }

    /// <summary>
    /// 历史里新落了消息：说话的角色开了自动朗读的回复排队念，边生成边念过的跳过。只认助手正文——旁白、后续报告、工具、化身代发都不念
    /// </summary>
    /// <param name="messages">新落盘的消息</param>
    /// <param name="sessionCharacterId">会话的角色（群壳里按每条的发言人）</param>
    public void ReadNew(IEnumerable<ChatMessage> messages, string? sessionCharacterId)
    {
        if (_styles == null || _suppressed?.Invoke() == true) return;
        foreach (ChatMessage message in messages)
        {
            if (message.Role != ChatRole.Assistant || string.IsNullOrWhiteSpace(message.Text) ||
                ConversationMessageOrigin.KindOf(message) != EHistoryItemKind.StreamContents ||
                ChatMessageAnnotations.GroupAvatarPostOf(message) != null) continue;
            string? speaker = ChatMessageAnnotations.GroupSpeakerOf(message) ?? sessionCharacterId;
            if (!_styles.ReadsAloud(speaker) || MatchLive(message.Text)) continue;
            // 有气泡就让气泡显示「在念」；还没配上就拿消息本身当来源
            object owner = _items.OfType<TextConversationItem>().LastOrDefault(x => ReferenceEquals(x.SourceMessage, message))
                           ?? (object)message;
            _pending.Enqueue(new PendingSpeech(owner, message.Text, _styles.For(speaker)));
        }

        if (_pending.Count > 0 && !_isDraining) _ = DrainAsync();
    }

    /// <summary>
    /// 智能体开口：用这个角色的声音、请求里给的语气（没给用角色卡上的），排在自动朗读后面念
    /// </summary>
    /// <param name="request">念什么、什么语气</param>
    /// <param name="characterId">说话的角色</param>
    /// <returns>念到了结尾为 true；被停、失败为 false</returns>
    public Task<bool> SpeakAsync(SpeechRequest request, string? characterId)
    {
        SpeechStyle? style = _styles?.For(characterId);
        if (request.Instruction != null) style = (style ?? new SpeechStyle()) with { Instruction = request.Instruction };
        PendingSpeech speech = new(request, request.Text, style, new TaskCompletionSource<bool>());
        _pending.Enqueue(speech);
        if (!_isDraining) _ = DrainAsync();
        return speech.Done!.Task;
    }

    /// <summary>
    /// 不再自动念：丢掉排着的，正在自动念的也停（手点的不动）
    /// </summary>
    public void StopAuto()
    {
        DropPending();
        if (_autoOwner != null && ReferenceEquals(_service.Owner, _autoOwner)) _service.Stop();
    }

    // 别处在念（手点的、试听）就等它念完；自动念的被停了，后面排着的也不念
    private async Task DrainAsync()
    {
        _isDraining = true;
        try
        {
            while (_pending.TryDequeue(out PendingSpeech? next))
            {
                if (_service.State != EReadAloudState.Idle)
                {
                    _idle = new TaskCompletionSource();
                    await _idle.Task;
                }

                _autoOwner = next.Owner;
                bool finished = next.Live != null
                    ? await _service.ToggleAsync(next.Owner, next.Live.ReadAsync(), next.Style)
                    : await _service.ToggleAsync(next.Owner, next.Text, next.Style);
                _autoOwner = null;
                next.Done?.TrySetResult(finished);
                if (!finished) DropPending();
            }
        }
        finally
        {
            _isDraining = false;
        }
    }

    private void DropPending()
    {
        while (_pending.TryDequeue(out PendingSpeech? dropped)) dropped.Done?.TrySetResult(false);
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (ConversationItemBase item in e.NewItems?.OfType<ConversationItemBase>() ?? [])
        {
            Attach(item);
            if (ReferenceEquals(item, _service.Owner)) item.ReadAloudState = _service.State;
            if (item is TextConversationItem text) ReadLive(text);
        }

        // 摘掉的气泡（流完整条是空白的）、清空的会话：还在等字的别再等
        if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset
            or NotifyCollectionChangedAction.Replace)
            foreach (LiveSpeechSource live in _live.Where(x => !_items.Contains(x.Item)).ToList())
            {
                live.Dispose();
                _live.Remove(live);
            }
    }

    // 还没写完就进了集合的助手气泡就是正在流的（回放的都是收好尾才进来）
    private void ReadLive(TextConversationItem item)
    {
        if (_styles == null || _suppressed?.Invoke() == true || _readsLive?.Invoke() != true || item.IsDone ||
            item.IsUser || item.IsNarration || !_styles.ReadsAloud(item.CharacterId)) return;
        LiveSpeechSource live = new(item);
        _live.Add(live);
        if (_live.Count > MaxLive) _live.RemoveAt(0); //落盘没来的（中途失败）不一直留着
        _pending.Enqueue(new PendingSpeech(item, "", _styles.For(item.CharacterId), Live: live));
        if (!_isDraining) _ = DrainAsync();
    }

    // 落盘的这条是不是边生成边念过：它的正文包含念过的气泡（一条消息里思考与正文交替时会拆成几个气泡）。
    // 认出来的就不再记着（可能还在念，不停它）
    private bool MatchLive(string text)
    {
        if (_live.Count == 0) return false;
        string clean = SpeechText.Clean(text);
        List<LiveSpeechSource> spoken = _live.Where(x =>
        {
            x.Item.Flush(); //正文是节流刷新的，比对前先把缓冲冲上来
            string said = SpeechText.Clean(x.Item.Message);
            return said.Length > 0 && clean.Contains(said, StringComparison.Ordinal);
        }).ToList();
        foreach (LiveSpeechSource live in spoken) _live.Remove(live);
        return spoken.Count > 0;
    }

    private void Attach(ConversationItemBase item)
    {
        if (item is TextConversationItem)
            item.ReadAloudCallback = x => _service.ToggleAsync(x, x.Message, _styles?.For(x.CharacterId));
        else if (item is ToolCallItem)
            item.ReadAloudCallback = x => x is ToolCallItem { ResultAudioPath: { } path }
                ? _service.PlayFileAsync(x, path)
                : Task.CompletedTask;
    }

    private void OnStateChanged()
    {
        if (_active != null && !ReferenceEquals(_active, _service.Owner)) _active.ReadAloudState = EReadAloudState.Idle;
        _active = _service.Owner as ConversationItemBase;
        if (_active != null && _items.Contains(_active)) _active.ReadAloudState = _service.State;
        else _active = null;
        if (_service.State == EReadAloudState.Idle) _idle?.TrySetResult();
    }
}

/// <summary>
/// 排着等念的一段：来源（气泡或请求本身，用来认「在念」）、文字、声音；智能体开口的带个完成信号；
/// 边生成边念的不给文字，给正在流的气泡
/// </summary>
internal sealed record PendingSpeech(object Owner, string Text, SpeechStyle? Style,
    TaskCompletionSource<bool>? Done = null, LiveSpeechSource? Live = null);
