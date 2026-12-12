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
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group.Away;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 落盘那一段怎么补画：三档派发（自己那一轮 / 别处流着 / 没人跑）与「只补后续报告」的兜底。入口：<see cref="AppendPersisted"/>
/// </summary>
public sealed partial class ConversationHistoryRenderer
{
    /// <summary>
    /// 历史被追加了一段（一次服务调用的落盘，或别处往这里写了东西）：按此刻谁在往界面流内容分三档补渲染
    /// </summary>
    /// <param name="history">历史</param>
    /// <param name="fromIndex">新增段的起始下标</param>
    /// <param name="ownTurn">视图自己驱动的那一轮正跑着</param>
    /// <param name="streaming">别处驱动的那一轮正往界面流内容</param>
    public void AppendPersisted(IReadOnlyList<ChatMessage> history, int fromIndex, bool ownTurn, bool streaming)
    {
        if (ownTurn) AppendHandedBackReports(history, fromIndex);
        else if (streaming) AppendAlongsideStream(history, fromIndex);
        else AppendWholeSlice(history, fromIndex);
    }

    /// <summary>
    /// 自己那一轮正跑着的时候落的盘：本轮的东西全由实时流渲染过了，这里<b>只补后续报告与后台任务结果</b>。
    ///
    /// 它们是仅有的可能在本轮进行中从别处插进来的两类，而「登记处已空闲」与「视图的 IsRunning 归零」
    /// 之间有一瞬的错位。整段丢掉的话那条报告就要等重开会话才看得见，用户看到的是「交回丢了」。
    /// 其余几类（检索卡、旁白、交接文档）本轮自有渲染路径。
    ///
    /// <b>已经由流画过的不补</b>（<see cref="AppendSkippingRendered"/>）：ADR 0062 之后报告不再等会话空闲——
    /// 收信人醒着就插进那一轮、随那次调用落盘，流早画过一份了。按类别无条件补一遍就是两份。
    /// </summary>
    private void AppendHandedBackReports(IReadOnlyList<ChatMessage> history, int fromIndex)
    {
        for (int i = fromIndex; i < history.Count; i++)
        {
            if (ConversationMessageOrigin.KindOf(history[i]) is not (EHistoryItemKind.SubAgentReport
                or EHistoryItemKind.BackgroundTaskReport
                or EHistoryItemKind.SubAgentMessage)) continue;
            AppendSkippingRendered(Build(history, i, i + 1, liveTail: true));
        }
    }

    /// <summary>没有实时流时：整段照回放渲染</summary>
    private void AppendWholeSlice(IReadOnlyList<ChatMessage> history, int fromIndex)
    {
        AppendSkippingRendered(Build(history, fromIndex, history.Count, liveTail: true));
    }

    /// <summary>
    /// 一轮正往界面流内容时落的盘：<b>内容流产出的那几类多半已经渲染过了</b>（助手正文、思考段、
    /// 工具卡、被消费的用户消息），但<b>「多半」不能当成「一定」</b>——从前按类别无条件跳过，
    /// 等于把上屏责任全押在实时流上：流那一侧漏一条（观察者没挂上、条目被后台裁掉），
    /// 这一整轮就一条都补不回来，要等轮末对账（实机：唤醒轮跑了 12 分钟，界面停在派活那条，
    /// 轮末对账一次性补了 62 条）。
    ///
    /// 所以这里改成<b>先配对、再按「界面上有没有条目指向这条消息」判</b>。唯一例外是<b>最新那一条</b>：
    /// 框架交出这次调用的最后一块之后才落盘，那一块经通道到岔口要晚一拍
    /// （见 <see cref="LiveTurnStream.NoteHistoryPersisted"/>），此刻它可能还在流里写，交给流；
    /// 落盘后收口的下一拍由 <c>ConversationHistoryReconciler.CatchUpTail</c> 兜住。
    /// </summary>
    private void AppendAlongsideStream(IReadOnlyList<ChatMessage> history, int fromIndex)
    {
        // 先配对:流画过的条目此刻才认回自己的来源消息,下面的去重才认得出它。
        // 配对没猜出来就别补画:那些临时身份的条目还留在界面上,按历史补出的正式身份条目
        // 与它们身份不等、判重闸挡不住,一轮之内就画出两份。与 CatchUpTail 同一口径——
        // 轮内宁可这一拍不补(内容其实已在临时条目上),等轮末 Reconcile 整窗重放。
        bool settled = _itemActions.WireStreamed(history);

        if (settled)
        {
            for (int i = fromIndex; i < history.Count; i++)
            {
                bool inFlight = i == history.Count - 1;
                if (inFlight &&
                    ConversationMessageOrigin.IsProducedByContentStream(ConversationMessageOrigin.KindOf(history[i])))
                    continue;

                AppendSkippingRendered(Build(history, i, i + 1, liveTail: true));
            }
        }

        // 再配一次:刚补画的那几条也在界面上,尾部还没配好的条目靠它们回指来源(删除才摘得干净)。
        // 顺带让流式条目与落了盘的消息配对——配上了才有编辑/删除/分叉
        _itemActions.WireStreamed(history);
        // 驱动方在每次服务调用落盘后就把那一段的统计盖进内存历史（见 TurnDriver），
        // 这里把上一批冻成纯字数/空白的卡升级成存档值——只读不写，幂等。
        // 正在流的那几张来源还没配好，认领时自动跳过，继续跑它的 provisional。
        ThinkingItem.AdoptPersistedStats(_sink.Items);
        ToolCallItem.AdoptPersistedDurations(_sink.Items);
    }

    /// <summary>
    /// 界面上已经有对应条目就不再加。判据是<b>条目的稳定身份</b>（见 <see cref="ConversationItemSink"/>）：
    /// 同一条消息的同一个内容块只允许一个条目，不再按引用或正文猜
    /// </summary>
    /// <param name="items">这一批待补的条目</param>
    private void AppendSkippingRendered(List<ConversationItemBase> items) => _sink.AddRange(items);

    private bool IsRendered(ChatMessage? source) => source != null && _sink.IsMessageRendered(source);
}
