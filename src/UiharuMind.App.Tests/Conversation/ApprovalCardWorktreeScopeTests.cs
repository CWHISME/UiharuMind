using System.Text.Json;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Stream;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 激活 worktree 后，审批卡的界内判据必须与规则侧同一份：登记带的主工作区作守卫，
/// 否则根外已登记 worktree 里的本地文件页面在卡上被标「每次都问」，规则侧却已放行
/// </summary>
public class ApprovalCardWorktreeScopeTests
{
    private static string TempDir(string tag) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "uiharu-card-" + tag + "-" + Guid.NewGuid().ToString("N")));

    private static ToolApprovalRequestContent Navigate(string url) =>
        new("r1", new FunctionCallContent("c1", ExtensionCalls.CallName, new Dictionary<string, object?>
        {
            ["extension"] = BuiltinExtensions.Browser,
            ["command"] = BuiltinExtensions.CanonicalCommand(BuiltinExtensions.Browser, "navigate"),
            ["arguments"] = JsonSerializer.SerializeToElement(new { url }),
        }));

    private static string UrlOf(string path) => new Uri(path).AbsoluteUri;

    [Fact]
    public void ActiveWorktree_CardScopeMatchesRulesScope()
    {
        string main = TempDir("main");
        string active = TempDir("active");
        string grantedOutside = TempDir("granted");
        string elsewhere = TempDir("elsewhere");

        ChatSession session = new() { IsTransient = true, WorkspacePath = main };
        session.AddSessionApprovedWorktreeRoot(active, main);
        session.AddSessionApprovedWorktreeRoot(grantedOutside, main);
        session.SetActiveWorktreeRoot(active, register: false);

        Assert.Equal(active, session.EffectiveWorkingDirectory);
        AgentPathResolver paths = AgentBuildProfile.PathResolverOf(session);
        string? mainWorkspace = GroupChatSessions.WorkspaceOf(session);
        Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?> grants =
            session.SnapshotSessionApprovedWorktreeRoots;

        // 规则侧（AgentOptionsFactory 同源）：登记守卫用主工作区
        Func<string, bool> inScope = ApprovalModeMapper.InScopePredicate(paths, grants, mainWorkspace);
        string grantedPage = Path.Combine(grantedOutside, "picker.html");
        string outsidePage = Path.Combine(elsewhere, "picker.html");
        Assert.True(inScope(grantedPage));
        Assert.False(inScope(outsidePage));

        // 卡片侧：走 ConversationTranscript 的真实造卡链，透传同一份主工作区守卫
        List<ConversationItemBase> items = [];
        ConversationTranscript transcript = new(items, () => new TextConversationItem(false),
            pathsSource: () => paths,
            worktreeGrantsSource: grants,
            grantWorkspaceRootSource: () => mainWorkspace);
        transcript.Apply(Navigate(UrlOf(grantedPage)));
        ApprovalRequestItem grantedCard = Assert.IsType<ApprovalRequestItem>(Assert.Single(items));

        // 界内文件页面按一般级，不标「每次都问」/「会话级放行」；界外文件照旧标
        Assert.False(grantedCard.NeedsSessionWideApproval);
        Assert.False(grantedCard.AsksEveryTime);

        items.Clear();
        transcript.Apply(Navigate(UrlOf(outsidePage)));
        ApprovalRequestItem outsideCard = Assert.IsType<ApprovalRequestItem>(Assert.Single(items));
        Assert.True(outsideCard.NeedsSessionWideApproval);
    }
}
