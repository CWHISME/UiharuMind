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

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 工具卡与收尾：按 CallId 配对结果、跨批回填、运行中收成失败、加密思考开卡、回放收尾。
/// </summary>
public sealed partial class ConversationTranscript
{
    /// <summary>
    /// 重刷每张委派卡的「已派出 / 结果待回」。
    ///
    /// 整体重刷而不是只更新某一张：触发它的是父会话级的信号（名下的后台委派多了或少了一个），
    /// 而一个父会话名下常态就有好几张卡。
    /// </summary>
    public void RefreshSubSessionPending()
    {
        foreach (ToolCallItem call in _target.OfType<ToolCallItem>())
        {
            if (call.SubSessionId is { Length: > 0 } id)
            {
                call.IsAwaitingReport = BackgroundSubAgentDispatcher.IsAwaitingReport(id);
            }
        }
    }

    /// <summary>按 CallId 找回工具卡片：先看本次装配的产出，再看更早已渲染出去的那些</summary>
    private ToolCallItem? FindCall(string? callId)
    {
        return _target.OfType<ToolCallItem>().LastOrDefault(x => x.CallId == callId)
               ?? _renderedBefore?.OfType<ToolCallItem>().LastOrDefault(x => x.CallId == callId);
    }

    /// <summary>
    /// 把<b>本批之后</b>的历史里的工具结果回写到本批已渲染的卡片上。
    ///
    /// 为什么需要它：长会话按窗口分批回放（见 <c>HistoryWindow</c>），而一次调用与它的结果
    /// 是两条消息，开窗完全可能把它们切在两批里。批内看不到那条结果，收尾就会把这张卡
    /// 收口成「历史里没有这次调用的结果」——盘上明明有结果，界面却在谎报，而且滚一次
    /// 「加载更早」就复现一次。实机撞到过：子会话 Write 卡的结果落在下一批里。
    /// </summary>
    /// <param name="messages">完整历史</param>
    /// <param name="from">本批的结束下标（不含），从这里往后找结果</param>
    public void ApplyLaterResults(IReadOnlyList<ChatMessage> messages, int from)
    {
        for (int i = Math.Max(0, from); i < messages.Count; i++)
        {
            foreach (AIContent content in messages[i].Contents)
            {
                if (content is FunctionResultContent result) ApplyResultToExisting(result);
            }
        }
    }

    /// <summary>
    /// 把一条工具结果回写到已渲染的卡片（找不到则静默）。与 <see cref="Apply"/> 里的
    /// <c>FunctionResultContent</c> 分支共用同一份逻辑。
    /// </summary>
    private void ApplyResultToExisting(FunctionResultContent result)
    {
        if (FindCall(result.CallId) is not { } item) return;

        ToolCallCompleted?.Invoke(item.ToolName);
        item.IsRunning = false;
        // 取消补写的结果要显示成失败:它没跑完,绿点会是假消息。
        // 判据只能取正文——Exception 带 [JsonIgnore],存盘再读回来就没了
        item.IsSuccess = result.Exception == null && !ToolCallCancellation.IsCancelled(result);
        item.ResultText = result.Result?.ToString() ?? result.Exception?.Message ?? string.Empty;
        // live 才给 provisional 耗时：回放卡建完即收尾，起点是重建时刻，算了也是假数，
        // 等渲染器按来源认领存档（ToolCallItem.FreezeReplayItems）。
        // 时间戳取在结果到达处：后面的缩略图/音频解码是到达之后的 UI 活，不该计进调用耗时
        if (_isUiBound) item.FinishProvisionalDuration();
        // 回放历史时 SubSessionStartedContent 早已随当时那一轮消失,
        // 入口只能从落了盘的结果文本里认回来
        if (!item.HasSubSession) item.SubSessionId = ToolCallItem.ParseSubSessionId(item.ResultText);
        // 生图、配音的产出同理:回放时文件在盘上、路径在结果里
        AgentPathResolver? paths = _pathsSource?.Invoke();
        item.LoadResultImages(paths);
        item.LoadResultAudio(paths);
    }

