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
/// 内容流怎么变成条目：Apply 的分派、正文与思考段的追加与收尾、模型消费用户消息。
/// </summary>
public sealed partial class ConversationTranscript
{
    /// <summary>
    /// 装配一段内容
    /// </summary>
    /// <param name="content">来自执行者的一段内容</param>
    public void Apply(AIContent content)
    {
        VerifyUiAccess();
        // 重发是「撤销上一发」，必须先于下面的自动开段：开段会把本段键换成新的，
        // 上一发画出来的条目就再也认不回来了。撤销按段键认（见 DiscardSegment），
        // 不按位置——位置会被窗口裁剪打乱。
        if (content is StreamRestartContent)
        {
            DiscardSegment();
            return;
        }

        if (content is not (MessageBoundaryContent or ServiceCallStartedContent) && !_segmentOpen)
        {
            _segmentOpen = true;
            _segmentHadThinking = false;
            BeginSegmentIdentity();
        }
        switch (content)
        {
            case TextReasoningContent reasoning:
            case TextContent text:
                // 思考边界走 ThinkingBoundary：空增量忽略、<think> 混排经解析器分离，
                // 规则与计时器同一份，改一边另一边跟着变
                ThinkingBoundary.Dispatch(content, _thinkParser, AppendText, AppendThinking, CloseSegment);
                break;

            case FunctionCallContent call:
                ThinkingBoundary.Dispatch(call, _thinkParser, AppendText, AppendThinking, CloseSegment);
                if (AgentContentFormatter.IsHousekeepingTool(call.Name))
                {
                    HousekeepingToolCalled?.Invoke();
                    break;
                }

                // CallId 唯一：已有这张卡（观察中途挂上来，历史回放已画过）就不再画第二张，结果照常回写到它上面
                if (!string.IsNullOrEmpty(call.CallId) && FindCall(call.CallId) != null) break;

                // 扩展调用按内层那次画（ADR 0079）：生图缩略图、配音播放、浏览器卡都认原工具名
                FunctionCallContent shown = ExtensionCalls.Unwrap(call);
                ToolCallItem card = new()
                {
                    CallId = shown.CallId,
                    ToolName = shown.Name,
                    IconName = AgentContentFormatter.GetToolIconName(shown.Name),
                    ArgumentSummary = AgentContentFormatter.SummarizeArguments(shown, _pathsSource?.Invoke()?.WorkspaceRoot),
                    FilePath = AgentContentFormatter.GetFilePath(shown),
                    ReadOffset = AgentContentFormatter.GetReadOffset(shown),
                    ArgumentsJson = shown.Arguments == null
                        ? string.Empty
                        : string.Join("\n", shown.Arguments.Select(x => $"{x.Key}: {x.Value}")),
                };
                AssignIdentity(card, EConversationItemKind.ToolCall);
                AddItem(card);
                // 跑表只在 live 起：回放卡没有“跑的过程”，一起跳只会刷出 0.1s 的假耗时
                if (_isUiBound) card.BeginLiveTiming();
                break;

            case FunctionResultContent result:
                ApplyResultToExisting(result);
                break;

            // 一次委派开始了:把子会话标识挂到对应卡片上,用户此刻就能点开看。
            // 过程本身不走这里——它是子会话自己的历史
            case SubSessionStartedContent started:
                if (FindCall(started.CallId) is { } launched)
                {
                    launched.SubSessionId = started.SubSessionId;
                    SubSessionAttached?.Invoke(started.SubSessionId);
                }

                break;

            case ImageProgressContent image:
                FindCall(image.CallId)?.ApplyImageProgress(image.Progress);
                break;

            // 模型开始思考但一个字都没有：开一张没有正文的卡让它转起来。
            // 两种证据都走这里——流里看见了加密条目，或服务端报了思考 token 却一个字没回
            case EncryptedReasoningContent:
                ThinkingStarted();
                break;

            // 同一张卡，只是这一条还带着「它想了多少」
            case ThinkingNotReturnedContent notReturned:
                ThinkingStarted(notReturned.ReasoningTokens);
                break;

            // 一次服务调用到此为止:之后的正文属于下一条助手消息,不能续进当前气泡。
            //
            // 但这条信号<b>会迟到</b>(实测落盘晚于下一次调用首帧十几秒,见 HarnessCharacterRunner),
            // 而它落的是<b>上一发</b>的消息:这一发已经在流时照它收段,就是把同一段内容劈成两份——
            // 加密思考的占位卡先被收掉,明文思考到达时又开一张(界面上两张思考卡);正文同理断成两个气泡。
            // 收段有更准的时机,都不迟到:轮末的 CloseSegment、以及新一发开始
            // (ServiceCallStartedContent,发请求前同步给出)。所以这里只在没有在流内容时收口,
            // 该收的段那时候一定已经由前两者收过了。
            case MessageBoundaryContent:
                if (!HasContentInFlight)
                {
                    ThinkingBoundary.Dispatch(content, _thinkParser, AppendText, AppendThinking, CloseSegment);
                    CloseSegmentCursor();
                }

                MessageBoundaryReached?.Invoke();
                break;

            // 新的一发开始：解析器完整复位，重发时摘卡的起点从这里重算。
            // 落盘信号会迟到，不能拿它翻篇
            case ServiceCallStartedContent:
                ThinkingBoundary.Dispatch(content, _thinkParser, AppendText, AppendThinking, CloseSegment);
                CloseSegmentCursor();
                break;

            case UserMessageContent consumed:
                // 这处的收段是有条件的:同一条已画过就早退,不收——不能走统一分发,
                // 否则重复消费会把正开着的思考段提前切断
                RenderUserMessage(consumed.Message);
                break;

            case ToolApprovalRequestContent approvalRequest:
                ThinkingBoundary.Dispatch(approvalRequest, _thinkParser, AppendText, AppendThinking, CloseSegment);
                ApprovalRequestItem approvalItem = new(approvalRequest, _pathsSource?.Invoke(), _sessionIdSource?.Invoke(),
                    worktreeGrantsSource: _worktreeGrantsSource, grantWorkspaceRoot: _grantWorkspaceRootSource?.Invoke())
                {
                    RememberShellPatternCallback = pattern => _rememberShellPattern?.Invoke(pattern),
                    ApproveExtensionCallback = extension => _approveExtension?.Invoke(extension),
                };
                AddItem(approvalItem);
                _pending.Add(approvalItem);
                _round.Add(approvalItem);
                ApprovalRequestCreated?.Invoke(approvalItem);
                break;

            case ErrorContent error:
                AddItem(new ErrorItem { Message = error.Message });
                break;

            case UsageContent:
                break; //用量走 ETurnNotice.UsageObserved 通知链路,转录器不消费
        }
    }

