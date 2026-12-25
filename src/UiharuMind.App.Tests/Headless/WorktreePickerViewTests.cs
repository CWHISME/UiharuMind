using Avalonia.Controls;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Tools.Worktree;
using UiharuMind.Features.Conversation.SidePanels;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// 右栏 worktree 切换块：没有 worktree 时整块隐藏，有树时列出主工作区与该树，选中即切换会话活目录
/// </summary>
[Collection(HeadlessCollection.Name)]
public sealed class WorktreePickerViewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uiharu-wt-picker-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(Path.Combine(_root, "ws"));
        if (Directory.Exists(worktreesRoot)) Directory.Delete(worktreesRoot, recursive: true);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void NoWorktree_Hidden_AndAppearsAfterTreeCreated() => HeadlessUi.RunAsync(async () =>
    {
        string workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(workspace);
        ChatSession session = new() { IsTransient = true, WorkspacePath = workspace };
        WorktreePickerViewData data = new(() => workspace, () => session);
        WorktreePickerView view = new() { DataContext = data };

        await data.RefreshAsync();
        Assert.False(data.HasWorktrees);
        Assert.Single(data.Options);
        Assert.True(data.Options[0].IsMain);

        // 项目 Worktrees 根下出现一棵树（create 留的标记）
        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(workspace);
        string tree = Path.Combine(worktreesRoot, "feature", "x");
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(tree, WorktreeLayout.MarkerFileName), "test");
        await data.RefreshAsync();

        Assert.True(data.HasWorktrees);
        Assert.Equal(2, data.Options.Count);
        Assert.Contains(data.Options, x => x.Path == tree);

        WorktreeOption option = data.Options.First(x => x.Path == tree);
        await data.SelectCommand.ExecuteAsync(option);
        Assert.Equal(tree, session.EffectiveWorktreeRoot());
        Assert.Equal("feature/x", data.CurrentName);

        await data.SelectCommand.ExecuteAsync(data.Options[0]);
        Assert.Null(session.EffectiveWorktreeRoot());
    });
}