    /// <summary>
    /// 把仍挂着「运行中」的工具卡片收掉。
    ///
    /// 工具卡片的运行态是靠 <c>FunctionResultContent</c> 落下的，而中途停止意味着那条结果
    /// 永远不会来——不收的话卡片上的转圈会一直转下去，看着像还在跑。
    /// 标成失败而不是成功：它确实没跑完，绿点会是假消息。
    /// </summary>
    /// <param name="note">写进卡片结果区的说明</param>
    public void StopRunningToolCalls(string note)
    {
        StopRunningToolCalls(_target, note, _isUiBound);
    }

    /// <summary>
    /// 模型开始思考，但正文一个字都不会来（加密思考）。开一张<b>没有正文</b>的卡并让它转起来。
    ///
    /// 两条信号都走这里：HTTP 层在流里看见 <c>reasoning.encrypted</c> 时发的那条（开卡早，但没有 token 数），
    /// 与流尾「报了思考 token 却一个字没回」那条（带 token 数）。落到的是同一张卡。
    /// </summary>
    /// <param name="reasoningTokens">服务端报的思考 token；未知传 0</param>
    public void ThinkingStarted(long reasoningTokens = 0)
    {
        VerifyUiAccess();
        // 本段已经有过带正文的思考卡：再补一张「没有正文」的只是噪音——用户已经看见它想什么了。
        // 这条判断不能只看 _streamingThinking：正文一开始流，那张卡就收尾置空了
        if (_segmentHadThinking)
        {
            // 但 token 数可以补到先开的那张空卡上（它开在流里，那时还不知道这一发想了多少）
            if (reasoningTokens > 0 && SegmentStartItem() is ThinkingItem { IsContentUnavailable: true } existing)
            {
                existing.SetReasoningTokens(reasoningTokens);
            }

            return;
        }

        CloseText(); //思考发生在正文之前：正文万一先流了，先收段，卡才排得对

        ThinkingItem card = new()
        {
            IsContentUnavailable = true,
            IsExpanded = true,
            IsDone = false, //还在思考：跑表靠这一位判断该不该续拍
            ReasoningTokens = reasoningTokens,
        };
        // 插回本段开头，不是追加到当前末尾：票是网关在流的<b>任意一帧</b>塞过来的，
        // 按到达位置追加会变成「工具调用之后突然冒出一张思考卡」——思考其实在调用之前
        int at = SegmentStartIndex();
        // 先定身份再插：插完才 AssignIdentity 的话身份永远进不了 sink 的表，
        // Find/IsRendered 查不到这张卡，后续按 temp 身份查重就会失配
        AssignIdentity(card, EConversationItemKind.Thinking);
        card.StreamSegmentKey = _segmentKey; //重发撤销按段键认，不按下标
        if (_sink != null) _sink.Insert(at, card);
        else _target.Insert(at, card); // sink-exempt: 回放缓冲没有身份表
        // 没有正文就没有增量来驱动上屏泵：踢一脚，标题上的耗时才开始走（与工具卡同一路）
        if (_isUiBound) card.BeginLiveTiming();
        _streamingThinking = card;
        _segmentHadThinking = true;
    }

    private static void StopRunningToolCalls(IEnumerable<ConversationItemBase> items, string note, bool finishDuration)
    {
        foreach (ToolCallItem call in items.OfType<ToolCallItem>())
        {
            if (!call.IsRunning) continue;

            call.IsRunning = false;
            call.IsSuccess = false;
            if (string.IsNullOrEmpty(call.ResultText)) call.ResultText = note;
            if (finishDuration) call.FinishProvisionalDuration();
        }
    }


    /// <summary>
    /// 回放收尾：历史里的工具调用一律已结束，未回应的审批按拒绝处理
    /// </summary>
    /// <param name="unfinishedNote">
    /// 写进「历史里没有配对结果」那些卡片的说明。回放分不清它是被用户停掉的还是崩在半路，
    /// 所以措辞要中性——新的取消会由 <see cref="ToolCallCancellation"/> 补上真正的结果消息，
    /// 走到这里的多半是那之前留下的旧会话。
    /// </param>
    public void FinalizeReplay(string unfinishedNote)
    {
        CloseSegment();
        StopRunningToolCalls(unfinishedNote);

        foreach (ApprovalRequestItem approval in _target.OfType<ApprovalRequestItem>().Where(x => !x.IsResolved))
        {
            approval.CancelAsDeny();
        }
    }
}