    /// <summary>
    /// 模型消费了一条用户消息：在<b>此刻</b>的位置画出它。
    /// 发送方那一格发送时已经用同一个实例画过（乐观显示），按引用认出来就不再画。
    /// </summary>
    private void RenderUserMessage(ChatMessage message)
    {
        if (HasUserItemFor(message)) return;

        CloseSegment();
        IReadOnlyList<TextConversationItem> items = _createUserItems(message);
        if (items.Count == 0) return;

        // 用户消息自带标识（创建时就盖了），所以这里直接给正式身份，不需要临时键与回填。
        // 种类按条目本身取（旁白/报告是 Narration，普通输入是 Text），与历史侧同一口径：
        // 硬编码 Text 会让注入的报告在流里得到 Text、落盘补画得到 Narration，判重认不出同一张卡。
        // 群投递一条拆成几只气泡，按序号区分
        for (int i = 0; i < items.Count; i++)
        {
            items[i].SetIdentity(
                ConversationItemIdentity.ForMessage(message, ConversationItemKinds.Of(items[i]), i));
            AddItem(items[i]);
        }

        UserMessageRendered?.Invoke(message);
    }

    private bool HasUserItemFor(ChatMessage message)
    {
        return _target.Concat(_renderedBefore ?? [])
            .Any(x => x is TextConversationItem && ReferenceEquals(x.SourceMessage, message)); //群投递拆出的成员气泡不是 IsUser
    }

