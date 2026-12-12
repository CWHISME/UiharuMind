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
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 历史对账的宿主机位：对账器只吃这几个窄依赖，不反向持有视图模型
/// （与 <see cref="ConversationItemWindowTrimmer"/> 同一层、同一做法）。
/// </summary>
public interface IConversationReconcileHost
{
    /// <summary>
    /// 会话此刻没人在跑：自己没跑、登记处空闲、也没有别处的实时流（唤醒轮占位与直播置位之间有一瞬空窗，三者都得看）
    /// </summary>
    bool IsSessionIdle { get; }

    /// <summary>会话是否正在加载</summary>
    bool IsSessionLoading { get; }

    /// <summary>当前会话；无会话为 null</summary>
    ChatSession? CurrentSession { get; }

    /// <summary>
    /// 重放当前窗口：只画<b>末尾一窗</b>、画完立即收口——对账只判「该不该重画」，画多少归开窗那边管。
    /// <b>必须画到历史末尾</b>：窗口就是「[起点, 末尾)」，丢掉末尾等于让界面永远停在半途。
    /// </summary>
    /// <param name="history">当前完整历史</param>
    void ReplayBounded(IReadOnlyList<ChatMessage> history);

    /// <summary>回放一段历史。定格重放（<c>liveTail: false</c>）：对账只在没人跑时动手，
    /// 此时尚无结果的调用就该按「历史里没有结果」收口，转圈卡才是谎报</summary>
    /// <param name="history">完整历史</param>
    /// <param name="from">起始下标</param>
    /// <param name="to">结束下标（不含）</param>
    /// <returns>装配好的条目</returns>
    List<ConversationItemBase> BuildItems(IReadOnlyList<ChatMessage> history, int from, int to);

    /// <summary>
    /// 回放一段<b>还在长的尾巴</b>（<c>liveTail: true</c>）：轮内补画用，尚无结果的调用继续转圈。
    /// 与 <see cref="BuildItems"/> 分成两个口而不是加一个 bool：两者的语义是「定格」与「直播」，
    /// 混成一个参数后，谁在轮内谁在轮末就看不出去了
    /// </summary>
    /// <param name="history">完整历史</param>
    /// <param name="from">起始下标</param>
    /// <param name="to">结束下标（不含）</param>
    /// <returns>装配好的条目</returns>
    List<ConversationItemBase> BuildLiveTailItems(IReadOnlyList<ChatMessage> history, int from, int to);

    /// <summary>
    /// 把界面上来源还没落定的流式条目与历史配对，并让思考卡接上落盘的统计（幂等）。对账先配对再判定——
    /// 「没人跑」不等于「都配好了」：轮末配对走后台线程，到这里仍可能是空来源，
    /// 不先配就判定，尾巴上那张思考卡会被当成漏画又追加一张。
    /// </summary>
    /// <param name="history">当前历史</param>
    /// <returns>尾部临时条目都已配上来源返回 true；还有没配上的（配对失败）返回 false</returns>
    bool SettleStreamedItems(IReadOnlyList<ChatMessage> history);

    /// <summary>用量文案跟着新画出来的条目刷一次</summary>
    void RefreshTokenUsage();
}

/// <summary>
/// 界面条目与历史的<b>对账执行处</b>：从 <see cref="ConversationViewModel"/> 拆出来，
/// 那个类已经两千多行，对账不该再往里堆。
///
/// 管的事只有一件：交回报告 / 唤醒回复已落盘、但实时通道（历史追加信号、内容流观察）
/// 都没把那几条画出来时，按历史补齐（实机见过：落盘与唤醒轮都在，
/// 后续报告与回复却要切会话才看得见）。
///
/// 只在<b>没人跑</b>时动手——有轮在跑时归流式与观察轮结束检查管，
/// 此时重放会跟直播打架。触发点是「名下委派全部交回」（pending 归零）、
/// 「本会话转空闲」与「观察轮结束」：都是“本该有新内容、也该安静了”的时刻。
/// 顺序对不上走全量重放，尾部漏画走增量追加。
///
/// 幂等：对得上时直接返回；增量追加不 Clear 窗口、不重解已渲染的位图，
/// 用户翻出来的更早消息原位不动。
///
/// <para>
/// <b>入口</b>：<see cref="Reconcile"/> 轮末/空闲对一次（顺序分歧 → 有界重放，尾部漏画 → 增量追加）；
/// <see cref="CatchUpTail"/> 轮内按直播口径补一次。两个都只许在 UI 线程上调
/// </para>
/// </summary>
public sealed class ConversationHistoryReconciler
{
    private readonly ConversationItemSink _sink;
    private readonly HistoryWindow _window;
    private readonly IConversationReconcileHost _host;

