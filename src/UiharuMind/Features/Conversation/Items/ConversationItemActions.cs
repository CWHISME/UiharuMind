/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System;
using System.Threading.Tasks;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Composer;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.Features.Conversation.Items;

/// <summary>
/// 消息级操作要回头请视图模型做的事。
///
/// 提成接口而不是几个 <see cref="Func{TResult}"/>：这里已经有五件事，
/// 再散成五个委托，构造处会变成一串看不出谁是谁的 lambda。
/// </summary>
public interface IConversationItemActionHost
{
    /// <summary>当前会话;无会话为 null</summary>
    ChatSession? Session { get; }

    /// <summary>本轮是否正在跑(跑着的时候不接受重试)</summary>
    bool IsGenerating { get; }

    /// <summary>以某条历史消息为输入重跑一轮</summary>
    /// <param name="input">用户消息;null = 无输入续写(历史停在截断处,让模型接着生成)</param>
    void Rerun(ChatMessage? input);

    /// <summary>会话集合变化(分叉出了新会话)</summary>
    void NotifySessionsChanged();

    /// <summary>条目接线完毕——接线不触发集合事件，可重新生成的判据要手动刷</summary>
    void NotifyItemsWired();

    /// <summary>
    /// 历史里删掉了几条（删除、重试截断），删除之后调。开窗记的是下标，要跟着修正；
    /// 不开窗的宿主（测试替身）什么都不用做
    /// </summary>
    /// <param name="removedIndices">被删消息删除之前的下标</param>
    void NoteHistoryRemoved(IReadOnlyCollection<int> removedIndices)
    {
    }
}

/// <summary>
/// 气泡上那一行操作：编辑 / 删除 / 分叉 / 重试，以及「谁有资格显示它们」。
///
/// 这四个动作是<b>唯一会改写 <c>session.History</c> 并落盘的地方</b>，
/// 集中在一处才看得清「哪些操作会动存档」。
///
/// <para>
/// <b>入口</b>：<see cref="Wire"/> 给条目接上那四个动作（回放与实时共用）·
/// <see cref="Retry"/> 重试（命令与气泡按钮同一落点）·
/// 流式条目与历史的配对在 .Pairing.cs（<see cref="WireStreamed"/>）——它不是「操作」，是「认领归属」
/// </para>
/// </summary>
public sealed partial class ConversationItemActions
{
    private readonly ObservableCollection<ConversationItemBase> _items;
    private readonly ConversationItemSink _sink; //条目集合的唯一写入口（判重按身份）
    private readonly IConversationItemActionHost _host;
    private readonly IMessageService _messageService;

    /// <param name="items">界面条目集合(与视图模型共用同一个实例)</param>
    /// <param name="host">要回头请视图模型做的那几件事</param>
    /// <param name="messageService">删除与重试的确认弹窗</param>
    /// <param name="sink">条目集合的写入口（与 <paramref name="items"/> 是同一份集合）</param>
    public ConversationItemActions(ObservableCollection<ConversationItemBase> items,
        IConversationItemActionHost host, IMessageService messageService, ConversationItemSink sink)
    {
        _items = items;
        _sink = sink;
        _host = host;
        _messageService = messageService;
    }

    /// <summary>
    /// 给条目接上编辑/删除/分叉/重试。只有能定位回历史消息的条目才提供这些操作，
    /// 因此流式进行中的占位条目与框架注入的内容不会出现这些按钮。
    /// </summary>
    /// <param name="item">条目</param>
    /// <param name="source">来源消息</param>
    /// <returns>原条目，便于内联使用</returns>
    public T Wire<T>(T item, ChatMessage source) where T : ConversationItemBase
    {
        item.SourceMessage = source;
        // 记忆清单在开跑时才挂上(ADR 0076),实时气泡要到配上落盘那份时才折得进来。
        // 群投递拆成几只气泡,不往每只上都挂
        if (item is TextConversationItem { IsUser: true } user && !ChatMessageAnnotations.IsGroupDelivery(source))
            ConversationItemFactory.ApplyInjected(user, source);
        // 群发言送达即不可改(ADR 0046 决策 6):改群流水改不到已经交出去的那几份;
        // 成员会话在骨架里只读。两处都只留来源,不挂任何改写历史的动作
        if (_host.Session is { IsGroup: true } or { IsGroupMember: true }) return item;
        // 点名调用的气泡显示的是 /技能名 那一行,而消息正文是注入的技能全文;
        // 放开编辑会把正文改写成那一行,当场毁掉注入内容
        if (ChatMessageAnnotations.NamedSkillInputOf(source) == null) item.EditedCallback = OnEdited;
        item.DeleteCallback = OnDeleted;
        // 旁白(开场白)不给分叉:它是历史的第一条,"从这里分出去"就是新建一个会话
        if (!ChatMessageAnnotations.IsNarration(source)) item.BranchCallback = OnBranch;
        // 重试语义是"从这条输入起重新生成":用户消息以自己为锚,助手消息回落到它前面最近的用户输入;
        // 旁白(开场白/子代理报告)没有对应的提问,不给重试
        if (!ChatMessageAnnotations.IsNarration(source)
            && (source.Role == ChatRole.User || source.Role == ChatRole.Assistant))
        {
            item.RetryCallback = Retry;
        }
        return item;
    }