    private void AppendText(string delta)
    {
        CloseThinking();
        // 纯空白增量不开新气泡：部分模型调工具时 content 会带 "\n\n" 这类空白，
        // 开了气泡就是头像 + 空白边框，工具卡之外的纯噪音。有实质正文进来时再开。
        if (_streamingText == null && string.IsNullOrWhiteSpace(delta)) return;
        if (_streamingText == null)
        {
            _streamingText = _createAssistantItem();
            AssignIdentity(_streamingText, EConversationItemKind.Text);
            AddItem(_streamingText);
        }

        _streamingText.Append(delta);
    }

    private void AppendThinking(string delta)
    {
        CloseText();
        // 开卡前先把段首空白剥掉：纯空白不建卡（实测 deepseek 会发一个孤立空格，
        // 照建就是一张「1 字 · 1 字/秒」的假思考卡）。已有的卡照原样追加，句中的空格是真内容。
        // 这条口径与存档侧同一处（ThinkingSegments）：两边差那几个空格，
        // 回放认领时这张卡就会被当成「认错了消息」而丢掉耗时
        if (_streamingThinking == null || _streamingThinking.IsContentUnavailable)
        {
            delta = delta.TrimStart();
            if (delta.Length == 0) return;
        }

        _segmentHadThinking = true;
        // 先开的是「没有正文」那张（加密思考的信号），正文真来了就地转正。
        // 不能删卡重建：重建会再发一个 ordinal（占位卡 0、正文卡 1），而回放侧两张都算 0，
        // 身份对不上就画出两张。就地转正保住身份、位置与跑表，正文随后追加到同一张卡。
        if (_streamingThinking == null)
        {
            _streamingThinking = new ThinkingItem { IsExpanded = true, IsDone = false };
            AssignIdentity(_streamingThinking, EConversationItemKind.Thinking);
            AddItem(_streamingThinking);
        }
        else if (_streamingThinking.IsContentUnavailable)
        {
            _streamingThinking.IsContentUnavailable = false;
            _streamingThinking.ReasoningTokens = 0; //正文已回来，改报字数，不再报服务端 token
        }

        _streamingThinking.Append(delta);
    }

    /// <summary>
    /// 收尾正文段。<b>思考段一开始就得收</b>：条目是按到达顺序进集合的，而 <c>_streamingText</c>
    /// 指着的那条气泡排在思考卡<b>前面</b>——不收尾的话，思考之后的正文会续进那条气泡里，
    /// 界面上就成了「回答在思考过程上面」。而历史里它们是两条消息，重开会话立刻对不上
    /// （这正是子会话窗口那个「实时看是一坨、重开就分开了」）。
    ///
    /// 同一条消息里 think/text 交替也照此拆分——回放走的是同一个管线、同一套规则，
    /// 两边形状因此恒等。
    /// </summary>
    private void CloseText()
    {
        if (_streamingText is not { } text) return;

        text.Flush(); //正文是节流更新的,不冲刷的话最后几个字会留在缓冲里
        // 空白兜底：空白可能分多次增量进来（首段建泡时拦不住），收尾时整条仍是空白
        // （无图、无注入正文）就摘掉——调工具前后那几个 "\n" 不该留一个空气泡。
        // 用户气泡不走这里（工厂直建），用户亲手发的空白不受影响。
        if (string.IsNullOrWhiteSpace(text.Message) && !text.HasImage && !text.HasInjectedText)
            RemoveItem(text);
        else
            text.IsDone = true;
        _streamingText = null;
    }

    /// <summary>收尾思考段：冲刷并按设置折叠</summary>
    private void CloseThinking()
    {
        if (_streamingThinking is not { } thinking) return;

        thinking.Flush();
        // 所有思考卡收尾都要置位：有正文的卡靠这一位判高度已定型/停跑表，加密占位卡没有正文也要收
        thinking.IsDone = true;
        if (AutoCollapseThinking) thinking.IsExpanded = false;
        _streamingThinking = null;
    }
}
