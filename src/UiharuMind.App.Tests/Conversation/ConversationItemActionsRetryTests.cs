using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Shared.Services;
using UiharuMind.App.Tests.TestDoubles;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 重试入口的挂载规则与确认弹窗。
///
/// 重试语义是「从这条<b>之后</b>重新生成」：点中的消息保留，只删它之后的，由无输入轮续写。
/// 用户与助手气泡同一口径。最后一条也一样——它后面没内容可删，就直接续写，不删自己。
/// 旁白（开场白/子代理报告）不提供重试。
///
/// 完整流程（历史截断 + 界面条目处理）会构造真实气泡、依赖 Avalonia 资源，
/// 放在 <c>Headless</c> 的 <c>ConversationItemActionsRetryHeadlessTests</c>。
/// </summary>
public class ConversationItemActionsRetryTests
{
    private sealed class ProbeItem : ConversationItemBase
    {
    }

    private sealed class RecordingHost(ChatSession session) : IConversationItemActionHost
    {
        public ChatSession? Session => session;
        public bool IsGenerating => false;
        public int RerunCount { get; private set; }
        public ChatMessage? LastInput { get; private set; }
        public void Rerun(ChatMessage? input)
        {
            LastInput = input;
            RerunCount++;
        }
        public void NotifySessionsChanged() { }
        public void NotifyItemsWired() { }
    }

    private static ChatSession TransientSession() => new() { IsTransient = true };

    private static ChatMessage UserMessage(string text) => new(ChatRole.User, text);
    private static ChatMessage AssistantText(string text) => new(ChatRole.Assistant, text);

    [Fact]
    public void WiringAssistantMessage_ProvidesRetry()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        ConversationItemActions actions = new(items, new RecordingHost(session), new RecordingMessageService(),
            new ConversationItemSink(items));

        ChatMessage reply = AssistantText("回答");
        ProbeItem item = actions.Wire(new ProbeItem(), reply);

