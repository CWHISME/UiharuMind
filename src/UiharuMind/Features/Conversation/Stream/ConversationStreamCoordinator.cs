/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 会话流在视图侧要的那几个窄依赖：窗口读哪份历史、此刻能不能裁、画出来长什么样。
///
/// <para>
/// 与 <see cref="IConversationReconcileHost"/> 的分工：那个给对账吃（判定用），这个给开窗与
/// 裁剪吃（取景用）。两者都只回答「现在是什么」，不反向持有视图模型
/// </para>
/// </summary>
public interface IConversationStreamHost
{
    /// <summary>当前会话本体；无会话为 null</summary>
    ChatSession? CurrentSession { get; }

    /// <summary>会话此刻没人在跑（对账的闸）</summary>
    bool IsSessionIdle { get; }

    /// <summary>会话正在加载（此时不许对账、不许续窗）</summary>
    bool IsSessionLoading { get; }

    /// <summary>本实例此刻是否显示在界面上</summary>
    bool IsDisplayed { get; }

    /// <summary>界面是否跟在底部：用户上滚在读旧消息时不裁，免得正看的内容被抽走</summary>
    bool IsStuckToBottom { get; }

    /// <summary>有一轮正往这个会话流内容（回到最新时末尾那次调用的结果可能还在路上）</summary>
    bool IsTurnRunning { get; }

    /// <summary>日志里报得出是哪个会话</summary>
    string? SessionId { get; }

    /// <summary>当前完整历史（现取现用：中途换会话也能跟上）</summary>
    IReadOnlyList<ChatMessage> History { get; }

    /// <summary>把一段历史装配成条目（定格口径）</summary>
    List<ConversationItemBase> BuildItems(IReadOnlyList<ChatMessage> history, int from, int to);

    /// <summary>把一段还在长的尾巴装配成条目（直播口径）</summary>
    List<ConversationItemBase> BuildLiveTailItems(IReadOnlyList<ChatMessage> history, int from, int to);

    /// <summary>把界面上的流式条目与历史配对；还有没配上的返回 false</summary>
    bool SettleStreamedItems(IReadOnlyList<ChatMessage> history);

    /// <summary>用量文案跟着新画出来的条目刷一次</summary>
    void RefreshTokenUsage();
}

/// <summary>
/// 「会话流」在视图侧的门面：开窗、裁剪、对账三件事都从这里进，视图模型只管<b>什么时候</b>调，
/// 不再自己持有两套状态机。
///
/// <para>
/// <b>入口</b>：<see cref="Replay"/> 切会话 · <see cref="LoadEarlier"/> / <see cref="FillFirstWindow"/>
/// 往前 · <see cref="LoadLater"/> / <see cref="ReturnToLatest"/> 往下 · <see cref="TrimToBudget"/> /
/// <see cref="ScheduleBackgroundTrim"/> 收口 · <see cref="AppendPersisted"/> 落盘追加 ·
/// <see cref="NoteRemoved"/> 删除修正 · <see cref="Reconcile"/> / <see cref="CatchUpTail"/> 对账 ·
/// <see cref="Reset"/> 换会话清场。实现不在本类，见 <see cref="ConversationHistoryPager"/> 与
/// <see cref="ConversationHistoryReconciler"/>
/// </para>
/// <para>
/// 线程口径与两个实现一致：除 <see cref="ScheduleBackgroundTrim"/> 之外<b>全都要在 UI 线程上调</b>
/// ——它们读写界面条目集合。
/// </para>
/// </summary>
public sealed class ConversationStreamCoordinator : ObservableObject, IConversationReconcileHost
{
    private readonly IConversationStreamHost _host;
    private readonly ConversationHistoryReconciler _reconciler;

