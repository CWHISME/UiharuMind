/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

namespace UiharuMind.Core.AI.Execution;

/// <summary>
/// worktree 落盘的磁盘布局：<b>项目级共享</b>，与记忆（<see cref="MemoryLayout"/>）同一棵家目录
/// （<c>Data/Agent/Workspaces/{工作区}_{哈希}/Worktrees/</c>）。跨会话共享、跟工作区走——
/// 换绑工作区就换一棵，旧的不搬不删。
///
/// 刻意不落进仓库兄弟目录：那会散在用户磁盘上、换机器还得搬；落数据目录里
/// 与草稿、记忆同进退，且天然在会话工作目录之外——审批上按当前工作区算作界内（见
/// <see cref="ApprovalModeMapper.InScopePredicate"/>），根内写入无需登记。
/// </summary>
public static class WorktreeLayout
{
    /// <summary>家目录下的子目录名</summary>
    public const string FolderName = "Worktrees";

    /// <summary>
    /// 纯副本根目录下的标记文件：create 时写入，枚举 worktree 只认带它的目录。
    /// 不用「目录里有文件」猜——那会把只有子目录的树漏掉、把容器的子目录误当树（sync/remove 会写错地方）。
    /// 放在根内、不排除在复制之外的话会被同步带进副本，故 create 在复制完成后才写。
    /// </summary>
    public const string MarkerFileName = ".uiharu-worktree";

    /// <summary>
    /// 某个工作区的 worktree 根目录
    /// </summary>
    /// <param name="workspacePath">会话绑定的工作目录；未绑定为 null 或空串</param>
    /// <returns>根目录绝对路径；无工作区时为空串</returns>
    public static string GetWorktreesRoot(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return string.Empty;
        return Path.Combine(MemoryLayout.RootPath, WorkspaceSegment.From(workspacePath), FolderName);
    }
}
