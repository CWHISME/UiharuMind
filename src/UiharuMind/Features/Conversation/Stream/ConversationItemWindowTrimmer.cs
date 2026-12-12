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
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 运行期渲染窗口裁剪：把长会话在<b>直播过程中</b>涨上来的条目按上限裁回去。
/// <see cref="HistoryWindow"/> 只管加载时开窗，此后 <c>Items</c> 一路只增不减；本类补上另一半——
/// 裁掉最早一段、把窗口起点挪到对应历史下标，那一段由「加载更早」按同一套语义取回。
///
/// <para>
/// 三条口径：<b>①只在没有视口会被抽走时裁</b>（上滚在读旧消息时不裁；不在界面上的实例没有视口，
/// 照裁）；<b>②边界优先对齐用户消息</b>，一轮长过硬顶时退到消息起点（整轮不裁等于上限形同虚设，
/// 见 ADR 0037）；<b>③锚点在历史里找不到就不裁</b>——裁错起点比不裁坏得多。
/// </para>
/// <para>
/// <b>入口</b>：<see cref="TrimIfNeeded"/> 运行期上限 · <see cref="TrimToBackgroundBudget"/> 切走之后。
/// 与 <see cref="ConversationItemActions"/> 同层：只吃 <c>Items</c> 加几个窄依赖，由视图模型组合，彼此不认识。
/// </para>
/// </summary>
public sealed class ConversationItemWindowTrimmer
{
    /// <summary>运行期条目上限：普通对话档。探针曲线：≈4–5ms/条、≈0.5MB/条，40 条≈260ms/62MB</summary>
    public const int ChatMaxItems = 40;

    /// <summary>运行期条目上限：智能体档。一轮几十次工具调用就几百个条目，40 会在正常长轮次上整轮不裁；160 条≈414ms/104MB</summary>
    public const int AgentMaxItems = 160;

    /// <summary>
    /// 切走之后的条目上限：切回缓存实例不走回放，留多少直接等于重新实体化的卡顿（布局占大头），
    /// 所以取首屏量级——不足一屏由视图贴底后按窗补（<c>ScheduleViewportTopUp</c>），
    /// 少了那条兜底列表会滚不动。单位是<b>条目</b>不是消息，别去对齐 <see cref="HistoryWindow"/> 的消息数。
    /// </summary>
    public const int DefaultBackgroundMaxItems = 10;

    /// <summary>
    /// 用户锚点保下来的条目超过上限这么多倍时，改按消息起点切（硬顶）。
    /// 2 倍在 agent 档允许 320 条，收紧到 1.5 后是 240 / 60，峰值更低，正常长度一轮仍有余量。
    /// </summary>
    private const double MidTurnAnchorFactor = 1.5;

    private readonly ConversationItemSink _sink;
    private readonly HistoryWindow _window;
    private readonly Func<IReadOnlyList<ChatMessage>> _historySource;
    private readonly Func<bool> _canTrimSource;
    private readonly int _maxItems;
    private readonly int _backgroundMaxItems;

    /// <param name="sink">条目集合的唯一写入口（就地裁剪）</param>
    /// <param name="window">与加载期共用的那个渲染窗口</param>
    /// <param name="historySource">当前完整历史的来源（现取现用：中途换会话也能跟上）</param>
    /// <param name="canTrimSource">此刻裁剪是否不会抽走用户正在读的视口</param>
    /// <param name="maxItems">条目上限，非正值按默认处理</param>
    /// <param name="backgroundMaxItems">切走之后的条目上限，非正值按默认处理</param>
    public ConversationItemWindowTrimmer(
        ConversationItemSink sink,
        HistoryWindow window,
        Func<IReadOnlyList<ChatMessage>> historySource,
        Func<bool> canTrimSource,
        int maxItems = AgentMaxItems,
        int backgroundMaxItems = DefaultBackgroundMaxItems)
    {
        _sink = sink;
        _window = window;
        _historySource = historySource;
        _canTrimSource = canTrimSource;
        _maxItems = maxItems > 0 ? maxItems : AgentMaxItems;
        _backgroundMaxItems = backgroundMaxItems > 0 ? backgroundMaxItems : DefaultBackgroundMaxItems;
    }

    /// <summary>
    /// 需要且允许时裁一次。
    ///
    /// 常规时机是一轮结束、来源消息已回填之后（见
    /// <see cref="ConversationItemActions.WireStreamed"/>）；从 ADR 0038 起，
    /// 轮内消息边界也是一处合法时机（<see cref="ConversationViewModel.OnMessageBoundaryReached"/>），
    /// 那刻流段刚收尾、来源消息也刚落盘，锚点与滚动位置都是确定的。
    /// 唯一下不得手的地方是<b>流式中途</b>：会改变滚动区高度，把跟底与 Offset 一起打乱；
    /// 来源消息没回填时也找不到锚点，等于白跑一趟。
    /// </summary>
    /// <returns>真的裁掉了条目返回 true（调用方据此刷新「有更早消息」状态）</returns>
    public bool TrimIfNeeded() => TrimTo(_maxItems);

