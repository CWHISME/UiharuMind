using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 子代理来信在界面上的份数。
///
/// 一轮跑着的时候来信被注入并被消费，内容流先画了一份（<c>UserMessageContent</c>）；
/// 随那次服务调用落盘后，历史补画路径不能再画一份。
/// 判据只能是「界面里已经有条目指向这条消息」，不是消息类别——ADR 0062 之后
/// 「报告只在会话空闲时落盘」这个前提不再成立。
/// </summary>
public class HandedBackReportRenderingTests
{
    /// <summary>自己驱动的那一轮（ownTurn）与旁观的那一轮（streaming）都不许出现第二份</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Report_AlreadyDrawnByTheStream_AppearsOnceOnly(bool observedTurn)
    {
        (ObservableCollection<ConversationItemBase> items, ConversationHistoryRenderer renderer,
            ConversationItemSink sink) = Fixture();
        ChatMessage report = Report();
        List<ChatMessage> history = [report];

        // 流：走真实转录器画注入被消费的那一份。这里若硬编码 Text 身份，
        // 就会与下面历史补画的 Narration 身份对不上，判重失效、画出两份。
        ConversationTranscript transcript = new(items,
            () => new TextConversationItem(false),
            createUserItems: renderer.CreateUserItems,
            sink: sink);
        transcript.Apply(new UserMessageContent(report));

        TextConversationItem streamed = Assert.IsType<TextConversationItem>(Assert.Single(items));
        Assert.True(streamed.IsNarration);
        Assert.Equal(EConversationItemKind.Narration, streamed.Identity?.Kind);

        // 落盘：同一条消息进了历史，界面收到追加通知
        renderer.AppendPersisted(history, 0, ownTurn: !observedTurn, streaming: observedTurn);

        Assert.Single(items);
    }

    /// <summary>没有流画过的时候照旧从历史补画：这条通道不能因为去重被削掉</summary>
    [Fact]
    public void Report_NotDrawnYet_IsDrawnFromHistory()
    {
        (ObservableCollection<ConversationItemBase> items, ConversationHistoryRenderer renderer,
            ConversationItemSink sink) = Fixture();
        List<ChatMessage> history = [Report()];

        renderer.AppendPersisted(history, 0, ownTurn: true, streaming: false);

        Assert.Single(items);
    }

    /// <summary>
    /// 群投递拆出的「场景说明」段画成旁白（IsNarration），流式侧与回放侧必须算出同一个
    /// Kind，否则落盘补画时同一段说明出现两张。这是把流式侧改成按条目推断 Kind 后，
    /// 回放侧也必须同步改的那一半——只改一边会把报告卡的 bug 搬到群投递上。
    /// </summary>
    [Fact]
    public void GroupDeliveryNarration_KindMatchesBetweenStreamAndReplay()
    {
        GroupDeliveryRenderer group = new("member", new Dictionary<string, CharacterData>
        {
            ["Alice"] = new() { CharacterId = "alice", CharacterName = "Alice" },
        }, "我");
        (ObservableCollection<ConversationItemBase> items, ConversationHistoryRenderer renderer,
            ConversationItemSink sink) = Fixture(group);

        ChatMessage delivery = new(ChatRole.User, "（群聊场景说明。）\n\n[Alice]: 嗯。");
        ChatMessageAnnotations.MarkGroupDelivery(delivery);

        // 流式侧：转录器按条目推断身份
        ConversationTranscript transcript = new(items,
            () => new TextConversationItem(false),
            createUserItems: renderer.CreateUserItems,
            sink: sink);
        transcript.Apply(new UserMessageContent(delivery));

        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsNarration);
        Assert.Equal(EConversationItemKind.Narration, items[0].Identity?.Kind); //旁白段
        Assert.Equal(EConversationItemKind.Text, items[1].Identity?.Kind); //成员发言

        // 回放侧：同一条消息补画不能多出条目
        renderer.AppendPersisted([delivery], 0, ownTurn: true, streaming: false);

        Assert.Equal(2, items.Count); //仍是那两张，不多不少
    }

    private static ChatMessage Report() =>
        new(ChatRole.User, "来自 崖的立面表达重做，回你之前发的「几何这层我认可了」：\n\n【他什么也没回复。】")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ChatMessageAnnotations.SubAgentReport] = "sub-1",
            },
        };

    private static (ObservableCollection<ConversationItemBase> Items, ConversationHistoryRenderer Renderer,
        ConversationItemSink Sink) Fixture(GroupDeliveryRenderer? group = null)
    {
        ObservableCollection<ConversationItemBase> items = new();
        ConversationItemSink sink = new(items);
        ConversationItemActions actions = new(items, new StubHost(), new RecordingMessageService(), sink);
        ConversationHistoryRenderer renderer = new(sink, actions, () => null, () => false, () => group, () => null);
        return (items, renderer, sink);
    }

    private sealed class StubHost : IConversationItemActionHost
    {
        public ChatSession? Session => null;
        public bool IsGenerating => false;

        public void Rerun(ChatMessage? input)
        {
        }

        public void NotifySessionsChanged()
        {
        }

        public void NotifyItemsWired()
        {
        }
    }
}
