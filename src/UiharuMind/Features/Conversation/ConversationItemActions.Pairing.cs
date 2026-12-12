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
using System.Linq;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Features.Conversation.Items;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 流式条目与历史的配对：把界面上来源还空着的文本气泡、思考卡、工具卡认回「它属于哪条消息」，
/// 顺带把临时身份换成正式身份。入口：<see cref="WireStreamed"/>（一轮结束或跑到一次落盘时调）。
///
/// <para>
/// 配不上的<b>不再猜</b>：返回值告诉对账「还没收干净」，轮末整窗重放、轮内先跳过补尾——
/// 猜过头的代价是同一段内容画两遍，猜漏的代价是按钮静默失效，两个都比「这一拍不补」坏。
/// </para>
/// </summary>
public sealed partial class ConversationItemActions
{
    /// <summary>
    /// 一轮结束后（或跑到一次落盘），历史已由提供器写入。
    /// 把界面上刚产出的、来源还没落到历史里的文本气泡按角色与历史尾部配对，使其也能被操作。
    ///
    /// 「已配对」的判据是<b>来源就在历史里</b>，不是「来源非空」：实时画出来的用户气泡
    /// 接的是发送时那个实例，而框架交给持久化的是重建的副本——只看非空会让它永远指着
    /// 一条不在历史里的消息，编辑/删除因此静默失效。
    /// <para>
    /// <b>返回值是配对是否收干净了</b>：猜不出归属的临时条目留在界面上，对账若照常补尾就会
    /// 画出第二条（旧的 dedup 靠内容认领兜住这条路径，新身份体系没有）。返回 false 让对账
    /// 在轮末走全量重放、轮内先跳过补尾——猜不出来就不再猜，也不许重复。
    /// </para>
    /// </summary>
    /// <param name="history">当前历史</param>
    /// <returns>尾部临时条目都已配上来源返回 true；还有没配上的返回 false</returns>
    public bool WireStreamed(IReadOnlyList<ChatMessage> history)
    {
        HashSet<ChatMessage> persisted = new(history, ReferenceEqualityComparer.Instance);
        int cursor = history.Count - 1;

        for (int i = _items.Count - 1; i >= 0 && cursor >= 0; i--)
        {
            if (_items[i] is not TextConversationItem item) continue;
            if (item.SourceMessage is { } source && persisted.Contains(source))
            {
                // 落盘的就是发送时那个实例时不会再走 Wire;记忆清单是开跑后才挂上它的(ADR 0076),在这里补显示
                if (item.IsUser && !ChatMessageAnnotations.IsGroupDelivery(source))
                    ConversationItemFactory.ApplyInjected(item, source);
                RebindIdentity(item, source); //身份也要定稿，否则尾部扫描会一直当它没画
                break; //再往前都是配好的
            }

            // 群投递一条拆成几只气泡（成员的在左、旁白居中），角色对不上 User，按角色配会配到别的消息上。
            // 按正文找落盘的那份，整组一起改指
            if (item.SourceMessage is { } stale && ChatMessageAnnotations.IsGroupDelivery(stale))
            {
                int landed = FindUserMessageByText(history, cursor, stale.Text);
                if (landed < 0) break;

                for (; i >= 0 && ReferenceEquals(_items[i].SourceMessage, stale); i--)
                {
                    Wire(_items[i], history[landed]);
                    CalibrateTimestamp(_items[i], history[landed]);
                    RebindIdentity(_items[i], history[landed]); //整组一起定稿
                }
                i++;
                cursor = landed - 1;
                continue;
            }

            // 只在角色一致时配对,不一致说明界面与历史的形状对不上,宁可不提供操作
            ChatRole expected = item.IsUser ? ChatRole.User : ChatRole.Assistant;
            int candidate = FindPairingCandidate(history, cursor, item, expected);
            if (candidate < 0) break;
            cursor = candidate;

            // 用户气泡再问一句「正文对得上吗」:形状对不上时宁可不接,接错了编辑/删除会改错消息。
            // 助手气泡不做这一道:正文是流式攒的,与落盘那份未必逐字相同
            if (item.IsUser &&
                !string.Equals(ChatMessageDisplay.TextOf(history[cursor]), item.Message,
                    StringComparison.Ordinal))
            {
                break;
            }

            Wire(item, history[cursor]);
            CalibrateTimestamp(item, history[cursor]);
            RebindIdentity(item, history[cursor]);
            cursor--;
        }

        AttachStreamedSources(history);
        _host.NotifyItemsWired();
        return AllStreamedItemsSettled(history);
    }

