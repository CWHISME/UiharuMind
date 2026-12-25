using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Prompts;
using UiharuMind.Core.AI.Execution.Tools.Worktree;
using UiharuMind.Core.Tests.Agent;

namespace UiharuMind.Core.Tests.Execution.Worktree;

/// <summary>
/// 活目录源（ActiveWorktreeRoot）：切换即时生效于文件工具、Shell、审批与后台任务，
/// 而系统提示与工具定义字节不变（前缀缓存不失效）；同时验证工作区守卫与命令语义
/// </summary>
public class ActiveWorktreeTests
{
    private const string Workspace = "/tmp/uiharu-active-ws";

    private static ChatSession NewSession() => new() { IsTransient = true, WorkspacePath = Workspace };

    private static string WorktreeRoot(string name) =>
        Path.GetFullPath(Path.Combine(WorktreeLayout.GetWorktreesRoot(Path.GetFullPath(Workspace)), name));

    private static FunctionCallContent Edit(string filePath) => new("c1", "Edit",
        new Dictionary<string, object?> { ["filePath"] = filePath });

    private sealed class FakeGit : IWorktreeGitRunner
    {
        public Func<string, IReadOnlyList<string>, WorktreeGitResult?>? Handler { get; set; }

        public Task<WorktreeGitResult> RunAsync(string workingDirectory, IReadOnlyList<string> args,
            CancellationToken cancellationToken)
        {
            WorktreeGitResult? result = Handler?.Invoke(workingDirectory, args);
            return Task.FromResult(result ?? new WorktreeGitResult(string.Empty, string.Empty, 0));
        }
    }

    //================= 会话层：有效目录与守卫 =================

    [Fact]
    public void Session_ActiveWorktree_DefaultsToMainAndSwitchesLive()
    {
        ChatSession session = NewSession();
        string root = WorktreeRoot("feature/x");

        Assert.Null(session.EffectiveWorktreeRoot());
        Assert.Equal(Path.GetFullPath(Workspace), session.EffectiveWorkingDirectory);

        session.SetActiveWorktreeRoot(root + Path.DirectorySeparatorChar);
        Assert.Equal(root, session.EffectiveWorktreeRoot());
        Assert.Equal(root, session.EffectiveWorkingDirectory);

        session.SetActiveWorktreeRoot(null);
        Assert.Null(session.EffectiveWorktreeRoot());
        Assert.Equal(Path.GetFullPath(Workspace), session.EffectiveWorkingDirectory);
    }

    [Fact]
    public void Session_ActiveWorktree_InvalidWhenWorkspaceRebound()
    {
        ChatSession session = NewSession();
        session.SetActiveWorktreeRoot(WorktreeRoot("feature/x"));

        session.WorkspacePath = "/tmp/another-workspace";
        Assert.Null(session.EffectiveWorktreeRoot());
        Assert.Equal(Path.GetFullPath("/tmp/another-workspace"), session.EffectiveWorkingDirectory);
    }

    [Fact]
    public void Session_ActiveWorktree_ClearedByRemoveAndClear()
    {
        ChatSession session = NewSession();
        string root = WorktreeRoot("feature/x");
        session.SetActiveWorktreeRoot(root);

        session.RemoveSessionApprovedWorktreeRoot(root);
        Assert.Null(session.EffectiveWorktreeRoot());

        session.SetActiveWorktreeRoot(root);
        session.ClearSessionApprovedWorktreeRoots();
        Assert.Null(session.EffectiveWorktreeRoot());
    }

    [Fact]
    public void Session_ActiveWorktree_InsideWorktreesRoot_NeedsNoGrant()
    {
        ChatSession session = NewSession();
        string root = WorktreeRoot("feature/x");
        session.ActiveWorktreeRoot = root; // 没登记，但落在项目 Worktrees 根内

        Assert.Equal(root, session.EffectiveWorktreeRoot());
    }

    //================= 活路径口径与前缀缓存 =================

    [Fact]
    public void LivePathResolver_FollowsActiveWorktree_AndIgnoresDelegateInEquality()
    {
        string main = Path.GetFullPath(Workspace);
        string tree = Path.GetFullPath("/tmp/uiharu-active-outside-tree");
        ChatSession session = NewSession();
        AgentPathResolver paths = new(main, worktreesRoot: WorktreeLayout.GetWorktreesRoot(main),
            workspaceRootSource: () => session.EffectiveWorkingDirectory);

        Assert.Equal(Path.Combine(main, "src", "A.cs"), paths.Resolve("src/A.cs"));
        Assert.Equal("src/A.cs", paths.ToPortable(Path.Combine(main, "src", "A.cs")));

        session.SetActiveWorktreeRoot(tree);
        Assert.Equal(Path.Combine(tree, "src", "A.cs"), paths.Resolve("src/A.cs"));
        Assert.Equal("src/A.cs", paths.ToPortable(Path.Combine(tree, "src", "A.cs")));
        // 切过去之后，主仓库路径不再回显成相对路径
        Assert.Equal(Path.Combine(main, "src", "A.cs"), paths.ToPortable(Path.Combine(main, "src", "A.cs")));

        Assert.Equal(new AgentPathResolver(main, worktreesRoot: WorktreeLayout.GetWorktreesRoot(main)), paths); // 值相等不比闭包
    }

