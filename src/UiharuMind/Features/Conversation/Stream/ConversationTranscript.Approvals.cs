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
using System.Collections.Specialized;
using System.Linq;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Generated;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 审批卡：本轮新建的认领、就地决出（本窗口或无人值守）、以及「停止即全拒」。
/// </summary>
public sealed partial class ConversationTranscript
{
    /// <summary>
    /// 取<b>指定的那一批</b>审批请求对应的卡片。它们仍留在待决清单里（回应期间用户可能点停止），
    /// 直到 <see cref="ResolveApprovals"/> 把它们移出。
    ///
    /// ⚠️ <b>必须按请求对象相认，不能把攒着的整批抽干。</b>同一个会话上可能同时有两轮在跑
    /// （用户那一轮与后台子代理回来时起的<b>唤醒轮</b>共用这一个转录器），无脑抽干会把
    /// 别人那一轮的卡片领走——于是那一轮的 <c>resolver</c> 拿到空回应、循环正常退出，
    /// 而它那次工具调用<b>永远没有结果</b>地留在历史里（实机踩到）。
    /// 相认按引用，与子会话窗口认领嵌套审批同一口径。
    /// </summary>
    /// <param name="requests">本轮要回应的请求</param>
    /// <returns>对应的卡片；认不出的请求不会凭空造卡</returns>
    public IReadOnlyList<ApprovalRequestItem> TakeRoundApprovals(
        IReadOnlyList<ToolApprovalRequestContent> requests)
    {
        List<ApprovalRequestItem> mine = _round.Where(x => requests.Contains(x.Request)).ToList();
        _round.RemoveAll(mine.Contains);
        return mine;
    }

    /// <summary>
    /// 标记一批审批已回应完毕
    /// </summary>
    /// <param name="approvals">已回应的审批请求</param>
    public void ResolveApprovals(IEnumerable<ApprovalRequestItem> approvals)
    {
        List<ApprovalRequestItem> resolved = approvals.ToList();
        _pending.RemoveAll(resolved.Contains);
    }

    /// <summary>
    /// 这些审批已在别处按这些回应决出（无人值守的自动同意）：卡片就地收掉，从本轮与待决清单里摘掉。
    ///
    /// 卡片上那一行按<b>真正发出去的那条回应</b>显示，不另写一套文案——两边各写各的，
    /// 将来口径一改就会出现「显示已同意、其实发了别的」。
    ///
    /// <b>一律 Post 到 UI 线程</b>，与 <see cref="LiveObserverSink"/> 同一理由：画卡的 Post 排在
    /// 更早的队列里，直接调会赶在卡片诞生之前（唤醒轮里调用方可能在后台线程上）。
    /// </summary>
    /// <param name="requests">已决出的审批请求</param>
    /// <param name="responses">与 <paramref name="requests"/> 一一对应的回应；缺了回应的那几条卡片原样留着</param>
    /// <param name="label">收起后那一行的文案；null 按回应本身判（同意/拒绝/本会话允许）</param>
    public void ResolveApprovalsElsewhere(IReadOnlyList<ToolApprovalRequestContent> requests,
        IReadOnlyList<ChatMessage> responses, LangKey? label = null)
    {
        // 只认有回应的那几条：没回应的卡片摘掉了就再也没人能回应它，留在本轮里还能交给用户点
        IReadOnlyList<ToolApprovalRequestContent> answered =
            responses.Count >= requests.Count ? requests : requests.Take(responses.Count).ToList();
        if (answered.Count == 0) return;

        Dispatcher.UIThread.Post(() =>
        {
            IReadOnlyList<ApprovalRequestItem> taken = TakeRoundApprovals(answered);
            foreach (ApprovalRequestItem approval in taken)
            {
                // 认卡按 _round 的顺序,回应按 requests 的顺序,两者未必一致,按请求对象对回去
                approval.MarkDecidedElsewhere(responses[IndexOf(answered, approval.Request)], label);
            }

            ResolveApprovals(taken);
        });
    }

    private static int IndexOf(IReadOnlyList<ToolApprovalRequestContent> requests, ToolApprovalRequestContent request)
    {
        for (int i = 0; i < requests.Count; i++)
        {
            if (ReferenceEquals(requests[i], request)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 把全部待决审批按拒绝处理（用户点停止）
    /// </summary>
    public void CancelPendingApprovals()
    {
        foreach (ApprovalRequestItem approval in _pending.ToList())
        {
            approval.CancelAsDeny();
        }
    }
}