    /// <param name="sink">条目集合的唯一写入口</param>
    /// <param name="renderer">把历史画成条目</param>
    /// <param name="host">视图侧那几个窄依赖</param>
    /// <param name="maxItems">运行期条目上限（按会话形态分档，见裁剪器）</param>
    public ConversationStreamCoordinator(ConversationItemSink sink, ConversationHistoryRenderer renderer,
        IConversationStreamHost host, int maxItems)
    {
        _host = host;
        Pager = new ConversationHistoryPager(sink, renderer, () => host.History,
            () => host.IsDisplayed, () => host.IsStuckToBottom, () => host.IsTurnRunning,
            maxItems, () => host.SessionId);
        // 三个状态位是窗口的投影，原名转发给绑定，不在这里另存一份
        Pager.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);
        Pager.ReturnedToLatest += () => ReturnedToLatest?.Invoke();
        _reconciler = new ConversationHistoryReconciler(sink, Pager.Window, this);
    }

    /// <summary>窗口本身：搜索跳转要按它判断命中在不在窗内，测试也要拿它做锚</summary>
    public ConversationHistoryPager Pager { get; }

    /// <summary>从旧消息那段回到了最新（视图据此贴回底部）</summary>
    public event Action? ReturnedToLatest;

    /// <summary>窗口之前还有没渲染的历史（顶部「加载更早」的可见性）</summary>
    public bool HasEarlierMessages => Pager.HasEarlierMessages;

    /// <summary>本会话是否已经续过至少一窗更早的消息</summary>
    public bool HasLoadedEarlier => Pager.HasLoadedEarlier;

    /// <summary>窗口脱离了历史末尾（「回到最新」的可见性、跟底暂停）</summary>
    public bool HasLaterMessages => Pager.HasLaterMessages;

    /// <summary>回放历史，只画最近的<b>首屏</b>，剩下的由补齐/续窗分两拍付</summary>
    /// <param name="messages">完整历史</param>
    /// <param name="liveTail">有一轮正跑着：末尾那次调用的结果可能还在路上</param>
    public void Replay(IReadOnlyList<ChatMessage> messages, bool liveTail) => Pager.Replay(messages, liveTail);

    /// <summary>向前扩展一窗历史；滚动位置的保持由调用方负责</summary>
    /// <returns>真的前插了条目返回 true</returns>
    public bool LoadEarlier() => Pager.LoadEarlier();

    /// <summary>把首屏补齐到整窗（不是用户往前翻，不点亮「已到会话开头」）</summary>
    /// <returns>真的补了条目返回 true</returns>
    public bool FillFirstWindow() => Pager.FillFirstWindow();

    /// <summary>脱离末尾时往后续一批；追加在下面，视口不用补偿</summary>
    /// <returns>真的追加了条目返回 true</returns>
    public bool LoadLater() => Pager.LoadLater();

    /// <summary>脱离末尾时回到最新；没脱离时什么都不做</summary>
    /// <returns>真的回去了返回 true</returns>
    public bool ReturnToLatest() => Pager.ReturnToLatest();

    /// <summary>运行期按预算收一次（在界面上按运行期上限，不在界面上按后台上限）</summary>
    public void TrimToBudget() => Pager.TrimToBudget();

    /// <summary>切走之后把条目压到后台上限；排到队尾做，不占切换的关键路径</summary>
    public void ScheduleBackgroundTrim() => Pager.ScheduleBackgroundTrim();

    /// <summary>历史末尾追加了消息（落盘、交回报告）；脱离末尾时会先回到最新</summary>
    /// <param name="history">当前历史</param>
    /// <param name="fromIndex">新增段的起始下标</param>
    /// <param name="ownTurn">自己那一轮正在跑</param>
    /// <param name="streaming">别处驱动的那一轮正往这里流内容</param>
    public void AppendPersisted(IReadOnlyList<ChatMessage> history, int fromIndex, bool ownTurn, bool streaming) =>
        Pager.AppendPersisted(history, fromIndex, ownTurn, streaming);

    /// <summary>历史里删掉了几条（删除、重试截断），在删除<b>之后</b>调</summary>
    /// <param name="removedIndices">被删消息删除之前的下标</param>
    public void NoteRemoved(IReadOnlyCollection<int> removedIndices) => Pager.NoteRemoved(removedIndices);

    /// <summary>换会话清场：窗口与两个状态位归零（条目由调用方清）</summary>
    public void Reset() => Pager.Reset();

    /// <summary>对账一次（只在没人跑、也没脱离末尾时动手）</summary>
    /// <param name="reason">触发来源，进日志</param>
    public void Reconcile(string reason) => _reconciler.Reconcile(reason);

    /// <summary>轮内兜底：把界面上还缺的尾部按<b>直播口径</b>补上</summary>
    /// <param name="reason">触发来源，进日志</param>
    /// <param name="history">调用方已经取好的历史快照；null 表示自己取</param>
    public void CatchUpTail(string reason, IReadOnlyList<ChatMessage>? history = null) =>
        _reconciler.CatchUpTail(reason, history);

    //================= IConversationReconcileHost =================
    // 只当中间人:判定要的东西都在外面,这里只把「重放」落到窗口上

    /// <inheritdoc />
    bool IConversationReconcileHost.IsSessionIdle => _host.IsSessionIdle;

    /// <inheritdoc />
    bool IConversationReconcileHost.IsSessionLoading => _host.IsSessionLoading;

    /// <inheritdoc />
    ChatSession? IConversationReconcileHost.CurrentSession => _host.CurrentSession;

    /// <inheritdoc />
    void IConversationReconcileHost.ReplayBounded(IReadOnlyList<ChatMessage> history) =>
        Pager.ReplayBounded(history);

    /// <inheritdoc />
    List<ConversationItemBase> IConversationReconcileHost.BuildItems(IReadOnlyList<ChatMessage> history,
        int from, int to) => _host.BuildItems(history, from, to);

    /// <inheritdoc />
    List<ConversationItemBase> IConversationReconcileHost.BuildLiveTailItems(IReadOnlyList<ChatMessage> history,
        int from, int to) => _host.BuildLiveTailItems(history, from, to);

    /// <inheritdoc />
    bool IConversationReconcileHost.SettleStreamedItems(IReadOnlyList<ChatMessage> history) =>
        _host.SettleStreamedItems(history);

    /// <inheritdoc />
    void IConversationReconcileHost.RefreshTokenUsage() => _host.RefreshTokenUsage();
}