    /// <summary>
    /// 还有没有来源没落到这份历史里的文本/思考条目。
    ///
    /// <para>
    /// 不能只看 <c>Identity.IsFormal</c>：用户气泡发送时就有正式身份（消息创建即盖标识），
    /// 正文对不上时它照样停在一条不在历史里的来源上。判据因此是<b>来源标识在不在历史里</b>，
    /// 身份只是用来跳过错误卡、占位卡这些不对应消息的条目。
    /// </para>
    /// </summary>
    /// <param name="history">当前历史快照</param>
    private bool AllStreamedItemsSettled(IReadOnlyList<ChatMessage> history)
    {
        HashSet<string> ids = new(history.Select(ChatMessageIdentity.Ensure), StringComparer.Ordinal);
        foreach (ConversationItemBase item in _items)
        {
            if (item.Identity == null) continue;
            if (item is not TextConversationItem && item is not ThinkingItem) continue;
            if (item.SourceMessage is not { } source) return false;
            if (!ids.Contains(ChatMessageIdentity.Ensure(source))) return false;
        }

        return true;
    }

    /// <summary>
    /// 给条目接上来源消息，并把它的临时身份换成正式身份。
    /// 两件事总是一起做：来源与身份是同一个事实的两个面（它属于哪条消息）
    /// </summary>
    /// <param name="item">界面上的条目</param>
    /// <param name="message">配对到的历史消息</param>
    private void AttachSource(ConversationItemBase item, ChatMessage message)
    {
        item.SourceMessage = message;
        RebindIdentity(item, message);
    }

    /// <summary>
    /// 把条目的临时身份换成正式身份（消息已落盘、标识已知）。
    ///
    /// <para>
    /// 这是「猜」退场的地方：从前配对靠角色与段长猜，猜错两个方向就是两种 bug。
    /// 现在配对只解决「它属于哪条消息」，而身份里的序号与种类是条目自己的属性，
    /// 所以配对结果直接就是正式身份，不需要再猜。
    /// </para>
    /// </summary>
    /// <param name="item">界面上的条目</param>
    /// <param name="message">配对到的历史消息</param>
    private void RebindIdentity(ConversationItemBase item, ChatMessage message)
    {
        if (item.Identity is not { IsFormal: false }) return;
        _sink.Rebind(item, message);
    }

    /// <summary>
    /// 按落盘的那条消息校准气泡时间。流式产出的壳盖的是首块到达那一刻，
    /// 落盘（一次服务调用结束）才是这句话说完的时刻——长回复两边能差几分钟，
    /// 不校的话同一句话在自己窗口与群里显示成两个时间，相对顺序看着像交叉。
    /// </summary>
    /// <param name="item">待校准的气泡</param>
    /// <param name="source">配对到的历史消息</param>
    private static void CalibrateTimestamp(ConversationItemBase item, ChatMessage source)
    {
        if (source.CreatedAt is { } stamp)
            item.Timestamp = ConversationItemFactory.TimestampText(stamp);
    }

