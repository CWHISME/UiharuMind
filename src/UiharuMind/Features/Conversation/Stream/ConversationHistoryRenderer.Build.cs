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
/// 历史消息 → 条目：一窗装配（含用户气泡那一份共用实现）。入口：<see cref="Build"/> / <see cref="CreateUserItems"/>
/// </summary>
public sealed partial class ConversationHistoryRenderer
{
    /// <summary>
    /// 用户消息 → 已接好来源的气泡。回放与实时（<see cref="UserMessageContent"/>）共用这一份，
    /// 两边因此对同一条消息画出同一个样子；框架注入的、空白无图的不画。
    /// 成员会话里的群投递拆成各发言人的气泡，所以是一组
    /// </summary>
    /// <param name="message">用户消息</param>
    /// <returns>气泡；这条不该显示则为空</returns>
    public IReadOnlyList<TextConversationItem> CreateUserItems(ChatMessage message)
    {
        string text = ChatMessageDisplay.TextOf(message);
        if (ChatMessageDisplay.IsFrameworkInjected(message)) return [];
        if (string.IsNullOrWhiteSpace(text) && !ConversationItemFactory.HasImage(message)) return [];
        // 插进一轮里的报告与子代理来信也走这里：与回放一样画成旁白，不安到用户头上；
        // 目标模式的注入（目标/唤醒提醒）同理：User 角色但不是用户的话
        if (ChatMessageAnnotations.IsNotUserWords(message) || ChatMessageAnnotations.IsGoalModeInjection(message))
            return [_itemActions.Wire(ConversationItemFactory.CreateNarration(message), message)];

        if (_deliverySource() is { } renderer && renderer.IsDelivery(message))
        {
            return renderer.Render(message).Select(x => _itemActions.Wire(x, message)).ToList();
        }

        TextConversationItem item = ConversationItemFactory.CreateUser(text, message);
        // 化身替用户说的：成员看到的就是用户说的，"化身"标记只画给用户看，供回来复核、推翻（ADR 0055）。
        // 头像走化身自己的卡（有独立头像），不再套用户头像
        if (ChatMessageAnnotations.GroupAvatarPostOf(message) is { } avatarSessionId)
        {
            item.SenderName = Loc.Text(LangKey.GroupAvatarSender);
            if (SessionManager.Instance.Load(avatarSessionId)?.CharacterData is { } avatar)
                item.Icon = IconUtils.GetCharacterBitmapOrDefault(avatar);
        }

        return [_itemActions.Wire(item, message)];
    }

