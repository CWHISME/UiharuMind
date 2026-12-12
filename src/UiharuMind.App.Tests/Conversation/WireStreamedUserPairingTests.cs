using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 一轮跑完（或跑到一次落盘）之后，界面上来源还没落到历史里的气泡按角色与历史尾部配对。
///
/// 用户气泡要多问一句「正文对得上吗」：形状对不上时宁可不接，接错了编辑/删除会改错消息。
/// </summary>
public class WireStreamedUserPairingTests
{
    private sealed class StubHost(ChatSession? session) : IConversationItemActionHost
    {
        public ChatSession? Session => session;
        public bool IsGenerating => false;
        public void Rerun(ChatMessage? input) { }
        public void NotifySessionsChanged() { }
        public void NotifyItemsWired() { }
    }

    private static (ConversationItemActions Actions, ObservableCollection<ConversationItemBase> Items) Create()
    {
        ObservableCollection<ConversationItemBase> items = new();
        return (new ConversationItemActions(items, new StubHost(null), new RecordingMessageService(), new ConversationItemSink(items)), items);
    }

    private static TextConversationItem UserBubble(string text) => new(true) { Message = text };

    [Fact]
    public void AnInterjectionBubbleIsNotPairedWithAnEarlierUserMessage()
    {
        var (actions, items) = Create();
        TextConversationItem interjection = UserBubble("555");
        items.Add(interjection);

        // 历史里此刻只有那条任务:插话本身要等下一次服务调用才落盘
        actions.WireStreamed([new ChatMessage(ChatRole.User, "请查看当前工作目录")]);

        Assert.Null(interjection.SourceMessage);
    }

    /// <summary>
    /// 正文核对失败时不猜、不接来源，并明确回报「没配干净」——对账据此轮末全量重放，
    /// 不会把同一条消息再画一遍（旧 dedup 的内容认领被身份体系取代后靠这个信号兜底）
    /// </summary>
    [Fact]
    public void FailedPairing_IsReportedAsUnsettled()
    {
        var (actions, items) = Create();
        TextConversationItem bubble = UserBubble("对不上的正文");
        bubble.SourceMessage = new ChatMessage(ChatRole.User, "发送时那个实例");
        items.Add(bubble);

        bool settled = actions.WireStreamed([new ChatMessage(ChatRole.User, "真正落盘的提问")]);

        Assert.False(settled);
        Assert.NotEqual("真正落盘的提问", bubble.SourceMessage!.Text);
    }

    [Fact]
    public void AUserBubbleIsPairedWhenTheTextMatches()
    {
        var (actions, items) = Create();
        TextConversationItem bubble = UserBubble("555");
        items.Add(bubble);

        ChatMessage landed = new(ChatRole.User, "555");
        actions.WireStreamed([new ChatMessage(ChatRole.User, "请查看当前工作目录"), landed]);

        Assert.Same(landed, bubble.SourceMessage);
    }

    /// <summary>
    /// 实时画出来的用户气泡接的是发送时那个实例，而框架交给持久化的是重建的副本。
    /// 「来源非空」不等于「配好了」——按来源是否在历史里判，副本落盘时把它换过去。
    /// </summary>
    [Fact]
    public void ABubbleWiredToAnUnpersistedInstanceIsRewiredToThePersistedCopy()
    {
        var (actions, items) = Create();
        ChatMessage sent = new(ChatRole.User, "开工");
        TextConversationItem bubble = UserBubble("开工");
        bubble.SourceMessage = sent;
        items.Add(bubble);
        ChatMessage persistedCopy = new(ChatRole.User, "开工");

        actions.WireStreamed([persistedCopy, new ChatMessage(ChatRole.Assistant, "好")]);

        Assert.Same(persistedCopy, bubble.SourceMessage);
    }

    /// <summary>
    /// 助手气泡不做正文比对：它是流式攒出来的，与落盘那份未必逐字相同
    /// （思考段分离、节流冲刷的尾巴），比对只会让它永远配不上。
    /// </summary>
    [Fact]
    public void AssistantBubblesStillPairByRoleAlone()
    {
        var (actions, items) = Create();
        TextConversationItem reply = new(false) { Message = "流式攒出来的正文" };
        items.Add(reply);

        ChatMessage landed = new(ChatRole.Assistant, "落盘的那份正文");
        actions.WireStreamed([landed]);

        Assert.Same(landed, reply.SourceMessage);
    }

    /// <summary>
    /// 配对成功后按历史那条校准时间：流式产出的壳盖的是首块到达那一刻，
    /// 落盘（一次服务调用结束）才是说完的时刻。长回复两边能差几分钟，
    /// 不校的话同一句话在自己窗口与群里显示成两个时间
    /// </summary>
    [Fact]
    public void PairedBubblesTakeTheTimestampOfThePersistedMessage()
    {
        var (actions, items) = Create();
        TextConversationItem reply = new(false) { Message = "攒出来的正文", Timestamp = "00:00" };
        items.Add(reply);

        DateTimeOffset saidAt = new(2026, 9, 28, 14, 58, 0, TimeSpan.FromHours(8));
        ChatMessage landed = new(ChatRole.Assistant, "落盘的那份正文") { CreatedAt = saidAt };
        actions.WireStreamed([landed]);

        Assert.Same(landed, reply.SourceMessage);
        Assert.Equal(ConversationItemFactory.TimestampText(saidAt), reply.Timestamp);
    }

    private static ChatMessage WithMemoryList(ChatMessage message)
    {
        message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        message.AdditionalProperties[ChatMessageAnnotations.MemoryIndexSnapshot] = "- a.md — 偏好";
        return message;
    }

    /// <summary>
    /// 记忆清单开跑时才挂到输入消息上（ADR 0076），实时气泡此前已经画好：
    /// 落盘的是副本时，换接副本那一下把清单折进来
    /// </summary>
    [Fact]
    public void AMemoryListAttachedAfterSending_ShowsOnceThePersistedCopyIsWired()
    {
        var (actions, items) = Create();
        TextConversationItem bubble = UserBubble("开工");
        bubble.SourceMessage = new ChatMessage(ChatRole.User, "开工");
        items.Add(bubble);

        actions.WireStreamed([WithMemoryList(new ChatMessage(ChatRole.User, "开工")), new(ChatRole.Assistant, "好")]);

        Assert.Contains("- a.md — 偏好", bubble.InjectedText);
    }

    /// <summary>
    /// 落盘的就是发送时那个实例（清单就挂在它身上）：它在历史里，配对在这里止步、不会再接一次，
    /// 清单也得在这里补上
    /// </summary>
    [Fact]
    public void AMemoryListAttachedAfterSending_ShowsWhenTheSentInstanceItselfIsPersisted()
    {
        var (actions, items) = Create();
        ChatMessage sent = new(ChatRole.User, "开工");
        TextConversationItem bubble = UserBubble("开工");
        bubble.SourceMessage = sent;
        items.Add(bubble);
        items.Add(new TextConversationItem(false) { Message = "好" });

        actions.WireStreamed([WithMemoryList(sent), new(ChatRole.Assistant, "好")]);

        Assert.Contains("- a.md — 偏好", bubble.InjectedText);
    }
}