    /// <param name="sink">条目集合的唯一写入口（判重按身份）</param>
    /// <param name="window">与加载期、裁剪共用的同一个渲染窗口</param>
    /// <param name="host">宿主机位</param>
    public ConversationHistoryReconciler(ConversationItemSink sink, HistoryWindow window,
        IConversationReconcileHost host)
    {
        _sink = sink;
        _window = window;
        _host = host;
    }

    /// <summary>
    /// 对账一次。<b>必须在 UI 线程上调用</b>——读写的是界面条目集合，
    /// 跨线程的 marshal 由调用方（视图模型）负责。
    /// </summary>
    /// <param name="reason">触发来源，进日志，方便区分是哪条路兜住的</param>
    public void Reconcile(string reason)
    {
        if (_host.IsSessionLoading) return;
        if (_window.IsDetached) return; //停在搜索跳到的那一段:末尾本来就没画,按尾部对账会把整段补回来
        if (_host.CurrentSession is not { } session) return;
        // 被拦下的对账由「session idle」在轮结束后再来一次
        if (!_host.IsSessionIdle) return;

        // 整趟只取一次快照：写方（执行线程、子代理交回报告）随时可能往活历史里追加，
        // 全程用同一份定格，配对、找分歧、补尾巴看到的才是同一个状态
        ChatMessage[] history = session.History.Snapshot();

        // 先配对再判定：“没人跑”不等于“都配好了”。轮末配对走后台线程，
        // 到这里仍可能是空来源——不先配就判定，尾巴上那张思考卡会被当成漏画又追加一张。
        // 本方法只在 UI 线程上调用，配对在这里做才是线程安全的。
        if (!_host.SettleStreamedItems(history))
        {
            // 配对没猜出来：临时条目还留在界面上，照常补尾会画出第二份（旧 dedup 的内容认领
            // 被身份体系取代后，这是唯一需要「不再猜」的兜底）。轮末没人跑，可以整窗重放——
            // 旧条目连同没配上的临时身份一起销掉，按历史重画，重复与吞都不会发生
            Log.Warning($"Streamed items could not be paired; replaying the window (session={session.SessionId}, {reason}).");
            ReplayPreservingWindow(history);
            return;
        }

        if (ConversationOrderCheck.FindDivergence(_sink.Items, history) is { } divergence)
        {
            Log.Warning($"Conversation items diverged from history ({divergence}); "
                        + $"replaying the window (session={session.SessionId}, {reason}).");
            ReplayPreservingWindow(history);
            return;
        }

        int missing = ConversationOrderCheck.FindMissingTailStart(_sink.Items, history);
        if (missing < 0) return;

        AppendTail(session, history, missing, reason, liveTail: false);
    }