    /// <summary>
    /// 按「切走之后」的上限裁一次（见 <see cref="DefaultBackgroundMaxItems"/>）。调用时机必须在切走<b>之后</b>：
    /// 切走那一刻视图还绑在本实例上，此时裁等于让切换先付一次布局
    /// </summary>
    /// <returns>真的裁掉了条目返回 true</returns>
    public bool TrimToBackgroundBudget() => TrimTo(_backgroundMaxItems);

    /// <param name="maxItems">本次的条目上限</param>
    /// <returns>真的裁掉了条目返回 true</returns>
    private bool TrimTo(int maxItems)
    {
        if (_sink.Count <= maxItems) return false;
        if (!_canTrimSource()) return false;

        int from = LimitByPendingApproval(_sink.Count - maxItems);
        IReadOnlyList<ChatMessage> history = _historySource();

        // 锚点可能在历史里找不到(用户删过消息),备选依次试,而不是一试不中就整轮不裁
        foreach (int anchor in AnchorCandidates(from, maxItems))
        {
            if (anchor <= 0) continue; //没有可用锚点,或锚点就是第一条(没东西可裁)
            if (_sink.Items[anchor].SourceMessage is not { } source) continue;

            int historyIndex = IndexOfSame(history, source);
            if (historyIndex < 0) continue;

            _sink.DiscardRange(0, anchor);

            _window.SetStart(historyIndex);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 本次可用的锚点，按优先级给出：首选用户消息（一轮不会被切开），它保下来的条目超过硬顶时
    /// （见 <see cref="MidTurnAnchorFactor"/>）改把消息起点排前面——那时一轮本身就比上限大一个量级
    /// </summary>
    /// <param name="from">理想切点</param>
    /// <param name="maxItems">本次的条目上限</param>
    /// <returns>锚点下标，按优先级排列</returns>
    private IEnumerable<int> AnchorCandidates(int from, int maxItems)
    {
        int userAnchor = FindUserAnchorIndex(from);
        if (userAnchor > 0 && _sink.Count - userAnchor <= maxItems * MidTurnAnchorFactor)
        {
            yield return userAnchor;
            yield break;
        }

        yield return FindMessageStartIndex(from);
        yield return userAnchor;
    }

    /// <summary>
    /// 从理想切点<b>往头部</b>找最近的一个用户消息条目。方向是唯一要紧的事：往尾部找只在
    /// 「要保留的那一段」里找锚点，而那一轮尾部全是正文、思考与工具卡，一条用户消息都没有，
    /// 上限越紧越必然不裁。往头部找一定找得到，代价是多留几条
    /// </summary>
    /// <param name="from">理想切点（此处之前的条目是超出上限的那些）</param>
    /// <returns>锚点条目下标；没有可用锚点时为 -1</returns>
    private int FindUserAnchorIndex(int from)
    {
        for (int i = Math.Min(from, _sink.Count - 1); i > 0; i--)
        {
            if (_sink.Items[i].SourceMessage is { } source && source.Role == ChatRole.User) return i;
        }

        return -1;
    }

    /// <summary>
    /// 从理想切点往头部找最近的一个<b>消息起点</b>（来源消息与前一条条目不同的那一处）。
    /// 一条助手消息会摊成思考段 + 正文 + 工具卡，从中间切会让窗口起点指向一条<b>只渲染了一半</b>的消息，
    /// 「加载更早」整条取回时就会重复。是否同一条按稳定标识比——冷卸载换过实例后按引用比会判成两条，
    /// 切点就落进消息中间了
    /// </summary>
    /// <param name="from">理想切点</param>
    /// <returns>锚点条目下标；没有可用锚点时为 -1</returns>
    private int FindMessageStartIndex(int from)
    {
        for (int i = Math.Min(from, _sink.Count - 1); i > 0; i--)
        {
            if (_sink.Items[i].SourceMessage is not { } source) continue;
            if (_sink.Items[i - 1].SourceMessage is not { } previous) return i;
            if (ChatMessageIdentity.Ensure(previous) != ChatMessageIdentity.Ensure(source)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 把切点收到第一张<b>待决</b>审批卡之前。摘走它等于让那一轮永远等不到回应：卡没了，
    /// 回应口还挂在运行循环上。用户锚点顺带保住了它（审批总在本轮之内），消息起点那条路不会
    /// </summary>
    /// <param name="from">理想切点</param>
    /// <returns>收紧后的切点</returns>
    private int LimitByPendingApproval(int from)
    {
        int limit = Math.Min(from, _sink.Count - 1);
        for (int i = 0; i <= limit; i++)
        {
            if (_sink.Items[i] is ApprovalRequestItem { IsResolved: false }) return i;
        }

        return from;
    }

    /// <summary>
    /// 按<b>稳定标识</b>在历史里定位消息，不用引用：历史会被冷卸载后换实例重读（ADR 0104），
    /// 条目手里那个来源已经不是历史里这一个，引用比较会把锚点判丢——裁不动，窗口起点也跟着不更新，
    /// 于是对账把整段历史当成「用户翻出的窗口」重放。MessageId 跨实例稳定，正是为这个场景准备的。
    /// </summary>
    private static int IndexOfSame(IReadOnlyList<ChatMessage> history, ChatMessage target)
    {
        string id = ChatMessageIdentity.Ensure(target);
        for (int i = 0; i < history.Count; i++)
        {
            if (ChatMessageIdentity.Ensure(history[i]) == id) return i;
        }

        return -1;
    }
}