        Assert.True(item.CanRetry);
    }

    [Fact]
    public void WiringUserMessage_StillProvidesRetry()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        ConversationItemActions actions = new(items, new RecordingHost(session), new RecordingMessageService(),
            new ConversationItemSink(items));

        ChatMessage question = UserMessage("提问");
        ProbeItem item = actions.Wire(new ProbeItem(), question);

        Assert.True(item.CanRetry);
    }

    [Fact]
    public void WiringNarration_DoesNotProvideRetry()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        ConversationItemActions actions = new(items, new RecordingHost(session), new RecordingMessageService(),
            new ConversationItemSink(items));

        ChatMessage narration = new(ChatRole.Assistant, "开场白")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageAnnotations.Narration] = true },
        };
        ProbeItem item = actions.Wire(new ProbeItem(), narration);

        Assert.False(item.CanRetry);
    }

    /// <summary>
    /// 用户点中的就是<b>最后一条</b>助手回复：它后面没有内容可删，回复必须原地保留，
    /// 只触发无输入续写。这是用户报告的 bug——旧实现退化成删自己，续写于是从前一条思考开始。
    /// </summary>
    [Fact]
    public async Task RetryingLastAssistantMessage_KeepsItAndRerunsWithoutInput()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        RecordingMessageService confirms = new();
        ConversationItemActions actions = new(items, host, confirms, new ConversationItemSink(items));

        ChatMessage reply = AssistantText("开场回复");
        session.History.Add(reply);
        ProbeItem item = actions.Wire(new ProbeItem(), reply);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Single(session.History);
        Assert.Same(reply, session.History[0]); //点中的那条还在
        Assert.Single(items); //界面条目也还在
        Assert.Equal(0, confirms.ConfirmCount); //没有内容可删,不弹确认
        Assert.Equal(1, host.RerunCount);
        Assert.Null(host.LastInput);
    }

    /// <summary>
    /// 开场白旁白留在历史里：点最后一条回复时旁白和回复都不动。
    /// </summary>
    [Fact]
    public async Task RetryingAssistantWithNarrationBefore_KeepsNarration()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        ConversationItemActions actions = new(items, host, new RecordingMessageService(),
            new ConversationItemSink(items));

        ChatMessage narration = new(ChatRole.User, "开场白")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatMessageAnnotations.Narration] = true },
        };
        ChatMessage reply = AssistantText("开场回复");
        session.History.AddRange([narration, reply]);
        ProbeItem item = actions.Wire(new ProbeItem(), reply);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Equal(2, session.History.Count);
        Assert.Same(narration, session.History[0]);
        Assert.Same(reply, session.History[1]);
        Assert.Equal(1, host.RerunCount);
        Assert.Null(host.LastInput);
    }

    /// <summary>
    /// 有内容要删时先弹确认，拒绝则历史与条目都不动、也不重跑。
    /// 用户消息点中的是中间那条，保留它、删它之后的 1 条。
    /// </summary>
    [Fact]
    public async Task RetryingUserMessage_ConfirmsFirst_AndRespectsCancel()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        RecordingMessageService confirms = new() { ConfirmResult = false }; //点「取消」
        ConversationItemActions actions = new(items, host, confirms, new ConversationItemSink(items));

        ChatMessage user0 = UserMessage("问题1");
        ChatMessage reply0 = AssistantText("回答1");
        ChatMessage user1 = UserMessage("问题2");
        ChatMessage reply1 = AssistantText("回答2");
        session.History.AddRange([user0, reply0, user1, reply1]);

        ProbeItem item = actions.Wire(new ProbeItem(), user1);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Equal(1, confirms.ConfirmCount);
        Assert.Contains("1", confirms.LastConfirm); //这一条之后共 1 条
        Assert.Equal(4, session.History.Count);
        Assert.Single(items);
        Assert.Equal(0, host.RerunCount);
    }

    /// <summary>用户消息确认通过后:保留它、删它之后的回复,无输入续写</summary>
    [Fact]
    public async Task RetryingUserMessage_ConfirmApproved_KeepsItAndRerunsWithoutInput()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        RecordingMessageService confirms = new();
        ConversationItemActions actions = new(items, host, confirms, new ConversationItemSink(items));

        ChatMessage user0 = UserMessage("问题1");
        ChatMessage reply0 = AssistantText("回答1");
        ChatMessage user1 = UserMessage("问题2");
        ChatMessage reply1 = AssistantText("回答2");
        session.History.AddRange([user0, reply0, user1, reply1]);

        ProbeItem item = actions.Wire(new ProbeItem(), user1);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Equal(1, confirms.ConfirmCount);
        Assert.Equal(3, session.History.Count);
        Assert.Same(user1, session.History[2]); //点中的提问还在
        Assert.Null(host.LastInput); //提问已在历史里,不再写回一次
    }

    /// <summary>
    /// 点中的用户气泡原地保留，身份登记不动；它之后的气泡与身份一起摘掉。
    /// 用生产路径经 sink 登记，确认截掉的那条不会留下死键。
    /// </summary>
    [Fact]
    public async Task RetryingUserMessage_KeepsClickedBubble_AndClearsAfterIt()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        ConversationItemSink sink = new(items);
        RecordingHost host = new(session);
        ConversationItemActions actions = new(items, host, new RecordingMessageService(), sink);

        ChatMessage user0 = UserMessage("问题1");
        ChatMessage reply0 = AssistantText("回答1");
        ChatMessage user1 = UserMessage("问题2");
        ChatMessage reply1 = AssistantText("回答2");
        session.History.AddRange([user0, reply0, user1, reply1]);

        // 经 sink 登记身份，和实时/回放路径一致
        TextConversationItem bubble = new(true, false) { Message = "问题2" };
        bubble.SetIdentity(ConversationItemIdentity.ForMessage(user1, EConversationItemKind.Text));
        actions.Wire(bubble, user1);
        Assert.True(sink.Add(bubble));
        TextConversationItem trailing = new(false, false) { Message = "回答2" };
        trailing.SetIdentity(ConversationItemIdentity.ForMessage(reply1, EConversationItemKind.Text));
        actions.Wire(trailing, reply1);
        Assert.True(sink.Add(trailing));

        await bubble.RetryCommand.ExecuteAsync(null);

        // 点中的气泡就是原来那只，身份不受影响；后面那只连同身份一起走
        TextConversationItem kept = Assert.Single(items.OfType<TextConversationItem>());
        Assert.Same(bubble, kept);
        Assert.Same(user1, kept.SourceMessage);
        Assert.True(sink.IsRendered(user1, EConversationItemKind.Text));
        Assert.False(sink.IsRendered(reply1, EConversationItemKind.Text));
        Assert.Equal(3, session.History.Count);
        Assert.Null(host.LastInput);
    }

    /// <summary>
    /// 中间那条助手回复有后续可删：先弹确认，拒绝则一条不动。
    /// </summary>
    [Fact]
    public async Task RetryingAssistant_ConfirmsBeforeTruncating_AndRespectsCancel()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        RecordingMessageService confirms = new() { ConfirmResult = false };
        ConversationItemActions actions = new(items, host, confirms, new ConversationItemSink(items));

        ChatMessage user0 = UserMessage("问题1");
        ChatMessage reply0 = AssistantText("回答1");
        ChatMessage user1 = UserMessage("问题2");
        ChatMessage reply1 = AssistantText("回答2");
        session.History.AddRange([user0, reply0, user1, reply1]);

        ProbeItem item = actions.Wire(new ProbeItem(), reply0);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Equal(1, confirms.ConfirmCount);
        Assert.Contains("2", confirms.LastConfirm); //这条之后共 2 条
        Assert.Equal(4, session.History.Count);
        Assert.Equal(0, host.RerunCount);
    }

    /// <summary>
    /// 同样的大跨度,确认通过则保留点中的那条、删它之后,无输入续写。
    /// </summary>
    [Fact]
    public async Task RetryingAssistant_ConfirmApproved_KeepsItAndTruncatesAfterIt()
    {
        ChatSession session = TransientSession();
        ObservableCollection<ConversationItemBase> items = new();
        RecordingHost host = new(session);
        RecordingMessageService confirms = new() { ConfirmResult = true };
        ConversationItemActions actions = new(items, host, confirms, new ConversationItemSink(items));

        ChatMessage user0 = UserMessage("问题1");
        ChatMessage reply0 = AssistantText("回答1");
        ChatMessage user1 = UserMessage("问题2");
        ChatMessage reply1 = AssistantText("回答2");
        ChatMessage user2 = UserMessage("问题3");
        ChatMessage reply2 = AssistantText("回答3");
        session.History.AddRange([user0, reply0, user1, reply1, user2, reply2]);

        ProbeItem item = actions.Wire(new ProbeItem(), reply0);
        items.Add(item);

        await item.RetryCommand.ExecuteAsync(null);

        Assert.Equal(1, confirms.ConfirmCount);
        Assert.Equal(2, session.History.Count);
        Assert.Same(user0, session.History[0]);
        Assert.Same(reply0, session.History[1]); //点中的回复还在
        Assert.Equal(1, host.RerunCount);
        Assert.Null(host.LastInput);
    }
}