    /// <summary>
    /// 轮内兜底：一次服务调用落盘、流段收口（消息边界）时，把界面上还缺的尾部补上。
    ///
    /// 与 <see cref="Reconcile"/> 只差两条：<b>不等「没人跑」</b>，且按<b>直播口径</b>回放。
    /// 边界那一刻这次调用已经落盘、流也收了段，按「界面上有没有条目指向它」补是安全的
    /// （下一次调用的内容还没进历史，不会跟正在流的那段抢位置）；而这次调用里的工具结果
    /// 要等下一次调用落盘才进历史，所以缺的那几条必须按 liveTail 画，否则刚补出来的卡
    /// 会当场被标成「历史里没有结果」。
    ///
    /// 不补的话整轮都指望轮末对账——一轮跑十几分钟，界面就冻十几分钟
    /// （实机：62 条消息等了一整轮）。
    /// </summary>
    /// <param name="reason">触发来源，进日志</param>
    /// <param name="history">调用方<b>已经取好</b>的历史快照；null 表示这里自己取。
    /// 消息边界那一路紧挨着 <c>WireStreamed</c> 也要一份，同一瞬间的读没有理由复制两次</param>
    public void CatchUpTail(string reason, IReadOnlyList<ChatMessage>? history = null)
    {
        if (_host.IsSessionLoading) return;
        if (_window.IsDetached) return;
        if (_host.CurrentSession is not { } session) return;

        // 这条路的触发点（一次服务调用落盘、消息边界）本身就是「写方刚写完」，
        // 与写方并发是它的常态而不是意外——必须定格一份再读
        IReadOnlyList<ChatMessage> snapshot = history ?? session.History.Snapshot();

        // 先配对：流画过的那几条认回来源，才不会当成漏画又画一遍
        if (!_host.SettleStreamedItems(snapshot))
        {
            // 轮内不能重放：转录器还攥着那几张流式条目的引用，整窗 DiscardAll 会把正在往上写的
            // 气泡摘掉。宁可这一拍不补（内容其实已经在临时条目上），等轮末 Reconcile 全量重放
            return;
        }

        int from = ConversationOrderCheck.FindMissingTailStart(_sink.Items, snapshot);
        if (from < 0) return;

        AppendTail(session, snapshot, from, reason, liveTail: true);
    }

    /// <summary>把历史尾部缺的那几条补画进条目集合</summary>
    /// <param name="session">会话（只用来写日志）</param>
    /// <param name="history">历史快照</param>
    /// <param name="from">补画起始下标（第一条没画出来的消息）</param>
    /// <param name="reason">触发来源，进日志</param>
    /// <param name="liveTail">这一段是不是还在长的尾巴（见 <see cref="BuildLiveTailItems"/>）</param>
    private void AppendTail(ChatSession session, IReadOnlyList<ChatMessage> history, int from, string reason,
        bool liveTail)
    {
        // 缺得比一个窗口还多，就不是「尾部漏了几条」而是界面与历史整体失配
        // （条目全是临时身份时 rendered 为空，FindMissingTailStart 会一路扫到 0）。
        // 这时全量 append 会把几千条历史一次性实体化——转有界重放，走与分歧同一条路。
        if (history.Count - from > HistoryWindow.DefaultSize * 2)
        {
            // 轮内不能重放：转录器还攥着流式条目的引用，有界重放的 DiscardAll 会把正在往上写的气泡摘掉；
            // 定格重放还会把在跑的工具卡标成「无结果」、把未决审批判拒。与配对失败同一口径——
            // 这一拍不补，等轮末 Reconcile 走有界重放（那时没人跑，DiscardAll 才是安全的）。
            if (liveTail) return;

            Log.Warning($"Conversation items diverged from history "
                        + $"({history.Count - from} trailing message(s) not drawn); bounded replay "
                        + $"(session={session.SessionId}, {reason}).");
            _host.ReplayBounded(history);
            _host.RefreshTokenUsage();
            return;
        }

        IReadOnlyList<ConversationItemBase> tail = liveTail
            ? _host.BuildLiveTailItems(history, from, history.Count)
            : _host.BuildItems(history, from, history.Count);

        // 与落盘补渲染共用一道去重闸：判据是条目的稳定身份，同一条消息的同一个内容块只允许一个条目
        int added = _sink.AddRange(tail);
        // 判重全挡掉了说明流其实已经画过，只是来源没配上：别报「补了 N 条」刷日志
        if (added > 0)
        {
            // 带上会话标识:一个窗口里同时挂着好几个会话实例(切走的那些还在后台收内容),
            // 只写「补了 62 条」根本不知道是哪一个(实机排查时为此多花了一小时)
            Log.Warning($"Conversation items diverged from history "
                        + $"({history.Count - from} trailing message(s) not drawn); appended {added} item(s) "
                        + $"(session={session.SessionId}, {reason}).");
        }

        _host.RefreshTokenUsage();
    }

    /// <summary>
    /// 重放当前窗口。画哪一段、画多少归 <see cref="IConversationReconcileHost.ReplayBounded"/> 管，
    /// 这里只负责判定该重画并触发。旧条目的位图随条目走，清空由那边走 sink 完成。
    /// </summary>
    private void ReplayPreservingWindow(IReadOnlyList<ChatMessage> history)
    {
        _host.ReplayBounded(history);
        _host.RefreshTokenUsage();
    }
}
