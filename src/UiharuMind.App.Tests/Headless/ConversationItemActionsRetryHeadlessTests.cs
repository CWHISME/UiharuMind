using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.App.Tests.TestDoubles;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 重试完整流程。挂在无头集合是因为 <see cref="ConversationItemFactory.CreateUser"/>
/// 会取角色头像（Avalonia 资源），普通 xunit 环境没有应用上下文。
///
/// 验的是重试语义：点中的消息保留，只删它之后的，由无输入轮接着生成。
/// 最后一条也一样——后面没内容可删就原地不动，只续写。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class ConversationItemActionsRetryHeadlessTests
{
    private sealed class RecordingHost(ChatSession session) : IConversationItemActionHost
    {
        public ChatSession? Session => session;
        public bool IsGenerating => false;
        public ChatMessage? LastInput { get; private set; }
        public int RerunCount { get; private set; }
        public void Rerun(ChatMessage? input)
        {
            LastInput = input;
            RerunCount++;
        }
        public void NotifySessionsChanged() { }
        public void NotifyItemsWired() { }
    }

    private static ChatSession TransientSession() => new() { IsTransient = true };

    /// <summary>
    /// 用户报告的场景：点<b>最后一条</b>助手回复的「从此处重试」。它后面没有内容可删，
    /// 这条回复与它的思考必须原地保留——旧实现删了它，续写于是从前一条思考开始，画出两份思考。
    /// </summary>
    [Fact]
    public void RetryingLastAssistantReply_KeepsItAndRerunsWithoutInput()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession session = TransientSession();
            ObservableCollection<ConversationItemBase> items = new();
            RecordingHost host = new(session);
            ConversationItemActions actions = new(items, host, new RecordingMessageService(),
                new ConversationItemSink(items));

            ChatMessage user0 = new(ChatRole.User, "问题1");
            ChatMessage reply0 = new(ChatRole.Assistant, "回答1");
            ChatMessage user1 = new(ChatRole.User, "问题2");
            ChatMessage reply1 = new(ChatRole.Assistant, "回答2");
            session.History.AddRange([user0, reply0, user1, reply1]);

            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题1", user0), user0));
            items.Add(actions.Wire(ConversationItemFactory.CreateAssistant(null), reply0));
            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题2", user1), user1));
            TextConversationItem replyBubble1 = actions.Wire(ConversationItemFactory.CreateAssistant(null), reply1);
            items.Add(replyBubble1);

            replyBubble1.RetryCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            // 四条历史一条不少,点中的那条还在末尾
            Assert.Equal(4, session.History.Count);
            Assert.Same(reply1, session.History[3]);

            Assert.Equal(1, host.RerunCount);
            Assert.Null(host.LastInput);

            // 四条气泡一条不少,点中的那条还在
            Assert.Equal(4, items.Count);
            Assert.Same(reply1, items[3].SourceMessage);
        });
    }

    /// <summary>
    /// 点中间那条助手回复：保留它，删它之后的提问与回复，从这条后面续写。
    /// 开场白旁白与首句都不动。
    /// </summary>
    [Fact]
    public void RetryingMiddleAssistantReply_KeepsItAndTruncatesAfterIt()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession session = TransientSession();
            ObservableCollection<ConversationItemBase> items = new();
            RecordingHost host = new(session);
            ConversationItemActions actions = new(items, host, new RecordingMessageService(),
                new ConversationItemSink(items));

            ChatMessage opening = new(ChatRole.Assistant, "开场白")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageAnnotations.Narration] = true },
            };
            ChatMessage user0 = new(ChatRole.User, "问题1");
            ChatMessage reply0 = new(ChatRole.Assistant, "回答1");
            ChatMessage user1 = new(ChatRole.User, "问题2");
            ChatMessage reply1 = new(ChatRole.Assistant, "回答2");
            session.History.AddRange([opening, user0, reply0, user1, reply1]);

            items.Add(actions.Wire(ConversationItemFactory.CreateNarration(opening), opening));
            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题1", user0), user0));
            TextConversationItem replyBubble0 = actions.Wire(ConversationItemFactory.CreateAssistant(null), reply0);
            items.Add(replyBubble0);
            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题2", user1), user1));
            items.Add(actions.Wire(ConversationItemFactory.CreateAssistant(null), reply1));

            replyBubble0.RetryCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            // 开场白 + 首句 + 点中的回复都保留,删的是它之后的两条
            Assert.Equal(3, session.History.Count);
            Assert.Same(opening, session.History[0]);
            Assert.Same(user0, session.History[1]);
            Assert.Same(reply0, session.History[2]);
            Assert.Equal(1, host.RerunCount);
            Assert.Null(host.LastInput);

            // 界面同理:点中的气泡还在
            Assert.Equal(3, items.Count);
            Assert.Same(reply0, items[2].SourceMessage);
        });
    }

    [Fact]
    public void RetryingUserMessage_StillWorksAfterAssistantRetrySupport()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession session = TransientSession();
            ObservableCollection<ConversationItemBase> items = new();
            RecordingHost host = new(session);
            ConversationItemActions actions = new(items, host, new RecordingMessageService(),
                new ConversationItemSink(items));

            ChatMessage user0 = new(ChatRole.User, "问题1");
            ChatMessage reply0 = new(ChatRole.Assistant, "回答1");
            ChatMessage user1 = new(ChatRole.User, "问题2");
            ChatMessage reply1 = new(ChatRole.Assistant, "回答2");
            session.History.AddRange([user0, reply0, user1, reply1]);

            TextConversationItem userBubble0 = actions.Wire(ConversationItemFactory.CreateUser("问题1", user0), user0);
            items.Add(userBubble0);
            items.Add(actions.Wire(ConversationItemFactory.CreateAssistant(null), reply0));
            TextConversationItem userBubble1 = actions.Wire(ConversationItemFactory.CreateUser("问题2", user1), user1);
            items.Add(userBubble1);
            items.Add(actions.Wire(ConversationItemFactory.CreateAssistant(null), reply1));

            userBubble1.RetryCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            // 用户消息同一口径:保留点中的提问,删它之后的回复,无输入续写
            Assert.Equal(3, session.History.Count);
            Assert.Same(user0, session.History[0]);
            Assert.Same(reply0, session.History[1]);
            Assert.Same(user1, session.History[2]);
            Assert.Null(host.LastInput);

            Assert.Equal(3, items.Count);
            Assert.Same(user1, items[2].SourceMessage);
        });
    }

    /// <summary>
    /// 点中间那条重试：被删消息的工具卡必须一起走。
    /// 这些卡的来源指向被删的消息；工具配对保留下来的结果消息本身不产条目，
    /// 界面漏删的卡不会再被对账补画，必须当场摘干净。
    /// </summary>
    [Fact]
    public void RetryingMiddleMessage_DiscardsToolCardsOfDeletedMessages()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession session = TransientSession();
            ObservableCollection<ConversationItemBase> items = new();
            RecordingHost host = new(session);
            ConversationItemActions actions = new(items, host, new RecordingMessageService(),
                new ConversationItemSink(items));

            ChatMessage user0 = new(ChatRole.User, "问题1");
            ChatMessage reply0 = new(ChatRole.Assistant, "回答1");
            ChatMessage user1 = new(ChatRole.User, "问题2");
            ChatMessage reply1 = new(ChatRole.Assistant, "回答2");
            session.History.AddRange([user0, reply0, user1, reply1]);

            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题1", user0), user0));
            TextConversationItem clicked = actions.Wire(ConversationItemFactory.CreateAssistant(null), reply0);
            items.Add(clicked);
            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题2", user1), user1));
            items.Add(actions.Wire(ConversationItemFactory.CreateAssistant(null), reply1));

            // 这张卡属于被删的 reply1，虽然排在末尾也必须摘掉
            ToolCallItem staleCard = new() { CallId = "stale", SourceMessage = reply1 };
            items.Add(staleCard);

            clicked.RetryCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.Equal(2, session.History.Count);
            Assert.Same(reply0, session.History[1]);

            Assert.Equal(2, items.Count);
            Assert.Same(reply0, items[1].SourceMessage);
            Assert.DoesNotContain(staleCard, items);
        });
    }

    /// <summary>
    /// 点中的消息自己的工具卡要留下：它的来源就是点中那条，虽然位置排在气泡后面。
    /// 纯按位置删会误摘它，而对账不会补画（工具结果消息不产自己的条目）。
    /// </summary>
    [Fact]
    public void RetryingMiddleMessage_KeepsClickedMessagesOwnToolCard()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession session = TransientSession();
            ObservableCollection<ConversationItemBase> items = new();
            RecordingHost host = new(session);
            ConversationItemActions actions = new(items, host, new RecordingMessageService(),
                new ConversationItemSink(items));

            ChatMessage user0 = new(ChatRole.User, "问题1");
            ChatMessage reply0 = new(ChatRole.Assistant, "回答1");
            ChatMessage user1 = new(ChatRole.User, "问题2");
            session.History.AddRange([user0, reply0, user1]);

            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题1", user0), user0));
            TextConversationItem clicked = actions.Wire(ConversationItemFactory.CreateAssistant(null), reply0);
            items.Add(clicked);
            // 来源指向点中的 reply0，位置却在它后面
            ToolCallItem ownCard = new() { CallId = "own", SourceMessage = reply0 };
            items.Add(ownCard);
            items.Add(actions.Wire(ConversationItemFactory.CreateUser("问题2", user1), user1));

            clicked.RetryCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.Equal(2, session.History.Count);
            Assert.Same(reply0, session.History[1]);

            // 自己的卡留下，后面的提问走
            Assert.Equal(3, items.Count);
            Assert.Contains(ownCard, items);
            Assert.DoesNotContain(user1, items.Select(x => x.SourceMessage));
        });
    }
}