    private void OnEdited(ConversationItemBase item)
    {
        if (item.SourceMessage == null) return;

        // 就地改写 TextContent:ChatMessage.Text 是只读的(所有 TextContent 的拼接),
        // 且不能整体替换 Contents,否则会丢掉同一条消息里的图片
        TextContent? text = item.SourceMessage.Contents.OfType<TextContent>().FirstOrDefault();
        if (text != null) text.Text = item.Message;
        else item.SourceMessage.Contents.Add(new TextContent(item.Message));

        _host.Session?.Save();
    }

    private async Task OnDeleted(ConversationItemBase item)
    {
        ChatSession? session = _host.Session;
        if (session == null || item.SourceMessage == null) return;

        // 历史侧删哪些,由配对闭包算出:调用与结果成对进出,不可能留下悬空的一头。
        // 语义因此是"删掉这条消息,外加它绑着的工具往返"——不多不少,
        // 不会顺手吞掉后面那些配对完整、本可留下的执行痕迹。
        // 全程用同一份快照:解析与取下标之间历史可能被追加,两次读到的长度不必相同
        ChatMessage[] history = session.History.Snapshot();
        IReadOnlyList<ChatMessage> doomed = HistoryEditRange.ResolveDeletion(history, item.SourceMessage);
        if (doomed.Count == 0) return;

        // 界面侧不另算一套区间:凡来源落在同一个删除集合里的条目一起摘掉。
        // 两侧共用<b>同一个判据</b>,历史与界面因此不可能各删各的——
        // 一条消息拆出的多个气泡(正文被工具调用截断)、以及与正文同源的思考卡,
        // 都由这一条规则一并带走,不需要各自的特例
        HashSet<ChatMessage> doomedSet = new(doomed);
        List<ConversationItemBase> targets = _items
            .Where(x => x.SourceMessage != null && doomedSet.Contains(x.SourceMessage))
            .ToList();

        // 提示用<b>界面实际会删的条目数</b>——历史消息数与界面条目数不对应
        // (一条含思考+正文的消息 = 两个条目,一次工具往返两条历史 = 一张卡),报历史条数用户数不上
        string confirmText = targets.Count > 1
            ? string.Format(Loc.Text(LangKey.MessageDeleteTurnConfirmFormat), targets.Count)
            : Loc.Text(LangKey.MessageDeleteConfirm);
        if (!await _messageService.ConfirmAsync(confirmText)) return;

        // 删除集合在弹窗之前就算好了,但它装的是消息与条目的<b>实例</b>而不是下标——
        // 等待确认期间即便有新一轮落盘、追加了消息与条目,这里也不会误伤
        List<int> removedIndices = IndicesOf(history, doomedSet);
        session.History.RemoveAll(doomedSet.Contains);
        session.Save();
        // 走 sink 而非集合自带的 Discard：知识卡按内容建身份，不销账的话同内容再次检索出的
        // 卡会被判重静默挡掉（来源已经删了，界面却再也画不出这张卡）
        _sink.Discard(targets);
        _host.NoteHistoryRemoved(removedIndices);
    }

    private static List<int> IndicesOf(IReadOnlyList<ChatMessage> history, HashSet<ChatMessage> targets)
    {
        List<int> indices = new();
        for (int i = 0; i < history.Count; i++)
        {
            if (targets.Contains(history[i])) indices.Add(i);
        }

        return indices;
    }

