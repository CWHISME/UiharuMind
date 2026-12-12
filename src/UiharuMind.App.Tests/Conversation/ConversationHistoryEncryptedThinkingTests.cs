using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 回放「加密思考」卡：<b>标记 + 密文两样齐全</b>才补。
///
/// 只有标记的老消息是旧判据留下的——那一版把「usage 报了思考 token」当成「正文被加密」，
/// 明文模型在工具调用发上就是这种形态（实测 deepseek 报 1）。这种消息一条思考内容都没有，
/// 按标记补卡就是凭空冒出一张「加密思考」卡（ADR 0100 修订）。
/// </summary>
public class ConversationHistoryEncryptedThinkingTests
{
    private sealed class StubHost : IConversationItemActionHost
    {
        public ChatSession? Session => null;
        public bool IsGenerating => false;
        public void Rerun(ChatMessage? input) { }
        public void NotifySessionsChanged() { }
        public void NotifyItemsWired() { }
    }

    /// <summary>旧标记（无密文）：回放不补卡——那只是 usage 在报计数</summary>
    [Fact]
    public void Replay_SkipsBodilessCard_WhenOnlyLegacyMarkExists()
    {
        ObservableCollection<ConversationItemBase> items = new();
        ConversationHistoryRenderer renderer = Renderer(items);

        ChatMessage reply = new(ChatRole.Assistant, [new FunctionCallContent("c1", "Read")]);
        ChatMessageAnnotations.WriteThinkingUnavailable(reply, 1);
        List<ChatMessage> history = [new(ChatRole.User, "开工"), reply];

        renderer.Append(history, 0, history.Count, liveTail: false);

        Assert.Empty(items.OfType<ThinkingItem>());
    }

    /// <summary>带密文：卡照补（跨重启不丢那条不变量），标题是没有正文的那种</summary>
    [Fact]
    public void Replay_RestoresBodilessCard_WhenCiphertextIsPresent()
    {
        ObservableCollection<ConversationItemBase> items = new();
        ConversationHistoryRenderer renderer = Renderer(items);

        ChatMessage reply = new(ChatRole.Assistant,
        [
            new TextReasoningContent(string.Empty) { ProtectedData = "BLOB" },
            new FunctionCallContent("c1", "Read"),
        ]);
        ChatMessageAnnotations.WriteThinkingUnavailable(reply, 790);
        List<ChatMessage> history = [new(ChatRole.User, "开工"), reply];

        renderer.Append(history, 0, history.Count, liveTail: false);

        ThinkingItem card = Assert.Single(items.OfType<ThinkingItem>());
        Assert.True(card.IsContentUnavailable);
    }

    /// <summary>
    /// 补画必须幂等：同一条消息画两遍只能留下一张卡。占位卡也是条目，接来源时就该拿到身份
    /// ——没有身份的话判重挡不住，每补一次就多一张「加密思考」卡。
    /// </summary>
    [Fact]
    public void Replay_PlaceholderCard_IsDedupedOnRepeatedCatchUp()
    {
        ObservableCollection<ConversationItemBase> items = new();
        ConversationHistoryRenderer renderer = Renderer(items);

        ChatMessage reply = new(ChatRole.Assistant,
        [
            new TextReasoningContent(string.Empty) { ProtectedData = "BLOB" },
            new TextContent("答"),
        ]);
        ChatMessageAnnotations.WriteThinkingUnavailable(reply, 790);
        List<ChatMessage> history = [new(ChatRole.User, "开工"), reply];

        renderer.AppendPersisted(history, 0, ownTurn: false, streaming: false);
        renderer.AppendPersisted(history, 0, ownTurn: false, streaming: false);

        Assert.Single(items.OfType<ThinkingItem>());
    }

    private static ConversationHistoryRenderer Renderer(ObservableCollection<ConversationItemBase> items)
    {
        ConversationItemSink sink = new(items);
        ConversationItemActions actions = new(items, new StubHost(), new RecordingMessageService(), sink);
        return new ConversationHistoryRenderer(sink, actions, () => null, () => false, () => null, () => null);
    }
}