    private static int FindUserMessageByText(IReadOnlyList<ChatMessage> history, int cursor, string text)
    {
        for (int i = cursor; i >= 0; i--)
        {
            if (history[i].Role == ChatRole.User && string.Equals(history[i].Text, text, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 从 <paramref name="cursor"/> 起往前找能与这只气泡配对的历史消息。
    ///
    /// 助手气泡优先认“真有正文”的那条：纯思考收尾的消息也是 <c>Assistant</c>，
    /// 只看角色会一路摸到尾、把正文气泡指到一条没有正文的消息上——编辑会改错地方，
    /// 思考卡再按顺序也只能认到前一条，两边一交叉，对账接着就报分歧要求全量重放。
    /// 实在没有带正文的才回落到只看角色（形状已经对不上了，配上总比空着强）。
    /// 用户气泡不走这一道：它有正文比对兜底，角色一致即候选。
    /// </summary>
    /// <param name="history">当前历史</param>
    /// <param name="cursor">从这里（含）往前找</param>
    /// <param name="item">待配对的气泡</param>
    /// <param name="expected">期望的角色</param>
    /// <returns>配对消息的下标；找不到为 -1</returns>
    private static int FindPairingCandidate(IReadOnlyList<ChatMessage> history, int cursor,
        TextConversationItem item, ChatRole expected)
    {
        if (item.IsUser)
        {
            while (cursor >= 0 && history[cursor].Role != expected) cursor--;
            return cursor;
        }

        int fallback = -1;
        while (cursor >= 0)
        {
            if (history[cursor].Role == expected)
            {
                if (fallback < 0) fallback = cursor;
                if (HasText(history[cursor])) return cursor;
            }

            cursor--;
        }

        return fallback;
    }

    /// <summary>这条历史消息有没有能画成正文气泡的正文</summary>
    /// <param name="message">历史消息</param>
    /// <returns>有非空正文则为 true</returns>
    private static bool HasText(ChatMessage message)
    {
        foreach (TextContent text in message.Contents.OfType<TextContent>())
        {
            if (!string.IsNullOrWhiteSpace(text.Text)) return true;
        }

        return false;
    }

    /// <summary>
    /// 给流式产出的非文本条目补上来源消息。
    ///
    /// 删除是按「来源落在删除集合里」摘条目的，漏记来源的条目会在来源消失后
    /// 变成删不掉的残留（思考卡、工具卡都没有自己的删除按钮）。
    ///
    /// 工具卡按 <c>CallId</c> 精确回指发起它的那条消息；其余条目回落到紧随其后的
    /// 条目的来源。回落是猜的，但<b>猜错只会影响界面</b>——它顶多让一张卡片跟着
    /// 同一轮里相邻的消息一起消失，而历史侧删哪些由
    /// <see cref="HistoryEditRange"/> 按 CallId 独立算出，不受这里的归属影响。
    /// </summary>
    /// <param name="history">当前历史</param>
    private void AttachStreamedSources(IReadOnlyList<ChatMessage> history)
    {
        Dictionary<string, ChatMessage> callOwners = new();
        foreach (ChatMessage message in history)
        {
            foreach (FunctionCallContent call in message.Contents.OfType<FunctionCallContent>())
            {
                if (!string.IsNullOrEmpty(call.CallId)) callOwners[call.CallId] = message;
            }
        }

        // 倒着走:回落要读后一个条目的来源,它此时已经归属完毕
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            ConversationItemBase item = _items[i];
            if (item.SourceMessage != null) continue;

            if (item is ToolCallItem { CallId.Length: > 0 } card &&
                callOwners.TryGetValue(card.CallId!, out ChatMessage? owner))
            {
                item.SourceMessage = owner;
                RebindIdentity(item, owner);
                continue;
            }

            if (item is ThinkingItem) continue; //思考卡走下面的精确配对，不在这里猜

            if (i + 1 < _items.Count && _items[i + 1].SourceMessage is { } neighbour)
                AttachSource(item, neighbour);
        }

        PairStreamedThinking(history);
    }

    /// <summary>
    /// 给流式产出的思考卡补上来源消息。
    ///
    /// 文本气泡按角色配对、工具卡按 <c>CallId</c> 精确回指，思考卡两样都沾不上：
    /// 它不是气泡、也没有 <c>CallId</c>。原来只能“回落到后一条”，当一轮以纯思考收尾
    /// （有推理、无正文、无工具调用）时它正好是尾巴，后面没有可回落的条目，
    /// 来源永远是空——对账于是把它当成“没画”，按历史又追加一张，
    /// 同一段思考在界面上出现两次（实机踩到）。
    ///
    /// 三阶段认领，每一阶段都不许交叉（显示在前的卡只能认更早或同时的消息）：
    /// <list type="number">
    /// <item>先按<b>思考片段</b>的长度精确配对。直播缓冲与落盘文本逐字一致（规整只删空增量、合并碎片，
    /// 见 <c>ChatContentNormalizer</c>），长度对上就是同一段思考；一条消息可以有几段，候选就按片段列。</item>
    /// <item>剩下的按顺序配对（尽力而为）；实在没有位置了就跟最近认走的那条抱团——
    /// 同一条消息本来就会拆出多张卡（思考/正文交替），抱团与回放形状一致。</item>
    /// <item>历史里根本没有带推理的消息时（如取消打断的半截思考），沿用原来的回落：
    /// 隔壁条目的来源，至少保证卡片能跟着删。</item>
    /// </list>
    ///
    /// 长度与顺序打架时顺序优先：交叉的归属不仅删错轮次，还会让对账报出假分歧
    /// （错的两张卡在历史里一前一后）；顺序一致的误配顶多是隔壁两轮抱团，
    /// 删不错地方。配错的代价 ceiling 都是界面归属——历史侧删哪些由
    /// <see cref="HistoryEditRange"/> 独立算出（与工具卡的回落同口径）。
    /// </summary>
    /// <param name="history">当前历史</param>
    private void PairStreamedThinking(IReadOnlyList<ChatMessage> history)
    {
        List<ThinkingItem> unwired = new();
        int firstUnwiredAt = -1;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i] is not ThinkingItem thinking || thinking.SourceMessage != null) continue;
            if (firstUnwiredAt < 0) firstUnwiredAt = i;
            unwired.Add(thinking);
        }

        if (unwired.Count == 0) return;

        // 已认走的是<b>段</b>，而且得<b>按长度扣</b>：靠顺序兜底认上的卡（截断/取消的半截思考）
        // 长度跟哪一段都不等，按「占掉前 N 段」去扣必然扣错，把那一段白白留给后来的同长卡。
        // 扣不掉就什么都不扣——那张卡不是这条消息的段，不该替别人占位。
        // 代价（已知）：一张还在流、长度未长齐的卡扣不掉时，它那一段会被后到的「长度正好对上」的
        // 卡再认一次（一段两卡）——但那张才是齐的，让齐的赢比让碎片占位更接近真相
        Dictionary<ChatMessage, List<int>> claimedSegments = new(ReferenceEqualityComparer.Instance);
        foreach (ConversationItemBase item in _items)
        {
            if (item is not ThinkingItem thinking) continue;
            if (thinking.SourceMessage is not { } source) continue;
            // 没有正文的卡（加密思考）不占段位：它压根不是某段思考的载体
            if (thinking.IsContentUnavailable) continue;
            if (!claimedSegments.TryGetValue(source, out List<int>? lengths))
                claimedSegments[source] = lengths = new List<int>();
            lengths.Add(thinking.FullLength);
        }

        // 候选按<b>思考段</b>列：一张卡装的正是一段（思考与正文交替下发的模型一条消息能有好几段，
        // 每段一张卡）。按消息求和去比，这些卡永远对不上长度，只能全部掉进下面的顺序兜底，
        // 一路错位——卡的耗时与字数随后被盖成了前面几条消息的（实机：10 字的碎片顶着「7,901 字」）。
        // 段长的口径从 ThinkingSegments 取，与落盘的字数、渲染的卡同一处
        List<(ChatMessage Message, int Index, int Length)> candidates = new();
        for (int i = 0; i < history.Count; i++)
        {
            ChatMessage message = history[i];
            if (message.Role != ChatRole.Assistant) continue;

            List<int> segments = ThinkingSegments.LengthsOf(message);
            if (claimedSegments.TryGetValue(message, out List<int>? taken))
            {
                foreach (int used in taken)
                {
                    int at = segments.IndexOf(used);
                    if (at >= 0) segments.RemoveAt(at);
                }
            }

            foreach (int length in segments) candidates.Add((message, i, length));
        }

        // 这张卡上面最近一条已配对条目的历史下标。长度精确配对遇到多条同长候选时以它为准：
        // 长历史里同长度的思考不止一条（实测 444 条里 400 字的两处相隔两百多条），
        // 只取最早那条会把尾巴上这张卡认到旧消息上——真正那条于是仍算「没画」，
        // 补画又画一遍，同一段思考在界面上出现两次，对账随后还报「item #11 指向 #214」
        int frontier = LastDrawnIndexBefore(firstUnwiredAt, history);

        int assigned = -1; //已认走的最靠后的历史下标：之后的所有认领都不许越过它回头
        if (candidates.Count > 0)
        {
            foreach (ThinkingItem thinking in unwired)
            {
                int length = thinking.FullLength;
                // 先取不比 frontier 更早的那条；一条都没有（卡属于更早的重放段）才退回原口径
                int slot = candidates.FindIndex(x =>
                    x.Index >= assigned && x.Index >= frontier && x.Length == length);
                if (slot < 0)
                    slot = candidates.FindIndex(x => x.Index >= assigned && x.Length == length);
                if (slot < 0) continue;

                AttachSource(thinking, candidates[slot].Message);
                assigned = candidates[slot].Index;
                candidates.RemoveAt(slot);
            }

            foreach (ThinkingItem thinking in unwired)
            {
                if (thinking.SourceMessage != null) continue;
                int slot = candidates.FindIndex(x => x.Index >= assigned);
                if (slot < 0)
                {
                    if (assigned < 0) break;
                    AttachSource(thinking, history[assigned]);
                    continue;
                }

                AttachSource(thinking, candidates[slot].Message);
                assigned = candidates[slot].Index;
                candidates.RemoveAt(slot);
            }
        }

        // 前两阶段都没认出来：历史里没有可认的推理消息。沿用原来的回落，
        // 尾巴上后面没有条目时仍是空——老代码同样是空，没有退化。
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i] is not ThinkingItem thinking || thinking.SourceMessage != null) continue;
            if (i + 1 < _items.Count && _items[i + 1].SourceMessage is { } neighbour)
                AttachSource(thinking, neighbour);
        }
    }

    /// <summary>
    /// <paramref name="itemIndex"/> 之上最近一条已配对条目的历史下标；一条都没有为 -1。
    /// 流式思考卡永远长在尾巴上，认领的只能是它上面那条之后的推理消息——把这条边界交给长度配对做平局判定
    /// </summary>
    /// <param name="itemIndex">条目在界面集合里的下标</param>
    /// <param name="history">当前历史</param>
    /// <returns>历史下标；没有已配对条目为 -1</returns>
    private int LastDrawnIndexBefore(int itemIndex, IReadOnlyList<ChatMessage> history)
    {
        Dictionary<ChatMessage, int> order = new(history.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < history.Count; i++) order[history[i]] = i;

        for (int i = itemIndex - 1; i >= 0; i--)
        {
            if (_items[i].SourceMessage is { } source && order.TryGetValue(source, out int index)) return index;
        }

        return -1;
    }
}