    [Fact]
    public void ToolPrompt_DoesNotEmbedWorkingDirectory()
    {
        string text = AgentToolPrompts.BuildDirectories(true, "/tmp/should-not-appear", "$DRAFT", "$MEMORY", "$WORKTREES");
        Assert.DoesNotContain("/tmp/should-not-appear", text);
        Assert.Contains("路径默认写相对路径", text);
    }

    [Fact]
    public async Task ShellToolSchema_IdenticalBetweenStaticAndLiveExecutors()
    {
        string dir = Path.GetTempPath();
        await using LocalShellExecutor staticExecutor = ShellExecutorFactory.Create(dir, null);
        await using SwitchableShellExecutor liveExecutor = ShellExecutorFactory.CreateLive(() => dir, null);

        AIFunction staticTool = ShellExecutorFactory.CreateTool(staticExecutor);
        AIFunction liveTool = ShellExecutorFactory.CreateTool(liveExecutor, liveExecutor.ResolvedShellBinary);

        Assert.Equal(staticTool.Name, liveTool.Name);
        Assert.Equal(staticTool.Description, liveTool.Description);
        Assert.Equal(JsonSerializer.Serialize(staticTool.JsonSchema), JsonSerializer.Serialize(liveTool.JsonSchema));
    }

    [Fact]
    public async Task SwitchableShellExecutor_RunsInCurrentDirectory()
    {
        string dirA = Path.Combine(Path.GetTempPath(), "uiharu-switch-a-" + Guid.NewGuid().ToString("N")[..8]);
        string dirB = Path.Combine(Path.GetTempPath(), "uiharu-switch-b-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        string current = dirA;
        try
        {
            await using SwitchableShellExecutor executor =
                ShellExecutorFactory.CreateLive(() => current, null, ShellExecutorFactory.Create(dirA, null).ResolvedShellBinary);

            string outA = (await executor.RunAsync("pwd", TestContext.Current.CancellationToken)).FormatForModel();
            current = dirB;
            string outB = (await executor.RunAsync("pwd", TestContext.Current.CancellationToken)).FormatForModel();

            Assert.Contains(Path.GetFileName(dirA), outA);
            Assert.Contains(Path.GetFileName(dirB), outB);
        }
        finally
        {
            Directory.Delete(dirA, recursive: true);
            Directory.Delete(dirB, recursive: true);
        }
    }

    //================= 审批边界 =================

    [Fact]
    public async Task Approval_ActiveWorktreeInScope_MainRepoRequiresApproval()
    {
        string main = Path.GetFullPath(Workspace);
        string tree = WorktreeRoot("feature/x");
        string draft = Path.Combine(Path.GetTempPath(), "uiharu-active-draft");
        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(main);
        string outsideGranted = Path.GetFullPath("/tmp/uiharu-outside-granted");
        ChatSession session = NewSession();
        session.SetActiveWorktreeRoot(tree);
        session.AddSessionApprovedWorktreeRoot(outsideGranted);

        List<Func<ToolAutoApprovalRuleContext, ValueTask<bool>>> rules = ApprovalModeMapper.BuildRules(
            EAgentPermissionMode.AutoEdit, main, approvedWriteRoot: draft,
            sessionWorktreeRootsSource: () => session.SnapshotSessionApprovedWorktreeRoots(),
            worktreesRoot: worktreesRoot,
            effectiveWorkspaceRootSource: () => session.EffectiveWorkingDirectory,
            grantWorkspaceRoot: main);

        Assert.True(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(tree, "src", "A.cs"))));
        Assert.True(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(draft, "x.py"))));
        Assert.True(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(worktreesRoot, "other", "A.cs"))));
        Assert.True(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(outsideGranted, "A.cs"))));
        // 主工作区不再是自动界内：想改它必须显式绝对路径并过审批
        Assert.False(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(main, "src", "A.cs"))));

        // 切回主工作区后恢复：主工作区界内，无关的盘上位置仍要审批
        session.SetActiveWorktreeRoot(null);
        Assert.True(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit(Path.Combine(main, "src", "A.cs"))));
        Assert.False(await ApprovalRuleProbe.IsApprovedAsync(rules, Edit("/tmp/elsewhere/x.cs")));
    }

    //================= 命令与扩展 =================

    [Fact]
    public async Task Use_SwitchesBackToMainAndToKnownTree()
    {
        ChatSession session = NewSession();
        string tree = WorktreeRoot("feature/x");
        FakeGit git = new()
        {
            Handler = (_, args) => args is ["worktree", "list", "--porcelain"]
                ? new WorktreeGitResult($"worktree {Path.GetFullPath(Workspace)}\nworktree {tree}\n", string.Empty, 0)
                : null,
        };
        WorktreeGitService service = new(git);
        CancellationToken ct = TestContext.Current.CancellationToken;

        string switched = await service.UseAsync(session, "$WORKTREES/feature/x", ct);
        Assert.Contains("已切换 worktree", switched);
        Assert.Equal(tree, session.EffectiveWorktreeRoot());

        string back = await service.UseAsync(session, "main", ct);
        Assert.Contains("已切回主工作区", back);
        Assert.Null(session.EffectiveWorktreeRoot());

        // 切到陌生树要报错
        Assert.Contains("Error:", await service.UseAsync(session, "/tmp/does-not-exist-wt", ct));
    }

    [Fact]
    public async Task Create_AndSet_ActivateTheWorktree()
    {
        ChatSession session = NewSession();
        string tree = WorktreeRoot("feature/x");
        string mainFull = Path.GetFullPath(Workspace);
        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(mainFull);
        FakeGit git = new()
        {
            Handler = (dir, args) =>
            {
                if (args is ["rev-parse", "--verify", _])
                    return new WorktreeGitResult(string.Empty, "unknown", 128);
                if (args is ["rev-parse", "--show-toplevel"])
                    return new WorktreeGitResult(tree + "\n", string.Empty, 0);
                if (args is ["rev-parse", "--git-common-dir"])
                {
                    bool isLinked = dir.StartsWith(worktreesRoot, StringComparison.OrdinalIgnoreCase);
                    return new WorktreeGitResult(isLinked
                        ? Path.Combine(mainFull, ".git", "worktrees", "x")
                        : Path.Combine(mainFull, ".git"), string.Empty, 0);
                }

                return null;
            },
        };
        WorktreeGitService service = new(git);
        CancellationToken ct = TestContext.Current.CancellationToken;

        string created = await service.CreateAsync(session, "feature/x", null, null, tree, ct);
        Assert.False(created.StartsWith("Error:"), created);
        Assert.Equal(tree, session.ActiveWorktreeRoot);
        Assert.Contains(tree, session.SnapshotSessionApprovedWorktreeRoots().Select(x => x.Root));
        Assert.Equal(tree, session.EffectiveWorktreeRoot());

        await service.UseAsync(session, "main", ct);
        Assert.Null(session.EffectiveWorktreeRoot());

        // Set 要求目录真实存在（假 git 不会建盘），补一个空目录再认领
        Directory.CreateDirectory(tree);
        try
        {
            string claimed = await service.SetAsync(session, "$WORKTREES/feature/x", ct);
            Assert.False(claimed.StartsWith("Error:"), claimed);
            Assert.Equal(tree, session.EffectiveWorktreeRoot());
        }
        finally
        {
            Directory.Delete(tree, recursive: true);
        }
    }

    [Fact]
    public async Task Status_ReportsCurrentEffectiveDirectory()
    {
        ChatSession session = NewSession();
        string tree = WorktreeRoot("feature/x");
        session.SetActiveWorktreeRoot(tree);

        string text = await new WorktreeGitService(new FakeGit())
            .StatusAsync(session, TestContext.Current.CancellationToken);
        Assert.Contains($"当前有效工作目录（相对路径基准）：{tree}", text);
        Assert.Contains("[当前]", text);

        string reset = WorktreeGitService.Reset(session, null);
        Assert.Contains("已切回主工作区", reset);
        Assert.Null(session.EffectiveWorktreeRoot());
    }

    [Fact]
    public void WorktreeExtension_CommandsIncludeUseAndReset()
    {
        Assert.Contains((BuiltinExtensions.WorktreeUse, WorktreeTools.UseToolName),
            WorktreeExtension.Spec.CommandNames);
        Assert.Contains((BuiltinExtensions.WorktreeReset, WorktreeTools.ResetToolName),
            WorktreeExtension.Spec.CommandNames);
        Assert.Equal(8, WorktreeTools.Create(() => NewSession()).Count);
    }
}