    /// <summary>
    /// 回放一段历史到独立缓冲：用一个不订阅用量的转录器实例装配，因此不会污染本轮/累计计数
    /// （累计口径由视图模型从会话本体恢复）。
    /// </summary>
    /// <param name="messages">历史</param>
    /// <param name="from">起始下标</param>
    /// <param name="to">结束下标（不含）</param>
    /// <param name="liveTail">
    /// 这一段是<b>还在长的尾巴</b>（外驱会话每次服务调用补渲染一段）而不是定格的历史。
    /// 此时：结果要能配回更早那批里的工具卡（调用与结果落在不同批），
    /// 且尚无结果的调用得继续转圈——按"历史里没有结果"收掉它就是谎报，
    /// 而下一批真把结果送来时卡片早已定格。
    /// </param>
    /// <returns>这一段产出的条目</returns>
    public List<ConversationItemBase> Build(IReadOnlyList<ChatMessage> messages, int from, int to,
        bool liveTail = false)
    {
        List<ConversationItemBase> buffer = new();
        CharacterData? sessionCharacter = _characterSource();
        CharacterData? speaker = sessionCharacter; //群流水里每条消息换一次发言人,工厂闭包取的是它
        ConversationTranscript replay = new(buffer, () => ConversationItemFactory.CreateAssistant(speaker),
            pathsSource: _pathsSource, renderedBefore: liveTail ? (IReadOnlyList<ConversationItemBase>)_sink.Items : null)
        {
            AutoCollapseThinking = _autoCollapseThinkingSource(),
        };
        // 回放时最近见过的时间戳。助手气泡的工厂给不出时间(它只造壳,拿不到源消息),
        // 默认填的是"现在"——重开会话时整段历史因此显示当前时刻。
        // 旧存档里框架产出的消息本就没有时间戳,那种回落到同一轮的用户消息,
        // 误差在一轮之内,总好过一个每次打开都变的假时间
        DateTimeOffset? lastKnown = null;

        for (int index = from; index < to; index++)
        {
            ChatMessage message = messages[index];
            lastKnown = message.CreatedAt ?? lastKnown;
            speaker = ChatMessageAnnotations.GroupSpeakerOf(message) is { } speakerId
                ? CharacterManager.Instance.GetCharacterData(speakerId)
                : sessionCharacter;
            // 渲染归属只有一份判据:哪些由内容流产出、哪些只能从历史来,
            // 实时流观察那条路问的是同一个函数(见 ConversationMessageOrigin)
            switch (ConversationMessageOrigin.KindOf(message))
            {
                // 交接文档要落盘也要渲染,但渲染成独立卡片而不是助手气泡
                case EHistoryItemKind.HandoffNote:
                {
                    HandoffItem handoff = new()
                    {
                        Message = HistoryHandoff.NoteBody(ChatMessageDisplay.TextOf(message)),
                        // 整理耗时与工具卡同一路呈现:落盘往返后读附加键,旧存档没有这个数就不显示
                        DurationText = ChatMessageAnnotations.TryReadHandoffDuration(message, out TimeSpan duration)
                            ? ToolCallItem.FormatDuration(duration)
                            : string.Empty,
                        // 清空记忆提示(/clear)与交接文档同一卡片形态,标题按注解值区分
                        IsClear = HistoryHandoff.IsClear(message),
                        SourceMessage = message,
                    };
                    handoff.SetIdentity(ConversationItemIdentity.ForMessage(message, EConversationItemKind.Handoff));
                    buffer.Add(handoff);
                    continue;
                }

                // 开场白是 assistant 消息(要供给模型,否则首轮又自我介绍一遍),但画成居中旁白
                case EHistoryItemKind.Narration:
                {
                    TextConversationItem narration = _itemActions.Wire(
                        ConversationItemFactory.CreateNarration(message), message);
                    if (lastKnown is { } narrationStamp)
                        narration.Timestamp = ConversationItemFactory.TimestampText(narrationStamp);
                    narration.SetIdentity(ConversationItemIdentity.ForMessage(message, EConversationItemKind.Narration));
                    buffer.Add(narration);
                    continue;
                }

                // 检索片段同样是「落盘但不是对话」:它的角色是 Tool,
                // 落进助手那一档会被当成工具结果去配对一个不存在的调用
                case EHistoryItemKind.Knowledge:
                {
                    ToolCallItem knowledgeCard = ConversationItemFactory.CreateKnowledgeCard(message.Text);
                    knowledgeCard.SourceMessage = message;
                    // 与实时那张同一口径：按内容建身份，两侧键相等就只留一张
                    knowledgeCard.SetIdentity(
                        ConversationItemIdentity.ForContent(message.Text, EConversationItemKind.Knowledge));
                    buffer.Add(knowledgeCard);
                    continue;
                }

                // 子会话的后续报告与子代理干活中的来信:角色是 User(要供给模型),但<b>不是用户说的话</b>——
                // 画成用户气泡等于把对方的话安到用户头上。借旁白那套呈现:居中、无头像无名字,
                // 表示"这条不归对话双方任何一方"。后台任务的结果同理
                case EHistoryItemKind.SubAgentReport:
                case EHistoryItemKind.BackgroundTaskReport:
                case EHistoryItemKind.SubAgentMessage:
                {
                    TextConversationItem reportItem = _itemActions.Wire(
                        ConversationItemFactory.CreateNarration(message), message);
                    if (lastKnown is { } reportStamp)
                        reportItem.Timestamp = ConversationItemFactory.TimestampText(reportStamp);
                    reportItem.SetIdentity(ConversationItemIdentity.ForMessage(message, EConversationItemKind.Narration));
                    buffer.Add(reportItem);
                    continue;
                }

                // 离席回执：只给人看的一段记录，不归对话双方任何一方
                case EHistoryItemKind.AwayReceipt:
                {
                    TextConversationItem receiptItem = ConversationItemFactory.CreateNarration(message);
                    if (GroupAwayReceipt.Of(message) is { } receipt)
                        receiptItem.Message = GroupAwayReceiptText.Format(receipt);
                    receiptItem.SetIdentity(ConversationItemIdentity.ForMessage(message, EConversationItemKind.Narration));
                    buffer.Add(_itemActions.Wire(receiptItem, message));
                    continue;
                }

                case EHistoryItemKind.UserInput:
                {
                    // 群投递一条拆成几只气泡，按序号区分（与流式侧同一口径）
                    IReadOnlyList<TextConversationItem> userItems = CreateUserItems(message);
                    for (int i = 0; i < userItems.Count; i++)
                    {
                        TextConversationItem userItem = userItems[i];
                        if (lastKnown is { } userStamp)
                            userItem.Timestamp = ConversationItemFactory.TimestampText(userStamp);
                        // 与流式侧同一口径：群投递里 speaker 为 null 的段画成旁白，
                        // 硬编码 Text 会让同一条消息流式侧 Narration、回放侧 Text，判重认不出。
                        userItem.SetIdentity(
                            ConversationItemIdentity.ForMessage(message, ConversationItemKinds.Of(userItem), i));
                        buffer.Add(userItem);
                    }

                    continue;
                }

                case EHistoryItemKind.StreamContents:
                    break; //落到下面交给转录器按内容装配

                default:
                    // 种类加了一项却没在这里表态。抛出来而不是默默画错:
                    // 静默的重复或缺失查起来要命,而这条路一跑就炸
                    throw new ArgumentOutOfRangeException(nameof(message),
                        $"Unhandled history item kind for message role '{message.Role}'.");
            }

            int before = buffer.Count;
            // 回放侧的消息边界：每条消息开一个新作用域，序号才不会跨消息累加
            replay.BeginMessageScope();
            // 加密思考：正文压根不存在，历史里也就没有对应内容，卡只能在这里补。
            // 插在本条消息的条目之前——思考发生在正文之前。
            // 证据要两样齐全：标记 + 密文。只有标记的老消息是旧判据（usage 计数）留下的，
            // 它一条思考内容都没有，按标记补卡就是凭空冒出一张「加密思考」卡（ADR 0100 修订）
            if (ChatMessageAnnotations.TryReadThinkingUnavailable(message, out _) &&
                ChatMessageAnnotations.HasEncryptedThinking(message))
                buffer.Insert(before, new ThinkingItem { IsContentUnavailable = true, IsDone = true });

            foreach (AIContent content in message.Contents)
            {
                replay.Apply(content);
            }

            replay.CloseSegment();

            // 本条消息产出的<b>每一个</b>条目都记下来源:删除是按「来源落在删除集合里」
            // 摘条目的,漏记的条目会在来源消失后成为删不掉的残留(思考卡、工具卡都没有
            // 自己的删除按钮)。消息级操作只挂在文本气泡上——只有它有那一行按钮。
            // 身份同时从临时换成正式：回放时消息就在手上，不需要等配对
            for (int i = before; i < buffer.Count; i++)
            {
                buffer[i].SourceMessage = message;
                if (buffer[i].Identity is { } identity)
                    buffer[i].SetIdentity(identity.Rebind(message));
                if (buffer[i] is not TextConversationItem textItem) continue;

                _itemActions.Wire(textItem, message);
                if (lastKnown is { } stamp) textItem.Timestamp = ConversationItemFactory.TimestampText(stamp);
            }

            // 回放定格：命中存档读存档（冻结真耗时），未命中只留字数——
            // 重建卡片的计时起点是打开会话那一刻，不定格就是统一 0.1s 的假耗时
            ThinkingItem.FreezeReplayItems(buffer.Skip(before).OfType<ThinkingItem>().ToList(), message);
            // 工具卡同理：耗时记在装着调用的那条消息上，正是此刻这条
            ToolCallItem.FreezeReplayItems(buffer.Skip(before).OfType<ToolCallItem>().ToList(), message);
        }

        // 调用与它的结果是两条消息,开窗分批完全可能把它们切在两批里:不越过批边界找一次,
        // 批尾那次调用就会被下面的收尾误判成「历史里没有这次调用的结果」(liveTail 那一批
        // to 就是历史末尾,这里是空操作)
        replay.ApplyLaterResults(messages, to);

        if (liveTail) replay.CloseSegment();
        else replay.FinalizeReplay(Loc.Text(LangKey.AgentToolCallUnfinished));

        return buffer;
    }
}
