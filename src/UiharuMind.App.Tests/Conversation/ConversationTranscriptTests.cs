using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using System.Text.Json;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Shared.Utils.Tools;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;


/// <summary>
/// 转录器：AIContent 流 → 条目序列。这是流式渲染唯一的装配入口，
/// 以前埋在 1355 行的 ViewModel 里、只能靠实机验证。
/// </summary>
public class ConversationTranscriptTests
{
    private static (ConversationTranscript Transcript, List<ConversationItemBase> Items) Create(
        bool autoCollapseThinking = false, Action<string>? rememberShellPattern = null)
    {
        List<ConversationItemBase> items = new();
        // 与生产的 CreateAssistantItem() 一致：新气泡是「未完成」的，CloseSegment 才置为完成
        ConversationTranscript transcript = new(items, () => new TextConversationItem(false) { IsDone = false },
            rememberShellPattern)
        {
            AutoCollapseThinking = autoCollapseThinking,
        };
        return (transcript, items);
    }

    /// <summary>
    /// 流式期间 <c>Message</c> 是<b>节流</b>更新的（每个 token 都重设全文会带来一次
    /// 全量文本重排，成本随长度二次增长）。要读它的准确值必须先 <c>Flush</c>——
    /// 生产代码里由 <c>CloseSegment</c> 负责，收尾之前谁都不该拿它当同步真值。
    /// </summary>
    private static string FlushedMessage(ConversationItemBase item)
    {
        switch (item)
        {
            case TextConversationItem text:
                text.Flush();
                return text.Message;
            case ThinkingItem thinking:
                thinking.Flush();
                return thinking.Message;
            default:
                return item.Message;
        }
    }

    /// <summary>
    /// 扩展调用按内层那次画卡（ADR 0079）：工具名是原工具的、参数是命令自己的，CallId 不变——
    /// 生图缩略图、配音播放与结果回写都认它们
    /// </summary>
    [Fact]
    public void ExtensionCall_IsDrawnAsItsInnerCall()
    {
        var (transcript, items) = Create();

        transcript.Apply(new FunctionCallContent("c7", ExtensionCalls.CallName, new Dictionary<string, object?>
        {
            ["extension"] = "image",
            ["command"] = "generate",
            ["arguments"] = JsonSerializer.SerializeToElement(new { prompt = "a cat" }),
        }));
        transcript.Apply(new FunctionResultContent("c7", "Saved: $DRAFT/images/cat.png"));

        ToolCallItem card = Assert.IsType<ToolCallItem>(Assert.Single(items));
        Assert.Equal(ImageGenerationTool.ToolName, card.ToolName);
        Assert.Equal("c7", card.CallId);
        Assert.Contains("prompt: a cat", card.ArgumentsJson);
        Assert.Equal("image", card.IconName);
        Assert.False(card.IsRunning);
    }

