using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 空态经 OnSessionCreated 转成会话时发出的两类契约：输入草稿的消费信号（带新会话形态），
/// 以及头部派生值的变更通知（按「有没有会话」显示的按钮靠它刷出来）。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class EmptyDraftConsumedTests
{
    [Fact]
    public void SessionCreatedFromEmpty_RaisesWithSessionForm()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession created = SessionManager.Instance.StartNewSession(
                new CharacterData { CharacterName = "draft-form", IsAgent = true });
            try
            {
                using ConversationViewModel vm = new(new RecordingMessageService());
                vm.NewSessionIsAgentForm = true;
                List<bool> forms = new();
                vm.EmptyDraftConsumed += forms.Add;

                vm.OnSessionCreated(created);

                Assert.Equal([true], forms);
            }
            finally
            {
                SessionManager.Instance.Delete(created.SessionId);
            }
        });
    }

    /// <summary>
    /// 首轮建出会话后，头部的派生值必须跟着刷一次。此前只有装载已有会话那条路
    /// （LoadSessionAsync）发通知，OnSessionCreated 漏了——会话编号与「弹到独立窗口」
    /// 按钮一直停在空态，切走再切回才出现（见 NotifySessionIdentityChanged）。
    /// </summary>
    [Fact]
    public void SessionCreatedFromEmpty_NotifiesHeaderDerivedValues()
    {
        HeadlessUi.Run(() =>
        {
            ChatSession created = SessionManager.Instance.StartNewSession(
                new CharacterData { CharacterName = "header-refresh", IsAgent = true });
            try
            {
                using ConversationViewModel vm = new(new RecordingMessageService());
                List<string> changed = [];
                vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

                Assert.Equal(string.Empty, vm.SessionIdFull);
                vm.OnSessionCreated(created);

                Assert.Equal(created.SessionId, vm.SessionIdFull);
                Assert.Contains(nameof(ConversationViewModel.SessionIdFull), changed);
                Assert.Contains(nameof(ConversationViewModel.SessionIdShort), changed);
                Assert.Contains(nameof(ConversationViewModel.CanCreateGroupFromHere), changed);
                Assert.Contains(nameof(ConversationViewModel.IsSubSession), changed);
            }
            finally
            {
                SessionManager.Instance.Delete(created.SessionId);
            }
        });
    }
}
