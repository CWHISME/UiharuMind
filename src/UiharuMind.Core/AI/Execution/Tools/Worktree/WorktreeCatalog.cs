/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

namespace UiharuMind.Core.AI.Execution.Tools.Worktree;

/// <summary>
/// 某个工作区的项目 worktree 清单：git 注册表 ∪ 项目共享 Worktrees 根下的目录 ∪ 额外指定的根
/// （如会话登记的根外落点）。主工作区自身不算；用于右栏切换入口与 worktree 扩展的共同发现逻辑
/// </summary>
public static class WorktreeCatalog
{
    /// <summary>列出项目里的全部 worktree 根（跨会话共享，规范化绝对路径，不含主工作区）</summary>
    /// <param name="workspacePath">主工作区绝对路径；空则为空表</param>
    /// <param name="extraRoots">额外根（会话登记等）；可空</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>排序去重后的 worktree 根</returns>
    public static Task<IReadOnlyList<string>> ListAsync(string? workspacePath,
        IEnumerable<string>? extraRoots = null, CancellationToken cancellationToken = default) =>
        ListAsync(workspacePath, GitWorktreeRunner.Shared, extraRoots, cancellationToken);

    /// <summary>同上，可注入 git 执行器（测试用假 git）</summary>
    internal static async Task<IReadOnlyList<string>> ListAsync(string? workspacePath, IWorktreeGitRunner git,
        IEnumerable<string>? extraRoots = null, CancellationToken cancellationToken = default)
    {
        string mainRoot = Normalize(workspacePath);
        if (mainRoot.Length == 0) return [];
        HashSet<string> roots = new(RootComparer);

        void Add(string? candidate)
        {
            string normalized = Normalize(candidate);
            if (normalized.Length == 0 || RootComparer.Equals(normalized, mainRoot)) return;
            roots.Add(normalized);
        }

        WorktreeGitResult listed = await git
            .RunAsync(mainRoot, ["worktree", "list", "--porcelain"], cancellationToken)
            .ConfigureAwait(false);
        if (listed.Succeeded)
        {
            foreach (string line in listed.Output.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("worktree ", StringComparison.Ordinal))
                    Add(trimmed["worktree ".Length..]);
            }
        }

        if (extraRoots is not null)
        {
            foreach (string extra in extraRoots) Add(extra);
        }

        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(mainRoot);
        if (worktreesRoot.Length > 0 && Directory.Exists(worktreesRoot))
        {
            foreach (string dir in EnumerateWorktreeRoots(worktreesRoot)) Add(dir);
        }

        return roots.OrderBy(x => x, RootComparer).ToList();
    }

    /// <summary>Worktrees 根下递归找 worktree：只认 create 的标记或 .git，找到即停、不下钻进树内部</summary>
    private static IEnumerable<string> EnumerateWorktreeRoots(string root)
    {
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            if (IsWorktreeMarker(dir))
            {
                yield return dir;
                continue;
            }

            List<string> children;
            try
            {
                children = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string child in children) pending.Push(child);
        }
    }

    /// <summary>目录是不是一棵 worktree 的根：create 的标记，或 git worktree 的 .git（文件/目录都算）</summary>
    internal static bool IsWorktreeMarker(string dir) =>
        File.Exists(Path.Combine(dir, WorktreeLayout.MarkerFileName)) ||
        File.Exists(Path.Combine(dir, ".git")) ||
        Directory.Exists(Path.Combine(dir, ".git"));

    /// <summary>路径规范化（绝对化 + 去尾分隔符）；失败返回空串</summary>
    internal static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    internal static StringComparer RootComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
