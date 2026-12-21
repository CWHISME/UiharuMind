using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UiharuMind.App.Tests.TestDoubles;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Shared.Controls;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 会话头「弹到独立窗口」按钮：页面壳的会话头给这个动作，已经是独立弹窗的那一扇不给——
/// 那里点了只会聚焦自己（与「从这里建群」同一形态，会话级动作只在主页面出现）。
/// 这里量的是控件实际的可见性，不是视图模型上的布尔值。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class OpenInWindowButtonVisibilityTests
{
    private const string IconName = "square-arrow-out-up-right";

    [Fact]
    public void PageHosted_HasSession_ShowsButton() => HeadlessUi.Run(() =>
    {
        ChatSession session = SessionManager.Instance.StartNewSession(AgentCharacter());
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            Window window = Open(vm);
            vm.OnSessionCreated(session);
            Pump(window);

            Assert.True(FindButton(window).IsEffectivelyVisible);
            window.Close();
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    });

    [Fact]
    public void PopupHosted_HidesButton() => HeadlessUi.Run(() =>
    {
        ChatSession session = SessionManager.Instance.StartNewSession(AgentCharacter());
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            vm.IsHostedInStandaloneWindow = true;
            Window window = Open(vm);
            vm.OnSessionCreated(session);
            Pump(window);

            ThemedIconButton button = FindButton(window);
            Assert.False(button.IsVisible);
            Assert.False(button.IsEffectivelyVisible);
            window.Close();
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    });

    [Fact]
    public void TogglingFlag_UpdatesButtonWithoutSessionChange() => HeadlessUi.Run(() =>
    {
        ChatSession session = SessionManager.Instance.StartNewSession(AgentCharacter());
        try
        {
            using ConversationViewModel vm = new(new RecordingMessageService());
            Window window = Open(vm);
            vm.OnSessionCreated(session);
            Pump(window);

            ThemedIconButton button = FindButton(window);
            Assert.True(button.IsEffectivelyVisible);

            vm.IsHostedInStandaloneWindow = true;
            Pump(window);
            Assert.False(button.IsEffectivelyVisible);

            vm.IsHostedInStandaloneWindow = false;
            Pump(window);
            Assert.True(button.IsEffectivelyVisible);
            window.Close();
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }
    });

    private static CharacterData AgentCharacter() => new() { CharacterName = "popup-host", IsAgent = true };

    private static Window Open(ConversationViewModel vm)
    {
        Window window = new() { Width = 900, Height = 640, Content = new ConversationView { DataContext = vm } };
        window.Show();
        Pump(window);
        return window;
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static ThemedIconButton FindButton(Window window) =>
        window.GetVisualDescendants().OfType<ThemedIconButton>()
            .Single(x => x.IconName == IconName);
}