    private void OnBranch(ConversationItemBase item)
    {
        ChatSession? session = _host.Session;
        if (session == null || item.SourceMessage == null) return;

        int index = session.History.IndexOf(item.SourceMessage);
        if (index < 0) return;

        ChatSession branch = SessionManager.Instance.DeepCopy(session);
        branch.SessionId = Guid.NewGuid().ToString("N");
        branch.Title = $"{session.Title} {Loc.Text(LangKey.ChatBranchSuffix)}";
        branch.CreatedAt = DateTimeOffset.Now;
        // 附件文件仍归原会话所有:两边都登记会导致删除任一方时打断另一方
        branch.OwnedAttachmentFiles.Clear();
        // 保留到该条消息为止。截断点后移到配对闭合处:分叉点常常正好落在一条
        // 「正文 + 工具调用」消息之后、它的结果之前,照原样截会让分出去的会话一开口就 400
        int keep = HistoryEditRange.ExpandKeptPrefix(branch.History, index + 1);
        branch.History.RemoveRange(keep, branch.History.Count - keep);
        // 预览图跟着保留下来的历史走:新会话是另一个房间,不复制过去投影就找不到文件,
        // 那条消息会静默降级成 [Image no longer available],前缀从那里起永久断
        SessionManager.Instance.CarrySessionFiles(session, branch);
        SessionManager.Instance.Add(branch);
        _host.NotifySessionsChanged();
    }

    /// <summary>
    /// 从某条消息起重新生成。也是「重新生成上一条」那个命令的落点。
    ///
    /// 用户消息以自己为锚:删掉它及之后,再以它为输入重跑一轮(提问本体由重跑写回)。
    /// 助手消息同样以自己为锚:删掉它及之后,历史停在它前面的内容,由无输入轮续写新回复——
    /// 不再回溯到它前面的提问重跑整轮(那样会把提问和更早的对话一起卷进去,
    /// 重试一条靠前的回复就退回到整个对话开头)。
    ///
    /// <b>两种消息都先弹确认</b>:重试就是删历史,删掉的那段不会自己回来——删一条也一样,
    /// 何况用户消息被删掉的那一轮里往往还连着工具往返与后续对话
    /// </summary>
    /// <param name="item">条目</param>
    public async Task Retry(ConversationItemBase item)
    {
        ChatSession? session = _host.Session;
        if (session == null || item.SourceMessage == null || _host.IsGenerating) return;

        int index = session.History.IndexOf(item.SourceMessage);
        if (index < 0) return;

        // 从这条消息起删(含它自己):重试 = 替换它及之后的内容
        int doomedCount = session.History.Count - index;
        string confirmText = string.Format(Loc.Text(LangKey.MessageRetryTurnConfirmFormat), doomedCount);
        if (!await _messageService.ConfirmAsync(confirmText)) return;

        // 弹窗期间历史可能被压缩、被别的窗口删短、也被别的写方追加：下标与删除必须一次完成。
        // 分三步的话，删短会让 RemoveRange 越界抛 ArgumentException，追加会让区间多吞别人刚写进去的消息。
        // 认的是消息实例，不是那个可能已经失效的数字
        if (!session.History.RemoveTailFrom(item.SourceMessage, out index, out doomedCount))
            return; //这条已经不在历史里了，无从重试

        ChatMessage input = item.SourceMessage;
        session.Save();
        // 停在旧消息那段时截到这里正好让窗口接回末尾,新一轮接着往末尾追加,不必整窗重放
        _host.NoteHistoryRemoved(Enumerable.Range(index, doomedCount).ToList());

        // 界面侧从<b>该条气泡</b>起删:用户与助手都以自己为锚,不需再前移到提问气泡
        int itemIndex = _items.IndexOf(item);
        // 必须走 sink：直接 DiscardRange 只摘条目不销身份，重建的用户气泡撞上同一死键会被
        // sink.Add 静默吞掉——用户重试后连自己的提问都看不见（实机确定路径）
        if (itemIndex >= 0) _sink.DiscardRange(itemIndex, _items.Count - itemIndex); //截断的这一段不再回来

        if (item.SourceMessage.Role == ChatRole.Assistant)
        {
            // 无输入续写:提问与更早的对话都留在历史里,模型基于它们直接生成新回复
            _host.Rerun(null);
        }
        else
        {
            // 用户消息:提问由这轮请求写回(与发送同一条路)。身份与发送那一格同一口径
            TextConversationItem bubble = Wire(ConversationItemFactory.CreateUser(
                ChatMessageDisplay.TextOf(input), input), input);
            bubble.SetIdentity(ConversationItemIdentity.ForMessage(input, EConversationItemKind.Text));
            _sink.Add(bubble);
            _host.Rerun(input);
        }
    }
}