    /// <summary>
    /// 这一发整段重来（断线重试、参数自愈）：上一发画出来的思考卡、气泡、半截工具卡都要摘掉。
    /// 重发的内容是<b>连着流进来</b>的，不摘就会拼成「同一段思考说两遍」，或者多出一张同样的卡，
    /// 而那一次调用根本不会执行（框架要等流走完才执行工具调用）
    /// </summary>
    [Fact]
    public void RestartMarker_DropsWhatTheFailedAttemptDrew()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("想到一半"));
        transcript.Apply(new TextContent("半句正文"));
        transcript.Apply(new FunctionCallContent("c1", "Read"));
        transcript.Apply(StreamRestartContent.Instance);

        Assert.Empty(items); // 旧尝试留下的东西一件都不该剩

        transcript.Apply(new TextReasoningContent("重新想过"));
        transcript.Apply(new TextContent("完整正文"));
        transcript.CloseSegment();

        Assert.Equal(2, items.Count);
        Assert.Equal("重新想过", FlushedMessage(items[0]));
        Assert.Equal("完整正文", FlushedMessage(items[1]));
    }

    /// <summary>
    /// 断流重发常常落在消息边界之后：上一发已收段（游标清零），此时重发仍要把上一发
    /// 画出来的思考卡/气泡摘掉。游标为 -1 时若拿当前末尾当起点，删除循环空转，旧卡残留。
    /// </summary>
    [Fact]
    public void RestartMarker_AfterMessageBoundary_DropsWhatTheSettledAttemptDrew()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("上一发想到的"));
        transcript.Apply(new TextContent("上一发的正文"));
        transcript.Apply(MessageBoundaryContent.Instance); //收段：本段游标清零
        Assert.Equal(2, items.Count); //先确认确实画出来了

        transcript.Apply(StreamRestartContent.Instance);

        Assert.Empty(items); //边界之后的重发照样要摘掉上一发的卡
    }

    /// <summary>
    /// 边界之后紧接着就会裁窗口（<c>ConversationViewModel.OnMessageBoundaryReached</c> 末尾
    /// 的 <c>TrimToBudget</c>），而裁剪是从头部摘条目、后面全部左移。撤销若按下标记账，
    /// 记下的位置下一拍就指错地方：长轮次（前台 120 条、后台 10 条上限）几乎每次边界都裁，
    /// 那条路上重发等于一条都删不掉，上一发的思考卡留在界面上、新发再画一张。
    /// </summary>
    [Fact]
    public void RestartMarker_AfterWindowTrimBetweenBoundaryAndRestart_StillDropsTheFailedAttempt()
    {
        var (transcript, items) = Create();
        // 长轮次：段之前已经堆了一批更早的条目
        for (int i = 0; i < 5; i++) items.Add(new TextConversationItem(true) { Message = $"早 {i}" });

        transcript.Apply(new TextReasoningContent("上一发想到的"));
        transcript.Apply(new TextContent("上一发的正文"));
        transcript.Apply(MessageBoundaryContent.Instance);
        Assert.Equal(7, items.Count);

        // 边界回调末尾的裁剪：从头部摘 5 条，思考卡与气泡的下标因此各左移 5
        items.RemoveRange(0, 5);

        transcript.Apply(StreamRestartContent.Instance);

        Assert.Empty(items); //按段键撤销，位置变了也照删
    }

    /// <summary>
    /// 审批卡与错误提示<b>没有身份</b>（不对应任何历史消息，刻意不参与判重），撤销不能只按身份认，
    /// 否则一张点不到的审批卡会留在界面上——那一轮永远等不到回应。
    /// </summary>
    [Fact]
    public void RestartMarker_DropsTheApprovalCardOfTheFailedAttempt()
    {
        var (transcript, items) = Create();

        transcript.Apply(new ToolApprovalRequestContent("c1", new FunctionCallContent("c1", "Shell", null)));
        Assert.Single(items.OfType<ApprovalRequestItem>());

        transcript.Apply(StreamRestartContent.Instance);

        Assert.Empty(items); //那一发不会执行，卡片留着只会等一个永远不来的回应
    }

    /// <summary>
    /// 边界之后的重发只撤销「还没落盘」的半成品。上一发若已配对成正式身份（等于已提交
    /// 历史），那条卡片必须留着——删了界面缺卡，而 FindMissingTailStart 从尾部扫到已画
    /// 消息就停，补画也补不回来。
    /// </summary>
    [Fact]
    public void RestartMarker_KeepsAlreadySettledItemsWithFormalIdentity()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("上一发落盘的思考"));
        transcript.Apply(MessageBoundaryContent.Instance);
        ThinkingItem thinking = Assert.Single(items.OfType<ThinkingItem>());
        // 模拟落盘配对：身份换成正式（IsFormal=true）
        ChatMessage persisted = new(ChatRole.Assistant, "已落盘");
        thinking.SetIdentity(ConversationItemIdentity.ForMessage(persisted, EConversationItemKind.Thinking));

        transcript.Apply(StreamRestartContent.Instance);

        Assert.Single(items.OfType<ThinkingItem>()); //已提交的卡片没被重发摘掉
    }

    /// <summary>
    /// 切会话复用转录器：Reset 必须把「本段还开着」这个状态关掉，否则新会话的条目若带着
    /// 同一个段键（界面集合重建后可能是任意对象），一次没画任何内容的重发会拿旧段键
    /// 当撤销依据，误删新会话的条目。
    /// </summary>
    [Fact]
    public void Reset_ClosesSegment_SoRestartCannotDropNewSessionItems()
    {
        var (transcript, items) = Create();

        // 旧会话留下一段
        transcript.Apply(new TextReasoningContent("旧会话"));
        transcript.Apply(MessageBoundaryContent.Instance);
        string oldKey = Assert.Single(items).StreamSegmentKey!;
        transcript.Reset();
        items.Clear(); //调用方 ClearStreamState 会 DiscardAll，这里照做

        // 新会话：渲染出若干条（直接塞进落点，模拟历史回放）。段键沿用旧的——
        // 撤销只认段键，Reset 不把「本段还开着」关掉的话，这批条目就会被当成这一发的半成品
        // （用助手气泡：用户气泡本来就会被撤销跳过，测不出状态清没清）
        for (int i = 1; i <= 3; i++)
            items.Add(new TextConversationItem(false) { Message = $"新会话第 {i} 条", StreamSegmentKey = oldKey });

        // 第一发还没画出任何内容就重发。若本段没被 Reset 关掉，重发会去撤销
        // 那一批（它们此刻属于新会话），把这三条当成这一发的半成品删掉。
        transcript.Apply(StreamRestartContent.Instance);

        Assert.Equal(3, items.Count); //新会话条目一条不少
    }

    /// <summary>
    /// 重发只撤销<b>本段</b>。这一发一个字都没画就失败重发时，界面上属于它的是空的——
    /// 上一段是上一发的产物（已经结束、多半已落盘），撤它等于把别人那一发的内容抹掉。
    /// </summary>
    [Fact]
    public void RestartBeforeAnyContent_KeepsThePreviousCallsItems()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("上一发的思考")); //上一发画的，还没配对
        transcript.Apply(ServiceCallStartedContent.Instance); //新的一发开始
        transcript.Apply(StreamRestartContent.Instance); //这一发一个字没画就重发

        Assert.Single(items); //上一发的卡留着
    }

    /// <summary>中途插话的用户气泡不属于这一发，重发不能把它一起摘掉</summary>
    [Fact]
    public void RestartMarker_KeepsTheUsersOwnBubble()
    {
        List<ConversationItemBase> items = new();
        ConversationTranscript transcript = new(items,
            () => new TextConversationItem(false) { IsDone = false },
            createUserItems: message => [new TextConversationItem(true) { Message = message.Text, SourceMessage = message }]);

        ChatMessage interjection = new(ChatRole.User, "插一句");
        transcript.Apply(new TextReasoningContent("想到一半"));
        transcript.Apply(new UserMessageContent(interjection));
        transcript.Apply(StreamRestartContent.Instance);

        TextConversationItem bubble = Assert.IsType<TextConversationItem>(Assert.Single(items));
        Assert.True(bubble.IsUser);
        Assert.Equal("插一句", FlushedMessage(bubble));
    }

    /// <summary>
    /// 群里的投递会拆成几个成员气泡，<c>IsUser</c> 为 false——只按 IsUser 跳过会把它们当成
    /// 这一发的产物删掉。判据得是来源消息的角色
    /// </summary>
    [Fact]
    public void RestartMarker_KeepsGroupDeliveryBubbles()
    {
        List<ConversationItemBase> items = new();
        ConversationTranscript transcript = new(items,
            () => new TextConversationItem(false) { IsDone = false },
            // 成员气泡：来自用户消息，但 IsUser 为 false
            createUserItems: message => [new TextConversationItem(false) { Message = message.Text, SourceMessage = message }]);

        transcript.Apply(new TextReasoningContent("想到一半"));
        transcript.Apply(new UserMessageContent(new ChatMessage(ChatRole.User, "群里插一句")));
        transcript.Apply(StreamRestartContent.Instance);

        TextConversationItem bubble = Assert.IsType<TextConversationItem>(Assert.Single(items));
        Assert.False(bubble.IsUser);
        Assert.Equal("群里插一句", FlushedMessage(bubble));
    }

    /// <summary>
    /// 判据不能放宽成「带来源消息就保留」：段内由助手消息画出的条目仍属于这一发，照样摘掉
    /// </summary>
    [Fact]
    public void RestartMarker_DiscardsItemsDrawnFromAssistantMessages()
    {
        List<ConversationItemBase> items = new();
        ChatMessage earlier = new(ChatRole.Assistant, "上一轮的助手消息");
        ConversationTranscript transcript = new(items,
            () => new TextConversationItem(false) { IsDone = false, SourceMessage = earlier });

        transcript.Apply(new TextContent("这一发的正文"));
        Assert.Single(items); //先确认气泡真的建出来了，否则下面的 Empty 是空断言

        transcript.Apply(StreamRestartContent.Instance);

        Assert.Empty(items);
    }

    [Fact]
    public void TextDeltas_AccumulateIntoOneBubble()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("你"));
        transcript.Apply(new TextContent("好"));
        transcript.Apply(new TextContent("世界"));

        ConversationItemBase item = Assert.Single(items);
        TextConversationItem text = Assert.IsType<TextConversationItem>(item);
        Assert.Equal("你好世界", FlushedMessage(text));
        Assert.False(text.IsDone); //未收尾
    }

    [Fact]
    public void CloseSegment_MarksBubbleDone_AndStartsNewOneAfterwards()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("第一段"));
        transcript.CloseSegment();
        transcript.Apply(new TextContent("第二段"));

        Assert.Equal(2, items.Count);
        Assert.True(((TextConversationItem)items[0]).IsDone);
        Assert.Equal("第一段", FlushedMessage(items[0]));
        Assert.Equal("第二段", FlushedMessage(items[1]));
    }

    //================= 执行者给出的边界 =================

    /// <summary>
    /// 一轮之内两次服务调用的正文在流里是<b>连着</b>的（插话之后那次调用正是"文本接文本"），
    /// 靠工具调用或 think/text 切换猜不出边界。
    ///
    /// 分段靠的是「新一发开始」——它由执行者在<b>发请求前同步</b>给出，从不等迟到；
    /// 落盘边界不行：实测它会晚于下一次调用首帧十几秒，照它分段会把这一发的内容劈开。
    /// </summary>
    [Fact]
    public void ServiceCallStarted_SplitsConsecutiveTextIntoTwoBubbles()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("第一次调用的回复"));
        transcript.Apply(ServiceCallStartedContent.Instance);
        transcript.Apply(new TextContent("第二次调用的回复"));

        Assert.Equal(2, items.Count);
        Assert.True(((TextConversationItem)items[0]).IsDone);
        Assert.Equal("第一次调用的回复", FlushedMessage(items[0]));
        Assert.Equal("第二次调用的回复", FlushedMessage(items[1]));
    }

    /// <summary>
    /// 落盘边界<b>迟到</b>时（落的是上一发的消息）不能拿它收这一发的段：收了就是把同一段内容
    /// 劈成两份——加密思考的占位卡先被收掉，明文到达时再开一张，界面上两张思考卡。
    /// </summary>
    [Fact]
    public void LateMessageBoundary_DoesNotSplitTheThinkingCard()
    {
        var (transcript, items) = Create();

        transcript.Apply(EncryptedReasoningContent.Instance); //这一发的占位卡
        transcript.Apply(MessageBoundaryContent.Instance); //上一发的边界，迟到
        transcript.Apply(new TextReasoningContent("明文思考")); //这一发真正的思考

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.False(card.IsContentUnavailable); //就地转正，没有多出第二张
        Assert.Equal(0, card.Identity?.ContentOrdinal);
    }

    /// <summary>正文同理：迟到的边界不能把一条消息的正文断成两个气泡</summary>
    [Fact]
    public void LateMessageBoundary_DoesNotSplitTheTextBubble()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("前半句"));
        transcript.Apply(MessageBoundaryContent.Instance); //上一发的边界，迟到
        transcript.Apply(new TextContent("后半句"));

        TextConversationItem bubble = Assert.Single(items.OfType<TextConversationItem>());
        Assert.Equal("前半句后半句", FlushedMessage(bubble));
    }

    /// <summary>
    /// 框架给出结构化思考后，正文里引用的标签不能把回答切成「思考卡 + 正文 + 思考卡」。
    /// 这是模型讨论标签解析器时被自己的引用切碎的实机形状。
    /// </summary>
    [Fact]
    public void StructuredReasoningThenQuotedTagInBody_StaysOneBubble()
    {
        var (transcript, items) = Create();
        const string body = "<think> 与 </think> 都是引用，回答继续";

        transcript.Apply(new TextReasoningContent("先想"));
        transcript.Apply(new TextContent(body));
        transcript.Apply(MessageBoundaryContent.Instance);

        Assert.Equal(2, items.Count);
        Assert.Equal("先想", Assert.IsType<ThinkingItem>(items[0]).CurrentText);
        Assert.Equal(body, FlushedMessage(items[1]));
    }

    /// <summary>
    /// 上游把推理流切进 TextContent 时按框架类型显示：续句留在正文气泡，内容不丢。
    /// 猜「这是不是思考续段」会把整段回答（实机：一份总结报告）折叠进思考卡。
    /// </summary>
    [Fact]
    public void MislabeledReasoningTail_StaysVisibleAsBody()
    {
        var (transcript, items) = Create();
        const string head = "考虑一段文本 \"hello ";
        const string tail = "\". Streaming: 后续分析仍然是推理的一部分";

        transcript.Apply(new TextReasoningContent(head));
        transcript.Apply(new TextContent(tail));
        transcript.Apply(MessageBoundaryContent.Instance);

        Assert.Equal(2, items.Count);
        Assert.Equal(head, Assert.IsType<ThinkingItem>(items[0]).CurrentText);
        Assert.Equal(tail, FlushedMessage(items[1]));
    }

    /// <summary>正常的短进度说明是正文，不该被任何启发式吞进思考卡</summary>
    [Fact]
    public void NormalProgressNote_StaysABubble()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("先想清楚"));
        transcript.Apply(new TextContent("我先看下项目规矩，再去找相关代码"));
        transcript.Apply(MessageBoundaryContent.Instance);

        Assert.Equal(2, items.Count);
        Assert.Equal("先想清楚", Assert.IsType<ThinkingItem>(items[0]).CurrentText);
        Assert.Equal("我先看下项目规矩，再去找相关代码", FlushedMessage(items[1]));
    }

    /// <summary>
    /// 同一串内容，界面画出的思考卡字数必须等于存档侧的思考段字数。
    /// 两侧共用 ThinkingBoundary，任何一处自立规则都会让耗时认领静默失配。
    /// </summary>
    [Fact]
    public void RenderedThinkingLength_MatchesArchivedSegments()
    {
        var (transcript, items) = Create();
        transcript.Apply(new TextReasoningContent("先想清楚"));
        transcript.Apply(new TextContent("<think> 与 </think> 都是引用，回答继续"));
        transcript.Apply(MessageBoundaryContent.Instance);
        transcript.Apply(new TextReasoningContent("再想"));
        transcript.Apply(new TextContent("最终结论"));
        transcript.CloseSegment();

        // 落盘信号不进历史：两次服务调用在历史里是两条消息
        long archived = ThinkingSegments.TotalLengthOf(new ChatMessage(ChatRole.Assistant,
                        [
                            new TextReasoningContent("先想清楚"),
                            new TextContent("<think> 与 </think> 都是引用，回答继续"),
                        ]))
                        + ThinkingSegments.TotalLengthOf(new ChatMessage(ChatRole.Assistant,
                        [
                            new TextReasoningContent("再想"),
                            new TextContent("最终结论"),
                        ]));

        long rendered = 0;
        int cards = 0;
        foreach (ConversationItemBase item in items)
        {
            if (item is not ThinkingItem thinking) continue;
            rendered += thinking.CurrentText.Length;
            cards++;
        }

        Assert.Equal(archived, rendered);
        Assert.Equal(2, cards);
    }

    /// <summary>新的一发开始后内联标签重新算数：跨发、换模型都不该残留上一发的开关</summary>
    [Fact]
    public void ServiceCallStarted_ReenablesInlineTagsAcrossCalls()
    {
        var (transcript, items) = Create();
        transcript.Apply(new TextReasoningContent("先想"));
        transcript.Apply(new TextContent("<think> 是引用"));
        transcript.Apply(MessageBoundaryContent.Instance);
        transcript.Apply(ServiceCallStartedContent.Instance);
        transcript.Apply(new TextContent("<think>本地推理</think>结论"));

        Assert.Equal(4, items.Count);
        Assert.Equal("先想", Assert.IsType<ThinkingItem>(items[0]).CurrentText);
        Assert.Equal("<think> 是引用", FlushedMessage(items[1]));
        Assert.Equal("本地推理", Assert.IsType<ThinkingItem>(items[2]).CurrentText);
        Assert.Equal("结论", FlushedMessage(items[3]));
    }

    private static (ConversationTranscript Transcript, List<ConversationItemBase> Items) CreateWithUserFactory(
        IReadOnlyList<ConversationItemBase>? renderedBefore = null)
    {
        List<ConversationItemBase> items = new();
        ConversationTranscript transcript = new(items, () => new TextConversationItem(false) { IsDone = false },
            renderedBefore: renderedBefore,
            createUserItems: message => [new TextConversationItem(true) { Message = message.Text, SourceMessage = message }]);
        return (transcript, items);
    }

    /// <summary>被消费的用户消息画在<b>此刻</b>的位置：前面的回复收段，后面的回复另起气泡</summary>
    [Fact]
    public void UserMessage_IsRenderedWhereItWasConsumed()
    {
        var (transcript, items) = CreateWithUserFactory();
        ChatMessage interjection = new(ChatRole.User, "666");

        transcript.Apply(new TextContent("先答一半"));
        transcript.Apply(new UserMessageContent(interjection, isInterjection: true));
        transcript.Apply(new TextContent("再答插话"));

        Assert.Equal(3, items.Count);
        Assert.True(((TextConversationItem)items[0]).IsDone);
        TextConversationItem user = Assert.IsType<TextConversationItem>(items[1]);
        Assert.True(user.IsUser);
        Assert.Same(interjection, user.SourceMessage);
        Assert.Equal("再答插话", FlushedMessage(items[2]));
    }

    /// <summary>
    /// 发送方那一格发送时已经画过同一个实例（乐观显示），流里再来一次不能画第二遍。
    /// 按<b>引用</b>认，不按正文——正文相同的两句是两条消息。
    /// </summary>
    [Fact]
    public void UserMessage_AlreadyShownForTheSameInstance_IsNotDrawnTwice()
    {
        var (transcript, items) = CreateWithUserFactory();
        ChatMessage prompt = new(ChatRole.User, "开工");
        ChatMessage sameTextOtherMessage = new(ChatRole.User, "开工");
        items.Add(new TextConversationItem(true) { Message = "开工", SourceMessage = prompt });

        transcript.Apply(new UserMessageContent(prompt));
        transcript.Apply(new UserMessageContent(sameTextOtherMessage));

        Assert.Equal(2, items.Count);
        Assert.Same(sameTextOtherMessage, items[1].SourceMessage);
    }

    [Fact]
    public void UserMessage_ShownInAnEarlierBatch_IsRecognisedThroughRenderedBefore()
    {
        ChatMessage prompt = new(ChatRole.User, "开工");
        List<ConversationItemBase> earlier = [new TextConversationItem(true) { Message = "开工", SourceMessage = prompt }];
        var (transcript, items) = CreateWithUserFactory(earlier);

        transcript.Apply(new UserMessageContent(prompt));

        Assert.Empty(items);
    }

    [Fact]
    public void UserMessage_WithoutAFactory_IsIgnored()
    {
        var (transcript, items) = Create();

        transcript.Apply(new UserMessageContent(new ChatMessage(ChatRole.User, "开工")));

        Assert.Empty(items);
    }

    [Fact]
    public void EmptyText_ProducesNothing()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent(string.Empty));

        Assert.Empty(items);
    }

    [Fact]
    public void ReasoningContent_BecomesThinkingItem_ExpandedWhileStreaming()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("先想一下"));

        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));
        Assert.True(thinking.IsExpanded);
        Assert.False(thinking.IsDone); //流式中：高度未定型，不能被当占位卸载

        transcript.CloseSegment();

        Assert.True(thinking.IsDone);
    }

    [Fact]
    public void ThinkingItem_Flush_PublishesDurationAndCharCountStats()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("推理内容"));
        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));

        // 流式进行中统计标签不该先行出现(节拍泵没跑,标题栏保持干净)
        Assert.Equal(string.Empty, thinking.StatsText);

        transcript.CloseSegment();

        Assert.Equal("推理内容", FlushedMessage(thinking));
        Assert.False(string.IsNullOrEmpty(thinking.StatsText));
    }

    /// <summary>
    /// 截断预览锚在头部而不是尾部：起点钉在 0、内容不变，卡片高度才不随节拍跳。
    /// 截断时标记 IsPreviewTruncated，卡片上据此显示「查看全文」按钮。
    /// </summary>
    [Fact]
    public void ThinkingItem_TruncatedPreview_AnchorsHeadAndFlagsButton()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent(new string('思', 2000)));
        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));

        ((IStreamFlushTarget)thinking).FlushForDisplay();

        Assert.True(thinking.IsPreviewTruncated);
        Assert.StartsWith("思", thinking.Message); //头部锚定
        Assert.Contains("…", thinking.Message); //截断提示

        transcript.CloseSegment();

        // 收尾也走同一套截断:超限仍保留「查看全文」入口,Message 是截断预览而非全文
        Assert.True(thinking.IsPreviewTruncated);
        Assert.StartsWith("思", thinking.Message);
        Assert.Contains("…", thinking.Message);
    }

    /// <summary>订阅返回订阅时刻的全量快照，后续增量走回调</summary>
    [Fact]
    public void SubscribeContent_ReturnsSnapshotAndPushesDeltas()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("开头"));
        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));

        var received = new List<string>();
        string snapshot = thinking.SubscribeContent(received.Add);
        Assert.Equal("开头", snapshot);

        transcript.Apply(new TextReasoningContent("中间"));
        transcript.Apply(new TextReasoningContent("结尾"));
        transcript.CloseSegment(); //收尾 Flush,把订阅后的增量一次性推给订阅者

        Assert.Equal("中间结尾", string.Concat(received));
    }

    /// <summary>多个订阅者各记各的游标,后开的窗口不干扰先开的</summary>
    [Fact]
    public void SubscribeContent_MultipleSubscribers_EachGetsOwnDelta()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("一"));
        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));

        var first = new List<string>();
        thinking.SubscribeContent(first.Add);

        transcript.Apply(new TextReasoningContent("二"));

        var second = new List<string>();
        thinking.SubscribeContent(second.Add);

        transcript.CloseSegment();

        // first 游标停在「一」之后,只该拿到「二」;second 订阅时「二」已在快照之外,
        // 但订阅后没有新内容,所以拿不到任何增量
        Assert.Equal("二", string.Concat(first));
        Assert.Equal(string.Empty, string.Concat(second));
    }

    /// <summary>退订后不再收到增量</summary>
    [Fact]
    public void UnsubscribeContent_StopsDeliveries()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("一"));
        ThinkingItem thinking = Assert.IsType<ThinkingItem>(Assert.Single(items));

        var received = new List<string>();
        thinking.SubscribeContent(received.Add);
        thinking.UnsubscribeContent(received.Add);

        transcript.Apply(new TextReasoningContent("二"));
        transcript.CloseSegment();

        Assert.Empty(received);
    }

    [Fact]
    public void ThinkingItem_CollapsesOnCloseWhenAutoCollapseOn()
    {
        var (transcript, items) = Create(autoCollapseThinking: true);

        transcript.Apply(new TextReasoningContent("想"));
        transcript.CloseSegment();

        Assert.False(((ThinkingItem)items[0]).IsExpanded);
    }

    [Fact]
    public void ThinkingItem_StaysExpandedWhenAutoCollapseOff()
    {
        var (transcript, items) = Create(autoCollapseThinking: false);

        transcript.Apply(new TextReasoningContent("想"));
        transcript.CloseSegment();

        Assert.True(((ThinkingItem)items[0]).IsExpanded);
    }

    /// <summary>
    /// 本地/部分远程模型把 &lt;think&gt; 混在正文流里，必须分离成独立的思考条目，
    /// 不能当正文渲染。
    /// </summary>
    [Fact]
    public void InlineThinkTag_SplitsIntoThinkingAndText()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("<think>推理过程</think>正式回答"));
        transcript.CloseSegment();

        Assert.Equal(2, items.Count);
        Assert.IsType<ThinkingItem>(items[0]);
        Assert.Equal("推理过程", FlushedMessage(items[0]));
        Assert.Equal("正式回答", FlushedMessage(items[1]));
    }

    [Fact]
    public void InlineThinkTag_SplitAcrossDeltas()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("<thi"));
        transcript.Apply(new TextContent("nk>分段推"));
        transcript.Apply(new TextContent("理</thi"));
        transcript.Apply(new TextContent("nk>答案"));
        transcript.CloseSegment();

        Assert.Equal("分段推理", FlushedMessage(items[0]));
        Assert.Equal("答案", FlushedMessage(items[1]));
    }

    /// <summary>
    /// 回答里引用了 &lt;think&gt;（实机事故的形状）：一旦有正文上屏，后面的标签按字面量，
    /// 不能被当成开标签把后半个回答吞进思考卡——从前一条 5620 字的回答会被切成两块，
    /// 后 4784 字顶着「思考」显示。
    /// </summary>
    [Fact]
    public void QuotedThinkTagInAnswer_DoesNotSplitTheBubble()
    {
        var (transcript, items) = Create();
        const string answer = "实测（400 条 <think> 混排：1.7 ms）";

        transcript.Apply(new TextContent(answer));
        transcript.CloseSegment();

        ConversationItemBase single = Assert.Single(items);
        Assert.IsType<TextConversationItem>(single);
        Assert.Equal(answer, FlushedMessage(single));
    }

    /// <summary>
    /// 段边界之后（这里是一次工具调用）下一条消息开头的 &lt;think&gt; 仍然算标签：
    /// 「只在段首认」不能把本地模型带工具的那条路一起关死。
    /// </summary>
    [Fact]
    public void InlineThinkTagAfterToolCall_IsStillRecognized()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("先查一下"));
        transcript.Apply(new FunctionCallContent("call-1", "Shell", null));
        transcript.Apply(new FunctionResultContent("call-1", "结果"));
        transcript.Apply(new TextContent("<think>再想</think>结论"));
        transcript.CloseSegment();

        ThinkingItem thinking = Assert.Single(items.OfType<ThinkingItem>());
        Assert.Equal("再想", FlushedMessage(thinking));
        Assert.Equal("结论", FlushedMessage(items[^1]));
    }

    /// <summary>
    /// 思考段与正文段互斥。条目按到达顺序进集合，正在流的那条气泡排在后来的思考卡<b>前面</b>
    /// ——不收尾的话，思考之后的正文会续进那条气泡里，界面上就成了「回答在思考过程上面」，
    /// 而历史里它们是两条消息，重开会话立刻对不上（子会话窗口那个「实时看是一坨、
    /// 重开就分开了」正是它）。
    /// </summary>
    [Fact]
    public void TextAfterThinking_StartsANewBubble()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("第一段回答"));
        transcript.Apply(new TextReasoningContent("再想想"));
        transcript.Apply(new TextContent("第二段回答"));
        transcript.CloseSegment();

        Assert.Equal(3, items.Count);
        Assert.Equal("第一段回答", FlushedMessage(items[0]));
        Assert.IsType<ThinkingItem>(items[1]);
        Assert.Equal("第二段回答", FlushedMessage(items[2]));
        Assert.True(((TextConversationItem)items[0]).IsDone); //上一段已经收尾,不会再往里追加
    }

    /// <summary>
    /// 反向同理：正文开始就把思考段收掉，否则之后的推理会续进正文<b>上面</b>那张思考卡
    /// </summary>
    [Fact]
    public void ThinkingAfterText_StartsANewThinkingCard()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextReasoningContent("先想"));
        transcript.Apply(new TextContent("说一句"));
        transcript.Apply(new TextReasoningContent("再想"));
        transcript.CloseSegment();

        Assert.Equal(3, items.Count);
        Assert.Equal("先想", FlushedMessage(items[0]));
        Assert.Equal("说一句", FlushedMessage(items[1]));
        Assert.Equal("再想", FlushedMessage(items[2]));
    }

    [Fact]
    public void FunctionCall_BecomesToolCallItem_AndClosesCurrentSegment()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("调用前的话"));
        transcript.Apply(new FunctionCallContent("call-1", "read_file",
            new Dictionary<string, object?> { ["path"] = "a.txt" }));

        Assert.Equal(2, items.Count);
        Assert.True(((TextConversationItem)items[0]).IsDone); //工具调用会收尾正文段
        ToolCallItem call = Assert.IsType<ToolCallItem>(items[1]);
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("read_file", call.ToolName);
        Assert.True(call.IsRunning);
        Assert.Contains("path: a.txt", call.ArgumentsJson);
    }

    [Fact]
    public void WhitespaceTextBeforeToolCall_LeavesNoEmptyBubble()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("\n\n"));
        transcript.Apply(new FunctionCallContent("call-1", "read_file",
            new Dictionary<string, object?> { ["path"] = "a.txt" }));

        ToolCallItem call = Assert.IsType<ToolCallItem>(Assert.Single(items));
        Assert.Equal("call-1", call.CallId);
    }

    [Fact]
    public void WhitespaceTextBetweenToolCalls_LeavesOnlyToolCards()
    {
        var (transcript, items) = Create();

        transcript.Apply(new FunctionCallContent("a", "tool_a", null));
        transcript.Apply(new TextContent("  \n "));
        transcript.Apply(new FunctionCallContent("b", "tool_b", null));

        Assert.Equal(2, items.Count);
        Assert.All(items, x => Assert.IsType<ToolCallItem>(x));
    }

    [Fact]
    public void TextWithRealContentAroundWhitespace_IsKept()
    {
        var (transcript, items) = Create();

        transcript.Apply(new TextContent("\n\n"));
        transcript.Apply(new TextContent("有实质内容"));
        transcript.CloseSegment();

        TextConversationItem text = Assert.IsType<TextConversationItem>(Assert.Single(items));
        Assert.Equal("有实质内容", FlushedMessage(text));
    }

    [Fact]
    public void FunctionResult_PairsBackToItsCallById()
    {
        var (transcript, items) = Create();

        transcript.Apply(new FunctionCallContent("a", "tool_a", null));
        transcript.Apply(new FunctionCallContent("b", "tool_b", null));
        transcript.Apply(new FunctionResultContent("b", "b 的结果"));

        ToolCallItem callA = items.OfType<ToolCallItem>().First(x => x.CallId == "a");
        ToolCallItem callB = items.OfType<ToolCallItem>().First(x => x.CallId == "b");
        Assert.True(callA.IsRunning); //没被误配
        Assert.False(callB.IsRunning);
        Assert.True(callB.IsSuccess);
        Assert.Equal("b 的结果", callB.ResultText);
    }

    [Fact]
    public void FunctionResult_WithException_MarksFailure()
    {
        var (transcript, items) = Create();

        transcript.Apply(new FunctionCallContent("a", "tool_a", null));
        transcript.Apply(new FunctionResultContent("a", null) { Exception = new InvalidOperationException("炸了") });

        ToolCallItem call = items.OfType<ToolCallItem>().Single();
        Assert.False(call.IsRunning);
        Assert.False(call.IsSuccess);
        Assert.Equal("炸了", call.ResultText);
    }

    [Fact]
    public void FunctionResult_WithUnknownCallId_IsIgnored()
    {
        var (transcript, items) = Create();

        transcript.Apply(new FunctionResultContent("不存在", "结果"));

        Assert.Empty(items);
    }

    /// <summary>
    /// 内务工具（todo / 模式切换）不渲染成条目，只发通知让调用方刷新面板
    /// </summary>
    [Theory]
    [InlineData("todos_write")]
    [InlineData("todos_read")]
    [InlineData("mode_set")]
    [InlineData("mode_get")]
    public void HousekeepingTool_RaisesEventInsteadOfRenderingItem(string toolName)
    {
        var (transcript, items) = Create();
        int raised = 0;
        transcript.HousekeepingToolCalled += () => raised++;

        transcript.Apply(new FunctionCallContent("x", toolName, null));

        Assert.Empty(items);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void ErrorContent_BecomesErrorItem()
    {
        var (transcript, items) = Create();

        transcript.Apply(new ErrorContent("出错了"));

        Assert.Equal("出错了", Assert.IsType<ErrorItem>(Assert.Single(items)).Message);
    }

    /// <summary>用量不进条目流——它走 ETurnNotice 通知链路，转录器只负责忽略。</summary>
    [Fact]
    public void Usage_RendersNoItem()
    {
        var (transcript, items) = Create();

        transcript.Apply(new UsageContent(new UsageDetails { InputTokenCount = 99 }));

        Assert.Empty(items);
    }

    [Fact]
    public void ApprovalRequest_IsPendingUntilResolved()
    {
        var (transcript, items) = Create();

        transcript.Apply(new ToolApprovalRequestContent("req-1",
            new FunctionCallContent("c1", "run_shell", new Dictionary<string, object?> { ["command"] = "ls" })));

        ApprovalRequestItem approval = Assert.IsType<ApprovalRequestItem>(Assert.Single(items));
        Assert.Single(transcript.PendingApprovals);
        Assert.Same(approval, transcript.PendingApprovals[0]);

        transcript.ResolveApprovals(new[] { approval });
        Assert.Empty(transcript.PendingApprovals);
    }

    /// <summary>
    /// 本轮审批被取走后仍留在待决清单里——用户在回应期间点「停止」必须还能取消它们
    /// </summary>
    [Fact]
    public void TakeRoundApprovals_EmptiesRoundButKeepsPending()
    {
        var (transcript, _) = Create();
        ToolApprovalRequestContent request = new("r", new FunctionCallContent("c", "run_shell", null));
        transcript.Apply(request);

        IReadOnlyList<ApprovalRequestItem> round = transcript.TakeRoundApprovals([request]);

        Assert.Single(round);
        Assert.Single(transcript.PendingApprovals);
        Assert.Empty(transcript.TakeRoundApprovals([request])); //第二次取为空
    }

    /// <summary>
    /// 只领自己那一批：同一会话上可能同时有两轮在跑（用户那一轮与后台委派回来时起的唤醒轮
    /// 共用这一个转录器）。无脑抽干会把别人那一轮的卡片领走，让那一轮的工具调用
    /// 永远没有结果地留在历史里——实机踩到过，所以钉住
    /// </summary>
    [Fact]
    public void TakeRoundApprovals_LeavesOtherTurnsRequestsAlone()
    {
        var (transcript, _) = Create();
        ToolApprovalRequestContent mine = new("r1", new FunctionCallContent("c1", "run_shell", null));
        ToolApprovalRequestContent theirs = new("r2", new FunctionCallContent("c2", "write_file", null));
        transcript.Apply(mine);
        transcript.Apply(theirs);

        IReadOnlyList<ApprovalRequestItem> round = transcript.TakeRoundApprovals([mine]);

        Assert.Same(mine, Assert.Single(round).Request);
        //别人那一批还在,轮得到它自己来取
        Assert.Same(theirs, Assert.Single(transcript.TakeRoundApprovals([theirs])).Request);
    }

    [Fact]
    public void CancelPendingApprovals_ResolvesThemAsDeny()
    {
        var (transcript, items) = Create();
        transcript.Apply(new ToolApprovalRequestContent("r", new FunctionCallContent("c", "run_shell", null)));

        transcript.CancelPendingApprovals();

        ApprovalRequestItem approval = (ApprovalRequestItem)items[0];
        Assert.True(approval.IsResolved);
        Assert.True(approval.Response.IsCompleted);
    }

    [Fact]
    public void RememberShellPattern_ReachesTheInjectedSink()
    {
        List<string> remembered = new();
        var (transcript, items) = Create(rememberShellPattern: remembered.Add);
        transcript.Apply(new ToolApprovalRequestContent("r",
            new FunctionCallContent("c", "run_shell", new Dictionary<string, object?> { ["command"] = "git status" })));

        ((ApprovalRequestItem)items[0]).RememberShellPatternCallback?.Invoke("git");

        Assert.Equal("git", Assert.Single(remembered));
    }

    /// <summary>
    /// 回放收尾：历史里的工具调用一律已结束，未回应的审批按拒绝处理，
    /// 否则切回旧会话会看到永远转圈的工具行和悬着的审批卡
    /// </summary>
    [Fact]
    public void FinalizeReplay_SettlesRunningCallsAndUnresolvedApprovals()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("a", "tool_a", null));
        transcript.Apply(new ToolApprovalRequestContent("r", new FunctionCallContent("c", "run_shell", null)));
        transcript.Apply(new TextContent("尾巴"));

        transcript.FinalizeReplay("没有结果");

        ToolCallItem call = items.OfType<ToolCallItem>().Single();
        Assert.False(call.IsRunning);
        Assert.False(call.IsSuccess); //历史里没有配对结果 = 它没跑完,显示成绿色的成功态是谎报
        Assert.Equal("没有结果", call.ResultText);
        Assert.True(items.OfType<ApprovalRequestItem>().Single().IsResolved);
        Assert.True(items.OfType<TextConversationItem>().Single().IsDone);
    }

    /// <summary>
    /// 收口过的卡再收到结果要被覆盖，而不是停在「历史里没有这次调用的结果」。
    /// </summary>
    [Fact]
    public void ResultAppliedAfterFinalizeReplay_OverwritesTheUnfinishedNote()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("a", "Write", null));
        transcript.FinalizeReplay("历史里没有这次调用的结果");
        Assert.Equal("历史里没有这次调用的结果", items.OfType<ToolCallItem>().Single().ResultText);

        transcript.Apply(new FunctionResultContent("a", ToolCallCancellation.ApprovalUnansweredResultText));

        ToolCallItem call = items.OfType<ToolCallItem>().Single();
        Assert.Single(items.OfType<ToolCallItem>()); //回写不造新卡
        Assert.False(call.IsRunning);
        Assert.False(call.IsSuccess); //[cancelled] 显示成失败
        Assert.Equal(ToolCallCancellation.ApprovalUnansweredResultText, call.ResultText);
    }

    /// <summary>
    /// 开窗分批回放把调用与结果切在两批里：批内看不到结果，收尾不能把这张卡收口成
    /// 「历史里没有这次调用的结果」——盘上有结果却这么显示就是谎报。实机撞到过
    /// （子会话 6b09cf4c：首屏是 12–16，补窗是 7–11，第 11 条的 Write 结果落在第 12 条）。
    /// </summary>
    [Fact]
    public void ResultInTheNextWindow_IsWrittenBackBeforeFinalize()
    {
        var (transcript, items) = Create();
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("a", "Write", null)]),
            new(ChatRole.Tool, [new FunctionResultContent("a", "Nobody answered this approval")]),
        ];

        // 本批只有第 0 条(调用),结果在批外
        transcript.Apply(history[0].Contents[0]);
        transcript.ApplyLaterResults(history, 1);
        transcript.FinalizeReplay("历史里没有这次调用的结果");

        ToolCallItem call = Assert.Single(items.OfType<ToolCallItem>());
        Assert.False(call.IsRunning);
        Assert.Equal("Nobody answered this approval", call.ResultText);
    }

    /// <summary>
    /// 批外真的没有结果时，收尾照旧收口——回写不能顺手把「没有结果」也抹掉。
    /// </summary>
    [Fact]
    public void NoResultAnywhere_StillClosesAsUnfinished()
    {
        var (transcript, items) = Create();
        List<ChatMessage> history = [new(ChatRole.Assistant, [new FunctionCallContent("a", "Write", null)])];

        transcript.Apply(history[0].Contents[0]);
        transcript.ApplyLaterResults(history, 1);
        transcript.FinalizeReplay("历史里没有这次调用的结果");

        Assert.Equal("历史里没有这次调用的结果", items.OfType<ToolCallItem>().Single().ResultText);
    }

    /// <summary>
    /// 取消补写的工具结果要显示成失败。判据只能取正文——<c>FunctionResultContent.Exception</c>
    /// 带 <c>[JsonIgnore]</c>，存进会话文件再读回来就没了，卡片会重新变成绿色。
    /// </summary>
    [Fact]
    public void CancelledToolResult_ShowsAsFailed()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("a", "AnalyzeImage", null));
        transcript.Apply(new FunctionResultContent("a", ToolCallCancellation.ResultText));

        ToolCallItem call = items.OfType<ToolCallItem>().Single();
        Assert.False(call.IsRunning);
        Assert.False(call.IsSuccess);
    }

    /// <summary>
    /// 外驱会话是按「每次服务调用」补渲染的：工具调用与它的结果落在<b>不同批</b>里。
    /// 只认本批的话结果永远配不上调用，卡片会一直停在「历史里没有这次调用的结果」，
    /// 关掉界面重开(整份回放)才对上——这正是子代理窗口那个 bug
    /// </summary>
    [Fact]
    public void ToolResult_PairsWithACallRenderedInAnEarlierBatch()
    {
        List<ConversationItemBase> rendered = new();
        ConversationTranscript first = new(rendered, () => new TextConversationItem(false));
        first.Apply(new FunctionCallContent("a", "run_shell", null));

        List<ConversationItemBase> batch = new();
        ConversationTranscript second = new(batch, () => new TextConversationItem(false),
            renderedBefore: rendered);
        second.Apply(new FunctionResultContent("a", "ok"));

        ToolCallItem call = rendered.OfType<ToolCallItem>().Single();
        Assert.False(call.IsRunning);
        Assert.True(call.IsSuccess);
        Assert.Equal("ok", call.ResultText);
        Assert.Empty(batch); //结果只回写卡片,不该再造一个条目
    }

    /// <summary>委派入口同样跨批到达：结果先到,SubSessionStartedContent 也要认得回更早那张卡</summary>
    [Fact]
    public void SubSessionStarted_PairsWithACallRenderedInAnEarlierBatch()
    {
        List<ConversationItemBase> rendered = new();
        ConversationTranscript first = new(rendered, () => new TextConversationItem(false));
        first.Apply(new FunctionCallContent("a", "sub_agent", null));

        ConversationTranscript second = new(new List<ConversationItemBase>(),
            () => new TextConversationItem(false), renderedBefore: rendered);
        second.Apply(new SubSessionStartedContent("a", "sub-1"));

        Assert.Equal("sub-1", rendered.OfType<ToolCallItem>().Single().SubSessionId);
    }

    [Fact]
    public void NormalToolResult_StaysSuccessful()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("a", "run_shell", null));
        transcript.Apply(new FunctionResultContent("a", "ok"));

        Assert.True(items.OfType<ToolCallItem>().Single().IsSuccess);
    }

    [Fact]
    public void Reset_DropsStreamingStateSoNextTextStartsFresh()
    {
        var (transcript, items) = Create();
        transcript.Apply(new TextContent("旧"));

        transcript.Reset();
        transcript.Apply(new TextContent("新"));

        Assert.Equal(2, items.Count); //没有续写到旧气泡上
        Assert.Equal("旧", FlushedMessage(items[0]));
        Assert.Equal("新", FlushedMessage(items[1]));
        Assert.Empty(transcript.PendingApprovals);
    }

    /// <summary>
    /// 工具调用会收掉上一段正文（它已随本次服务调用落盘），后续正文另起气泡——回放同规则
    /// </summary>
    [Fact]
    public void FunctionCall_ClosesTheCurrentTextSegment()
    {
        var (transcript, items) = Create();
        transcript.Apply(new TextContent("第一段"));
        transcript.Apply(new FunctionCallContent("call-1", "run_shell", null));
        transcript.Apply(new TextContent("第二段"));

        // 第二段是独立气泡，不续进第一段
        Assert.Equal(2, items.OfType<TextConversationItem>().Count());
    }

    [Fact]
    public void StopRunningToolCalls_ClosesUnfinishedCardsAsFailed()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("done", "run_shell", null));
        transcript.Apply(new FunctionResultContent("done", "ok"));
        transcript.Apply(new FunctionCallContent("running", "AnalyzeImage", null));

        transcript.StopRunningToolCalls("已停止");

        ToolCallItem finished = items.OfType<ToolCallItem>().Single(x => x.CallId == "done");
        ToolCallItem stopped = items.OfType<ToolCallItem>().Single(x => x.CallId == "running");
        Assert.True(finished.IsSuccess); //已经拿到结果的卡片不该被改判
        Assert.Equal("ok", finished.ResultText);
        Assert.False(stopped.IsRunning); //不收的话卡片会一直转圈,看着像还在跑
        Assert.False(stopped.IsSuccess); //它确实没跑完,绿点会是假消息
        Assert.Equal("已停止", stopped.ResultText);
    }

    /// <summary>
    /// 派活的那一刻子会话标识就该挂到卡片上——「跑着的时候点开看看」正是这件事的重点，
    /// 而工具结果要等跑完才有。
    /// </summary>
    [Fact]
    public void SubSessionStarted_AttachesIdToItsCard()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("outer", SubAgentTool.ToolName, null));
        transcript.Apply(new FunctionCallContent("other", "run_shell", null));
        transcript.Apply(new SubSessionStartedContent("outer", "sub123"));

        ToolCallItem delegated = items.OfType<ToolCallItem>().Single(x => x.CallId == "outer");
        ToolCallItem plain = items.OfType<ToolCallItem>().Single(x => x.CallId == "other");
        Assert.Equal("sub123", delegated.SubSessionId);
        Assert.True(delegated.HasSubSession);
        Assert.False(plain.HasSubSession); //普通工具调用不该长出入口
    }

    /// <summary>
    /// 回放历史时 <c>SubSessionStartedContent</c> 早已随当时那一轮消失，
    /// 入口只能从落了盘的工具结果里认回来——否则重开会话后子会话就再也打不开了。
    /// </summary>
    [Fact]
    public void SubSessionId_IsRecoveredFromPersistedResult()
    {
        string id = "abc987ff00112233";
        SessionManager.Instance.Add(new ChatSession { SessionId = id, ParentSessionId = "parent" });
        try
        {
            var (transcript, items) = Create();
            transcript.Apply(new FunctionCallContent("outer", SubAgentTool.ToolName, null));
            //落盘的是短号,反查回真实 ID 才能开窗
            transcript.Apply(new FunctionResultContent("outer", $"结论是这样。\n[sub-session: {SubSessionIdAlias.Short(id)}]"));

            ToolCallItem card = items.OfType<ToolCallItem>().Single();
            Assert.Equal(id, card.SubSessionId);
        }
        finally
        {
            SessionManager.Instance.Delete(id);
        }
    }

    /// <summary>
    /// 普通工具读到的正文里夹着这串字样（比如 Read 读委派相关源码）不算委派——标记只认末行
    /// </summary>
    [Fact]
    public void SubSessionMarker_InsideReadContent_IsNotDelegation()
    {
        var (transcript, items) = Create();
        transcript.Apply(new FunctionCallContent("read", "Read", null));
        transcript.Apply(new FunctionResultContent("read", "/// 回执末行 [sub-session: xxx] 的宽容认法\npublic class SubAgentTool {}"));

        Assert.False(items.OfType<ToolCallItem>().Single().HasSubSession);
    }

    /// <summary>
    /// 实时流与回放是同一个类的两个实例，落点不同、互不干扰
    /// </summary>
    [Fact]
    public void TwoInstances_WriteToTheirOwnTargets()
    {
        List<ConversationItemBase> live = new();
        List<ConversationItemBase> replay = new();
        ConversationTranscript liveTranscript = new(live, () => new TextConversationItem(false));
        ConversationTranscript replayTranscript = new(replay, () => new TextConversationItem(false));

        liveTranscript.Apply(new TextContent("实时"));
        replayTranscript.Apply(new TextContent("回放"));

        Assert.Equal("实时", FlushedMessage(Assert.Single(live)));
        Assert.Equal("回放", FlushedMessage(Assert.Single(replay)));
    }

    /// <summary>
    /// 闭源模型只回密文/只报计数时一个字都流不出来，思考卡本来一张都不会有。
    /// 信号在流尾才到，卡必须插回本段开头——思考发生在正文之前，直接追加会画到回答下面去。
    /// </summary>
    [Fact]
    public void ThinkingNotReturnedSignal_OpensCardBeforeTheReplyBubble()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new TextContent("答"));
        transcript.Apply(new ThinkingNotReturnedContent(790));

        Assert.Equal(2, items.Count);
        ThinkingItem card = Assert.IsType<ThinkingItem>(items[0]);
        Assert.True(card.IsContentUnavailable);
        Assert.IsType<TextConversationItem>(items[1]);
    }

    /// <summary>
    /// 只回一个空白（deepseek 实测会发一个孤立空格）不建卡：
    /// 建了就是「1 字 · 1 字/秒」的假思考卡。
    /// </summary>
    [Fact]
    public void WhitespaceOnlyThinking_OpensNoCard()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new TextReasoningContent(" "));
        transcript.Apply(new TextContent("答"));

        Assert.Empty(items.OfType<ThinkingItem>());
        Assert.Single(items.OfType<TextConversationItem>());
    }

    /// <summary>
    /// 两条信号落到<b>同一张卡</b>上：加密条目先开卡（那时还不知道想了多少），
    /// 流尾那条带 token 数的只把数补上去，不新建第二张。
    /// </summary>
    [Fact]
    public void ThinkingNotReturnedSignal_FillsTokensOnTheCardOpenedByTheTicket()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(EncryptedReasoningContent.Instance);
        transcript.Apply(new TextContent("答"));
        transcript.Apply(new ThinkingNotReturnedContent(790));

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.True(card.IsContentUnavailable);
        Assert.Equal(790, card.ReasoningTokens);
        Assert.Single(items.OfType<TextConversationItem>());
    }

    /// <summary>没有正文的卡照样报耗时与思考 token，但不报字数、没有「查看全文」。</summary>
    [Fact]
    public void ThinkingNotReturnedSignal_CardReportsTokensWithoutBody()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new ThinkingNotReturnedContent(790));

        ThinkingItem card = items.OfType<ThinkingItem>().Single();
        card.Flush();

        Assert.Equal(790, card.ReasoningTokens);
        Assert.Contains("790", card.StatsText);
        Assert.DoesNotContain("字", card.StatsText);
        Assert.Equal(string.Empty, card.Message);
        Assert.False(card.IsPreviewTruncated);
    }

    /// <summary>有正文的思考照旧走自己的卡，不会被这条通知影响（驱动侧有正文就不会发它）。</summary>
    [Fact]
    public void NormalThinking_StaysUnchanged()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new TextReasoningContent("先想。"));
        transcript.Apply(new TextContent("答"));
        transcript.Apply(MessageBoundaryContent.Instance);

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.False(card.IsContentUnavailable);
    }

    /// <summary>
    /// 加密思考的信号一到就开一张没有正文的卡，让整段思考期界面不是空的。
    /// 这一发没有任何正文思考，所以卡必须出现。
    /// </summary>
    [Fact]
    public void EncryptedThinking_OpensACardWhenTheSegmentHasNoThinking()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(EncryptedReasoningContent.Instance);

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.True(card.IsContentUnavailable);
    }

    /// <summary>
    /// 票是网关在流的<b>任意一帧</b>塞过来的，可能晚于同一发里的工具调用。
    /// 卡要插回本段开头——按到达位置追加就成了「工具调用之后突然冒出一张思考卡」，
    /// 而思考其实发生在调用之前。
    /// </summary>
    [Fact]
    public void EncryptedThinking_LandsBeforeTheToolCallOfItsSegment()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new FunctionCallContent("call-1", "read_file",
            new Dictionary<string, object?> { ["path"] = "a.txt" }));
        transcript.Apply(EncryptedReasoningContent.Instance);

        Assert.Equal(2, items.Count);
        Assert.True(Assert.IsType<ThinkingItem>(items[0]).IsContentUnavailable);
        Assert.IsType<ToolCallItem>(items[1]);
    }

    /// <summary>
    /// 本段已经流过带正文的思考：用户已经看见它想什么了，再补一张「没有正文」的只是噪音。
    /// 判断不能只看「当前有没有开着的思考卡」——正文一开始流，那张卡就收尾置空了。
    /// </summary>
    [Fact]
    public void EncryptedThinking_AddsNoCardWhenTheSegmentAlreadyThought()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new TextReasoningContent("先想。"));
        transcript.Apply(new TextContent("答"));
        transcript.Apply(EncryptedReasoningContent.Instance);

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.False(card.IsContentUnavailable);
    }

    /// <summary>下一段重新计数：上一段想过，不影响下一段该不该开卡</summary>
    [Fact]
    public void EncryptedThinking_IsJudgedPerSegment()
    {
        (ConversationTranscript transcript, List<ConversationItemBase> items) = Create();

        transcript.Apply(new TextReasoningContent("先想。"));
        transcript.Apply(ServiceCallStartedContent.Instance); //新的一发：可靠的分段信号
        transcript.Apply(EncryptedReasoningContent.Instance);

        Assert.Equal(2, items.OfType<ThinkingItem>().Count());
        Assert.True(items.OfType<ThinkingItem>().Last().IsContentUnavailable);
    }

    /// <summary>
    /// 闭源模型先给加密占位卡、随后又吐出明文思考：必须就地转正那张卡，而不是删卡重建。
    /// 重建会把 ordinal 从 0 推到 1，回放侧两张都按 0 认，身份对不上就画出两张。
    /// </summary>
    [Fact]
    public void EncryptedThinking_ThenPlainText_ReusesTheSameCardAndIdentity()
    {
        var (transcript, items) = Create();

        transcript.Apply(EncryptedReasoningContent.Instance);
        ThinkingItem placeholder = Assert.Single(items.OfType<ThinkingItem>());
        ConversationItemIdentity? placeholderIdentity = placeholder.Identity;

        transcript.Apply(new TextReasoningContent("后来又给的明文思考"));

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.Same(placeholder, card); //同一张卡，不是重建的副本
        Assert.Equal(placeholderIdentity, card.Identity); //身份不变
        Assert.False(card.IsContentUnavailable); //已转正
        Assert.Equal(0, card.Identity?.ContentOrdinal); // ordinal 没有漂移
        Assert.False(card.IsDone); //转正之后仍在流，收尾才会定型

        transcript.CloseSegment();

        Assert.True(card.IsDone);
    }
}