/// <summary>
/// 装配阶段被取消时把本轮输入补回历史（<see cref="ConversationTurnRunner.RestoreUserMessageOnAbort"/>）。
/// 覆盖「发送/重试后立刻停止」丢消息的修复：正常轮次的取消由 TurnDriver 收尾，
/// 这里只兜它接手之前的空窗。
/// </summary>
public class RestoreUserMessageOnAbortTests
{
    [Fact]
    public void AbortWithSession_AppendsUserMessageToHistory()
    {
        ChatSession session = new() { IsTransient = true };
        ChatMessage message = new(ChatRole.User, "hello");

        ConversationTurnRunner.RestoreUserMessageOnAbort(session, message);

        ChatMessage persisted = Assert.Single(session.History);
        Assert.Same(message, persisted);
    }

    /// <summary>取消前若恰好已写回（框架落的是同一个实例），不能再追加一份</summary>
    [Fact]
    public void AbortWhenMessageAlreadyInHistory_DoesNotDuplicate()
    {
        ChatSession session = new() { IsTransient = true };
        ChatMessage message = new(ChatRole.User, "hello");
        session.History.Add(message);

        ConversationTurnRunner.RestoreUserMessageOnAbort(session, message);

        Assert.Single(session.History);
    }

    [Fact]
    public void AbortWithoutSession_DoesNotThrow()
    {
        ChatMessage message = new(ChatRole.User, "hello");

        ConversationTurnRunner.RestoreUserMessageOnAbort(null, message);
    }

    /// <summary>无输入轮(助手消息重试)装配阶段被取消:没有用户消息要补,不写任何东西</summary>
    [Fact]
    public void AbortWithoutUserMessage_DoesNothing()
    {
        ChatSession session = new() { IsTransient = true };

        ConversationTurnRunner.RestoreUserMessageOnAbort(session, null);

        Assert.Empty(session.History);
    }
}