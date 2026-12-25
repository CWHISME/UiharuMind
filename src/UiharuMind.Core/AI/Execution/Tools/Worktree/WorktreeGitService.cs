/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Diagnostics;
using System.Text;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;

namespace UiharuMind.Core.AI.Execution.Tools.Worktree;

/// <summary>
/// worktree 扩展的业务逻辑：创建（自动拉取/子模块/软链接）、登记（免审批）与切换有效工作目录。
/// 唯一依赖是 <see cref="IWorktreeGitRunner"/>，因此命令序列与判定都可单测。
///
/// 边界刻意收在这里：<b>不动系统提示</b>——create/set/use 把 worktree 根记进会话的
/// <see cref="ChatSession.SessionApprovedWorktreeRoots"/> 并设 <see cref="ChatSession.ActiveWorktreeRoot"/>，
/// 活目录源、审批规则每次现取，于是「切过去 / 切回来」动态生效，无需重建装配、不破前缀缓存。
/// 项目级共享的 list/status/sync/remove 一律按主工作区算（见 <see cref="WorkspaceOf"/>），
/// 否则切换后 create 会基于 worktree 再建嵌套树。
///
/// worktree 落盘是项目级共享，list/status/sync/remove 一律从共享集合取目标（见
/// <see cref="CollectProjectWorktreesAsync"/>）；落在项目 Worktrees 根内的写入天然免审批，
/// 会话登记只覆盖根外落点（set 接管的目录），不是可见性边界。
/// </summary>
internal sealed class WorktreeGitService
{
    private readonly IWorktreeGitRunner _git;
    private readonly Func<bool> _symlinkProbe;
    private readonly Func<string, string, bool> _junction; //链接文件绝对路径、目标绝对路径 → 建成了

    public WorktreeGitService(IWorktreeGitRunner git, Func<bool>? symlinkProbe = null,
        Func<string, string, bool>? junction = null)
    {
        _git = git;
        // 探测平台能否建真符号链接（Windows 要开发者模式/管理员）；测试注入假探针
        _symlinkProbe = symlinkProbe ?? SymlinksSupported;
        // 建不了真符号链接时的目录别名（Windows junction 免权限）；测试注入假创建器
        _junction = junction ?? CreateJunction;
    }

    /// <summary>会话的有效工作区：群成员跟群走（GroupChatSessions.WorkspaceOf），其余取自己绑的</summary>
    private static string? WorkspaceOf(ChatSession session) => GroupChatSessions.WorkspaceOf(session);

    /// <summary>
    /// 一键创建 worktree：拉取 → 建树 → 子模块 → 软链接，然后登记为免审批
    /// </summary>
    /// <param name="session">会话（读工作目录、写登记）</param>
    /// <param name="name">worktree 目录名，同时默认作新分支名</param>
    /// <param name="baseBranch">基于的分支/提交；缺省当前 HEAD</param>
    /// <param name="branch">新分支名；缺省同 name（已存在则直接检出，不新建）</param>
    /// <param name="directory">落盘目录；缺省为数据目录里项目共享的 Worktrees 下（跟 memory 同家）</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> CreateAsync(ChatSession session, string? name, string? baseBranch,
        string? branch, string? directory, CancellationToken cancellationToken)
    {
        string workspace = WorkspaceOf(session)?.Trim() ?? string.Empty;
        if (workspace.Length == 0) return "Error: 会话没有绑定工作目录，无法创建 worktree。";
        string safeName = (name ?? string.Empty).Trim();
        if (safeName.Length == 0) return "Error: name 必填（worktree 目录名，同时默认作新分支名）。";

        string workspaceFull = Full(workspace, "工作目录");
        if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";

        // directory 是落盘路径：git 场景建出来的树天然属于本仓库，纯副本是工作目录内容的拷贝，
        // 都不需要把落点锁在 Worktrees 根内——真正的守卫是下面“目标必须为空/不存在”（不能把已有目录变免审批）。
        // 相对 directory 按工作目录解析（directory: "feature/foo" → <工作目录>/feature/foo）
        string target;
        if (string.IsNullOrWhiteSpace(directory))
        {
            target = DefaultDirectory(workspaceFull, safeName);
        }
        else
        {
            (target, string directoryError) = ResolvePath(workspaceFull, directory.Trim());
            if (target.Length == 0) return $"Error: directory 解析不了：{directoryError}";
        }

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            return $"Error: 目标目录已存在且非空：{target}。换一个 name 或 directory。";

        string branchName = string.IsNullOrWhiteSpace(branch) ? safeName : branch.Trim();

        // 工作目录是不是 git 仓库：不是就走「纯副本」——worktree 是通用隔离副本，git 只是有则锦上添花
        // （分支/拉取/子模块/软链接都只在真有 git 时处理，不应该是前提）
        WorktreeGitResult repoCheck = await _git.RunAsync(workspaceFull, ["rev-parse", "--git-common-dir"], cancellationToken)
            .ConfigureAwait(false);
        if (!repoCheck.Succeeded)
        {
            return await CreateCopyWorktreeAsync(session, workspaceFull, target, cancellationToken).ConfigureAwait(false);
        }

        (string? error, List<string> steps, string branchNote) = await CreateGitWorktreeAsync(
            workspaceFull, target, branchName, baseBranch, cancellationToken).ConfigureAwait(false);
        if (error != null) return error;

        session.AddSessionApprovedWorktreeRoot(target);
        session.SetActiveWorktreeRoot(target, register: false);
        return $"已创建 worktree：{Display(workspaceFull, target)}\n" +
               $"分支：{branchName}（{branchNote}）\n" +
               $"步骤：\n  " + string.Join("\n  ", steps) + "\n" +
               "它落在项目 Worktrees 根内，里面的文件写入天然免审批（AutoEdit/FullAuto 档）；" +
               "登记只标记本会话认领（决定无参 worktree.sync 的范围），子代理派活时继承。\n" +
               ShorthandNote(workspaceFull) +
               $"本会话已切换到这棵树：相对路径、Shell、文件工具与后台任务都以 {target} 为基准；" +
               "草稿目录 $DRAFT 与记忆目录 $MEMORY 都不变。\n" +
               "用 worktree.use main 切回主工作区，worktree.status 查询当前基准，worktree.list 看每个树的上次修改时间。";
    }

    /// <summary>
    /// git 仓库的 create：拉取 → 建树 → 子模块 → 软链接。返回要展示的步骤与分支说明；出错时 Error 非空
    /// </summary>
    /// <returns>Error（非空即失败）、Steps、BranchNote</returns>
    private async Task<(string? Error, List<string> Steps, string BranchNote)> CreateGitWorktreeAsync(
        string workspaceFull, string target, string branchName, string? baseBranch, CancellationToken cancellationToken)
    {
        List<string> steps = [];
        // 平台能力先探一次：可建真符号链接的平台保持原行为（add 直接按 core.symlinks 检出真链接）；
        // 不能建的（Windows 无开发者模式/管理员）add 带 -c core.symlinks=false 按普通文件形态检出，
        // 避免全量检出符号链接时撞权限墙（如 MyStory 顶层 Content/Art）。-c 只对该命令生效、不写任何配置
        bool canSymlink = _symlinkProbe();

        // 1) 拉取：无远程不算失败（继续基于本地创建），有远程拉到最新再建
        WorktreeGitResult fetch = await _git.RunAsync(workspaceFull, ["fetch", "origin", "--prune", "--tags"], cancellationToken)
            .ConfigureAwait(false);
        steps.Add(fetch.Succeeded
            ? "已拉取 origin（fetch --prune --tags）"
            : $"拉取 origin 未完成（{Brief(fetch)}）；继续基于本地创建");

        // 2) 建树：同名分支已存在就检出现有分支（不新建，忽略 base）；否则新建
        //    （优先跟踪 origin/ 上同名的，其次才从 base 创建）
        string branchNote;
        WorktreeGitResult branchCheck = await _git.RunAsync(workspaceFull,
            ["rev-parse", "--verify", $"refs/heads/{branchName}"], cancellationToken).ConfigureAwait(false);
        WorktreeGitResult add;
        if (branchCheck.Succeeded)
        {
            add = await _git.RunAsync(workspaceFull, canSymlink
                ? ["worktree", "add", target, branchName]
                : ["-c", "core.symlinks=false", "worktree", "add", target, branchName],
                cancellationToken).ConfigureAwait(false);
            branchNote = "已存在同名分支，直接检出";
        }
        else
        {
            // 定基准：先认本地，其次 origin/<base>，缺省 HEAD
            string baseRef = "HEAD";
            if (!string.IsNullOrWhiteSpace(baseBranch))
            {
                string wanted = baseBranch.Trim();
                WorktreeGitResult local = await _git.RunAsync(workspaceFull, ["rev-parse", "--verify", wanted], cancellationToken)
                    .ConfigureAwait(false);
                if (local.Succeeded)
                {
                    baseRef = wanted;
                }
                else
                {
                    WorktreeGitResult remote = await _git.RunAsync(workspaceFull,
                        ["rev-parse", "--verify", $"origin/{wanted}"], cancellationToken).ConfigureAwait(false);
                    if (!remote.Succeeded)
                    {
                        return ($"Error: 找不到 base '{wanted}'（本地与 origin/ 都没有）。" +
                                "确认分支名，或先 fetch 一次再试。", steps, string.Empty);
                    }

                    baseRef = $"origin/{wanted}";
                }
            }

            WorktreeGitResult originCheck = await _git.RunAsync(workspaceFull,
                ["rev-parse", "--verify", $"origin/{branchName}"], cancellationToken).ConfigureAwait(false);
            if (originCheck.Succeeded)
            {
                add = await _git.RunAsync(workspaceFull, canSymlink
                    ? ["worktree", "add", "-b", branchName, target, $"origin/{branchName}"]
                    : ["-c", "core.symlinks=false", "worktree", "add", "-b", branchName, target, $"origin/{branchName}"],
                    cancellationToken).ConfigureAwait(false);
                branchNote = $"新建本地分支 {branchName}，跟踪 origin/{branchName}";
            }
            else
            {
                add = await _git.RunAsync(workspaceFull, canSymlink
                    ? ["worktree", "add", "-b", branchName, target, baseRef]
                    : ["-c", "core.symlinks=false", "worktree", "add", "-b", branchName, target, baseRef],
                    cancellationToken).ConfigureAwait(false);
                branchNote = $"新建分支 {branchName}，基于 {baseRef}";
            }
        }

        if (!add.Succeeded)
        {
            return ($"Error: 创建 worktree 失败：{Brief(add)}", steps, string.Empty);
        }

        steps.Add($"已创建 worktree {target}（{branchNote}）");

        // 3) 子模块：先本地（主工作区已检出的直接 clone，快且离线），剩下的才走网络兜底；带 git 身份的都建同名分支
        steps.AddRange(await PopulateSubmodulesAsync(workspaceFull, target, branchName, cancellationToken)
            .ConfigureAwait(false));

        // 4) 软链接：仓库顶层有 120000 模式（符号链接）才处理。
        //    修复只对这张 worktree 生效：extensions.worktreeConfig 只开树的开关、--worktree 只写这棵树；
        //    绝不改仓库级 core.symlinks（那会把主工作区一起翻）。
        //    平台不支持真符号链接（Windows 未开开发者模式/管理员）时不强修：
        //    checkout-index 会先删普通文件再建链接，失败即丢文件（实测），保持普通文件形态更可靠；
        //    其中目标是目录的条目改用 junction 重建（Windows 免权限别名），资源路径仍可访问。
        //    子模块仓库自身的符号链接不在本次处理范围（clone/update 继承主配置，需开发者模式）
        WorktreeGitResult modes = await _git.RunAsync(target, ["ls-files", "-s"], cancellationToken).ConfigureAwait(false);
        if (modes.Succeeded && HasSymlinkMode(modes.Output))
        {
            if (!canSymlink)
            {
                int junctions = await MaterializeDirectoryLinksAsync(target, SymlinkPathsOf(modes.Output), cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(junctions > 0
                    ? $"仓库含符号链接（120000）但当前平台不能创建真符号链接（Windows 需开发者模式/管理员）；" +
                      $"其中 {junctions} 个指向目录的链接已改用 junction 重建，资源路径保持可用；" +
                      "文件类链接保持普通文件形态。junction 会让 git status 把这几条报成已删除，提交时别带上它们。"
                    : "仓库含符号链接（120000）但当前平台不能创建真符号链接（Windows 需开发者模式/管理员）；" +
                      "保持与主工作区一致的普通文件形态，未改动仓库级 core.symlinks。");
            }
            else
            {
                WorktreeGitResult worktreeCfg = await _git.RunAsync(target,
                    ["config", "extensions.worktreeConfig", "true"], cancellationToken).ConfigureAwait(false);
                WorktreeGitResult symlinkCfg = await _git.RunAsync(target,
                    ["config", "--worktree", "core.symlinks", "true"], cancellationToken).ConfigureAwait(false);
                WorktreeGitResult checkout = await _git.RunAsync(target, ["checkout-index", "-f", "-a"], cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(worktreeCfg.Succeeded && symlinkCfg.Succeeded && checkout.Succeeded
                    ? "软链接已修复（仅此 worktree 开启 core.symlinks=true 并重新落盘）"
                    : $"软链接修复未完成：{Brief(worktreeCfg)}；{Brief(symlinkCfg)}；{Brief(checkout)}");
            }
        }

        return (null, steps, branchNote);
    }

    /// <summary>
    /// 子模块：主工作区已检出的子模块先本地 <c>git clone</c>（本地路径默认硬链接 objects，秒级、离线、保留 git 身份），
    /// 再 <c>submodule absorbgitdirs</c> 收编；主工作区没检出的（含嵌套）才走 <c>submodule update --init --recursive</c>
    /// 联网兜底（对已填好的子模块是空检查、不会重拉）；带 git 身份的子模块在目标 commit 上建同名分支，
    /// 免得在 detached HEAD 上干活。返回要展示的步骤
    /// </summary>
    /// <param name="workspaceFull">主工作区（子模块内容的来源）</param>
    /// <param name="target">新的 worktree 根</param>
    /// <param name="branchName">新建的分支名（与 worktree 分支同名）</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>步骤文本</returns>
    private async Task<List<string>> PopulateSubmodulesAsync(string workspaceFull, string target, string branchName,
        CancellationToken cancellationToken)
    {
        List<string> steps = [];

        // 子模块清单从新树（跟着检出分支）的 .gitmodules 读；失败/无子模块就跳过，直接走网络兜底
        WorktreeGitResult list = await _git.RunAsync(target,
            ["config", "-z", "--file", ".gitmodules", "--get-regexp", "^submodule\\..*\\.path$"],
            cancellationToken).ConfigureAwait(false);
        List<string> paths = list.Succeeded ? ParseSubmodulePaths(list.Output).ToList() : [];

        // 1) 本地复制：主工作区已检出的子模块 → 本地 clone（快、离线、git 身份完整）
        List<string> cloned = [];
        foreach (string path in paths)
        {
            string src = Path.Combine(workspaceFull, path);
            string dst = Path.Combine(target, path);
            if (IsPopulatedSubmodule(dst)) continue;  // 新树里已有 git 身份，不动
            if (!IsPopulatedSubmodule(src)) continue;  // 主工作区没检出它 → 交给网络兜底

            WorktreeGitResult clone = await _git.RunAsync(target, ["clone", "--quiet", src, dst],
                cancellationToken).ConfigureAwait(false);
            if (clone.Succeeded) cloned.Add(path);
            else steps.Add($"子模块 {path} 本地复制未完成：{Brief(clone)}（将走网络兜底）");
        }

        if (cloned.Count > 0)
        {
            // 把克隆出的 .git 目录收编进本 worktree 的 modules/（与 git 自建布局一致）；失败不致命，就地 .git 也能用
            WorktreeGitResult absorb = await _git.RunAsync(target, ["submodule", "absorbgitdirs"],
                cancellationToken).ConfigureAwait(false);
            steps.Add(absorb.Succeeded
                ? $"{cloned.Count} 个子模块已从主工作区本地复制：{string.Join("、", cloned)}"
                : $"{cloned.Count} 个子模块已从主工作区本地复制，但收编未完成：{Brief(absorb)}");
        }

        // 2) 网络兜底：主工作区没检出的子模块按原样拉取；本地已填好的子模块在此是空检查，不会重拉
        WorktreeGitResult submodule = await _git.RunAsync(target, ["submodule", "update", "--init", "--recursive"],
            cancellationToken).ConfigureAwait(false);
        steps.Add(submodule.Succeeded
            ? "子模块已就绪（submodule update --init --recursive 仅作剩余项兜底）"
            : $"子模块补充拉取未完成：{Brief(submodule)}");

        // 3) 带 git 身份的子模块（本地克隆或网络拉成功的）：在目标 commit 上建同名分支
        //    （已存在且同 commit 就切过去；已存在但不同 commit 不强切，避免把父仓库 gitlink 弄脏）
        List<string> branched = [];
        foreach (string path in paths)
        {
            string subDir = Path.Combine(target, path);
            if (!IsPopulatedSubmodule(subDir)) continue;

            WorktreeGitResult head = await _git.RunAsync(subDir, ["rev-parse", "--verify", "HEAD"],
                cancellationToken).ConfigureAwait(false);
            WorktreeGitResult existing = await _git.RunAsync(subDir, ["rev-parse", "--verify", $"refs/heads/{branchName}"],
                cancellationToken).ConfigureAwait(false);
            if (existing.Succeeded)
            {
                if (head.Succeeded && existing.Output.Trim().Equals(head.Output.Trim(), StringComparison.Ordinal))
                {
                    WorktreeGitResult sw = await _git.RunAsync(subDir, ["switch", branchName], cancellationToken)
                        .ConfigureAwait(false);
                    if (sw.Succeeded) branched.Add($"{path}@{branchName}");
                }
            }
            else if (head.Succeeded)
            {
                WorktreeGitResult sw = await _git.RunAsync(subDir, ["switch", "-c", branchName], cancellationToken)
                    .ConfigureAwait(false);
                if (sw.Succeeded) branched.Add($"{path}@{branchName}");
            }
        }

        if (branched.Count > 0)
            steps.Add($"子模块已检出分支：{string.Join("、", branched)}");
        return steps;
    }

    /// <summary>主工作区的子模块是否已检出（有 .git 文件/目录才算，空 gitlink 目录不算）</summary>
    private static bool IsPopulatedSubmodule(string path)
    {
        if (!Directory.Exists(path)) return false;
        string gitMarker = Path.Combine(path, ".git");
        return File.Exists(gitMarker) || Directory.Exists(gitMarker);
    }

    /// <summary><c>git config -z --file .gitmodules --get-regexp '^submodule\..*\.path$'</c>
    /// 的输出（key NUL value NUL …）解析成子模块路径</summary>
    private static IEnumerable<string> ParseSubmodulePaths(string output)
    {
        string[] parts = output.Split('\0');
        for (int i = 0; i + 1 < parts.Length; i += 2)
        {
            if (!parts[i].EndsWith(".path", StringComparison.Ordinal)) continue;
            string path = parts[i + 1].Trim();
            if (path.Length == 0) continue;
            if (Path.IsPathRooted(path) || path.Split('/', '\\').Contains("..")) continue; // 防越界
            yield return path;
        }
    }

    /// <summary>ls-files -s 的输出里有没有 120000 模式（符号链接）</summary>
    private static bool HasSymlinkMode(string output) => output.Split('\n').Any(line =>
        line.TrimStart().StartsWith("120000", StringComparison.Ordinal));

    /// <summary>从 ls-files -s 输出里取出所有 120000（符号链接）条目的仓库相对路径。
    /// 只认非引号形式的路径：文件名含 TAB/LF/引号/反斜杠时 git 会输出 C 风格引号路径（如 "dir/art"），
    /// 这类条目解析不出、保持普通文件形态——仓库里目录链接极少用这种名字，作已知边界。
    /// 与子模块解析同一道越界守卫：根路径或含 <c>..</c> 分量的条目不碰，杜绝把 junction 建到 worktree 外</summary>
    internal static IReadOnlyList<string> SymlinkPathsOf(string output) => output.Split('\n')
        .Select(line => line.Trim())
        .Where(line => line.StartsWith("120000", StringComparison.Ordinal))
        .Select(line => line.Split('\t', 2) is { Length: 2 } parts ? parts[1].Trim() : string.Empty)
        .Where(path => path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('/', '\\').Contains(".."))
        .ToList();

    /// <summary>
    /// 平台建不了真符号链接时，把普通文件形态的链接条目里<b>指向目录</b>的那些重建为
    /// junction（Windows 免权限的目录别名）：资源路径保持可用，主工作区的目录随改随见。
    /// 文件类链接与目标解析不了/不是目录的保持普通文件形态。每个失败都只是跳过，不影响整体
    /// </summary>
    /// <param name="target">worktree 根</param>
    /// <param name="symlinkPaths">仓库内 120000 条目的路径</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>重建成功的条数</returns>
    internal async Task<int> MaterializeDirectoryLinksAsync(string target, IReadOnlyList<string> symlinkPaths,
        CancellationToken cancellationToken)
    {
        int created = 0;
        foreach (string path in symlinkPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string linkFile = Path.Combine(target, path);
                if (!File.Exists(linkFile)) continue; //普通文件形态的链接文件（内容是目标路径）
                string raw = File.ReadAllText(linkFile);
                // 只剥换行不剥合法空格：Unix 上链接目标首尾可以有空格
                string resolved = ResolveLinkTarget(raw.Trim('\r', '\n'),
                    Path.GetDirectoryName(linkFile) ?? target);
                if (resolved.Length == 0 || !Directory.Exists(resolved)) continue; //目标不是目录/不存在

                File.Delete(linkFile);
                bool junctioned;
                try
                {
                    junctioned = _junction(linkFile, resolved);
                }
                catch
                {
                    junctioned = false; //注入的创建器可能抛：与返回 false 同口径，走写回
                }

                if (junctioned)
                {
                    created++;
                }
                else
                {
                    // 先删后建失败：把原普通文件写回，保持「普通文件形态」而非让该路径凭空消失
                    File.WriteAllText(linkFile, raw);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                //单个链接重建失败：跳过，不拖累整体
            }
        }

        return created;
    }

    /// <summary>
    /// 解析链接文件里存的目标路径成绝对路径。git 建于 Git Bash 的链接目标可能是
    /// <c>/f/MyProject/…</c> 这种盘符风格（Windows 的 .NET 会误判成当前盘根），转成 <c>F:\…</c>
    /// </summary>
    /// <param name="raw">链接文件内容（目标路径字符串）</param>
    /// <param name="linkDir">链接文件所在目录（相对目标按它解析）</param>
    /// <returns>绝对路径；解析不了为空串</returns>
    private static string ResolveLinkTarget(string raw, string linkDir)
    {
        if (raw.Length == 0) return string.Empty;
        string candidate = raw;
        if (OperatingSystem.IsWindows() && ConvertGitBashDrivePath(raw) is { } converted)
        {
            candidate = converted;
        }
        else if (OperatingSystem.IsWindows() && raw[0] == '/')
        {
            // /tmp/x 这类非盘符的 Git Bash 绝对路径：.NET 会落到当前盘根，多半是错的，跳过
            return string.Empty;
        }

        if (!Path.IsPathRooted(candidate)) candidate = Path.Combine(linkDir, candidate);
        try
        {
            return Path.GetFullPath(candidate);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>把 Git Bash 风格 <c>/f/…</c> 转成盘符 <c>F:\…</c>；不是这种形态返回 null</summary>
    internal static string? ConvertGitBashDrivePath(string raw)
    {
        if (raw.Length < 3 || raw[0] != '/' || !char.IsAsciiLetter(raw[1]) || raw[2] != '/') return null;
        return $"{char.ToUpperInvariant(raw[1])}:{raw[2..].Replace('/', '\\')}";
    }

    /// <summary>默认的 junction 创建器：cmd 原生 mklink /J（Windows 免权限）。
    /// 用 ArgumentList 传参，路径带空格也不会有引号问题</summary>
    private static bool CreateJunction(string linkFile, string target)
    {
        try
        {
            ProcessStartInfo psi = new("cmd.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkFile);
            psi.ArgumentList.Add(target);
            using Process? process = Process.Start(psi);
            if (process == null) return false;
            // 超时就把进程树杀掉，不留下一个事后才建出 junction 的孤儿 cmd（会与原文件写回冲突）
            if (!process.WaitForExit(15_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 杀不掉也不影响结论：按失败处理，外层会写回普通文件
                }

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// 平台能否创建真符号链接：Windows 需开发者模式或管理员权限；macOS/Linux 恒真。
    /// 建一个临时文件+链接再删掉来探测，探测本身不做任何仓库级改动
    /// </summary>
    internal static bool SymlinksSupported()
    {
        string dir = Path.Combine(Path.GetTempPath(), "uiharu-symlink-probe-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, "target");
            string link = Path.Combine(dir, "link");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 清理失败不影响结论
            }
        }
    }

    /// <summary>
    /// 工作目录不是 git 仓库时的 create：把内容复制成隔离副本并登记。
    /// 不做 git 处理（没有 git 也就无从分支/子模块/软链接）
    /// </summary>
    private async Task<string> CreateCopyWorktreeAsync(ChatSession session, string workspaceFull, string target,
        CancellationToken cancellationToken)
    {
        List<string> excluded = [];
        try
        {
            await CopyDirectoryAsync(workspaceFull, target, excluded, cancellationToken).ConfigureAwait(false);
            WriteWorktreeMarker(target);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // 副本已落盘但标记没写成的话，它是扫描永远发现不了的孤儿：连带清掉，别留下半棵树
            TryDeleteDirectory(target);
            return $"Error: 创建 worktree 副本失败：{e.Message}";
        }

        session.AddSessionApprovedWorktreeRoot(target);
        session.SetActiveWorktreeRoot(target, register: false);
        string excludedNote = excluded.Count > 0
            ? $"\n已跳过常见大目录：{string.Join("、", excluded)}"
            : string.Empty;
        return $"已创建 worktree（纯副本，工作目录不是 git 仓库）：{Display(workspaceFull, target)}{excludedNote}\n" +
               "已复制工作目录内容作为隔离副本；未做 git 分支/拉取/子模块/软链接处理（没有 git，也就不做）。\n" +
               "它落在项目 Worktrees 根内，里面的文件写入天然免审批（AutoEdit/FullAuto 档）；" +
               "登记只标记本会话认领（决定无参 worktree.sync 的范围），子代理派活时继承。\n" +
               ShorthandNote(workspaceFull) +
               $"本会话已切换到这棵树：相对路径、Shell、文件工具与后台任务都以 {target} 为基准；" +
               "草稿目录 $DRAFT 与记忆目录 $MEMORY 都不变。\n" +
               "用 worktree.use main 切回主工作区，worktree.status 查询当前基准。";
    }

    /// <summary>复制时跳过的顶层目录（各生态的构建/缓存产物；复制是给没有 git 的工作目录做隔离副本，
    /// 不是版本控制，只能整份拷、再排除已知会又大又没用的）</summary>
    private static readonly HashSet<string> CopyExcludes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", ".vscode", "node_modules", "bin", "obj", "dist", "build",
        "TestResults", ".venv", "venv", "__pycache__", ".pytest_cache", ".gradle", ".mypy_cache",
        "Packages", "Library", "Temp", "Logs", "DerivedData",
    };

    private static async Task CopyDirectoryAsync(string source, string target, List<string> excluded,
        CancellationToken cancellationToken, bool overwrite = false)
    {
        Directory.CreateDirectory(target);
        foreach (string entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(entry);
            string destination = Path.Combine(target, name);
            if (Directory.Exists(entry))
            {
                if (CopyExcludes.Contains(name))
                {
                    excluded.Add(name);
                    continue;
                }

                await CopyDirectoryAsync(entry, destination, excluded, cancellationToken, overwrite).ConfigureAwait(false);
            }
            else
            {
                File.Copy(entry, destination, overwrite);
            }
        }
    }

    /// <param name="session">会话（读工作目录、写登记）</param>
    /// <param name="path">worktree 根目录的绝对路径</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> SetAsync(ChatSession session, string? path, CancellationToken cancellationToken)
    {
        string workspace = WorkspaceOf(session)?.Trim() ?? string.Empty;
        if (workspace.Length == 0) return "Error: 会话没有绑定工作目录。";
        if (string.IsNullOrWhiteSpace(path)) return "Error: path 必填（worktree 根目录的绝对路径）。";

        string workspaceFull = Full(workspace, "工作目录");
        if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";
        (string wanted, string pathError) = ResolvePath(workspaceFull, path.Trim());
        if (wanted.Length == 0) return $"Error: path 解析不了：{pathError}";
        if (!Directory.Exists(wanted)) return $"Error: 目录不存在：{wanted}";

        // 会话工作目录得是 git 仓库，才有"同一仓库"可比；不是 git 仓库时，worktree 就是用户自己准备的
        // 隔离副本——没有仓库身份可校验，边界是「用户显式指向 + 审批卡确认」这一下
        WorktreeGitResult wsCommon = await _git.RunAsync(workspaceFull, ["rev-parse", "--git-common-dir"],
            cancellationToken).ConfigureAwait(false);
        if (!wsCommon.Succeeded)
        {
            return ClaimPlainCopy(session, workspaceFull, wanted,
                "已认领 worktree（工作目录不是 git 仓库，未做同仓库校验）");
        }

        // 目标是 git 工作树：show-toplevel 会把它归到树根（用户给子目录也按整棵树登记）
        WorktreeGitResult toplevel = await _git.RunAsync(wanted, ["rev-parse", "--show-toplevel"],
            cancellationToken).ConfigureAwait(false);
        if (!toplevel.Succeeded)
        {
            // git 工作区里手工放进根内的纯副本：不是工作树也照认（根内本就免审批，认领只管归属与可见性）。
            // 根外的非 git 目录才是真错误——那里没有程序管辖，不能靠认领把它变界内
            if (!AgentPathResolver.IsUnder(wanted, WorktreeLayout.GetWorktreesRoot(workspaceFull)))
                return $"Error: {wanted} 不是 git 工作树：{Brief(toplevel)}";
            return ClaimPlainCopy(session, workspaceFull, wanted,
                "已认领 worktree（根内手工纯副本，未做同仓库校验）");
        }
        string root = toplevel.Output.Trim();

        WorktreeGitResult targetCommon = await _git.RunAsync(root, ["rev-parse", "--git-common-dir"],
            cancellationToken).ConfigureAwait(false);
        if (!targetCommon.Succeeded) return $"Error: 读 {root} 的公共 git 目录失败：{Brief(targetCommon)}";

        // 链接 worktree 的 git-common-dir 是 <主库>/.git/worktrees/<name>，公共根是 <主库>/.git。
        // 会话工作区本身是链接 worktree 也一样：两棵兄弟树的公共根相等，「同一仓库」成立
        string wsCommonRoot = CommonRootOf(NormalizeGitDir(workspaceFull, wsCommon.Output.Trim()));
        string targetCommonRoot = CommonRootOf(NormalizeGitDir(root, targetCommon.Output.Trim()));
        if (!RootComparer.Equals(wsCommonRoot, targetCommonRoot))
        {
            return $"Error: {root} 不是本仓库（{workspaceFull}）的 worktree，不能登记。" +
                   "它属于另一个 git 仓库；要换工作目录请用界面改绑。";
        }

        session.AddSessionApprovedWorktreeRoot(root);
        session.SetActiveWorktreeRoot(root, register: false);
        bool gitInRoot = AgentPathResolver.IsUnder(root, WorktreeLayout.GetWorktreesRoot(workspaceFull));
        return $"已认领并切换到 worktree：{root}\n" +
               (gitInRoot
                   ? "它落在项目 Worktrees 根内，里面的文件写入天然免审批（AutoEdit/FullAuto 档）。\n"
                   : "它在项目 Worktrees 根外，认领后里面的文件写入免审批（AutoEdit/FullAuto 档）。\n") +
               "认领只标记本会话归属（决定无参 worktree.sync 的范围），子代理派活时继承。\n" +
               $"本会话已切换到这棵树：相对路径、Shell、文件工具与后台任务都以 {root} 为基准；" +
               "草稿目录 $DRAFT 与记忆目录 $MEMORY 都不变。\n" +
               "用 worktree.use main 切回主工作区，worktree.status 查询当前基准，worktree.remove 清理磁盘。";
    }

    /// <summary>
    /// 切换本会话的有效工作目录到项目里的某棵 worktree，或切回主工作区。
    /// 只改会话活目录源与登记，不动系统提示、不动磁盘、不动草稿与记忆目录
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="path">worktree 路径（支持 $WORKTREES/名字、绝对路径或相对当前有效目录）；空 / main / . 表示切回主工作区</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> UseAsync(ChatSession session, string? path, CancellationToken cancellationToken)
    {
        string workspace = WorkspaceOf(session)?.Trim() ?? string.Empty;
        if (workspace.Length == 0) return "Error: 会话没有绑定工作目录。";
        string workspaceFull = Full(workspace, "工作目录");
        if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";

        string wanted = path?.Trim() ?? string.Empty;
        if (wanted.Length == 0 || wanted.Equals("main", StringComparison.OrdinalIgnoreCase) || wanted == ".")
        {
            session.SetActiveWorktreeRoot(null, register: false);
            return $"已切回主工作区：{workspaceFull}\n" +
                   "相对路径、Shell、文件工具与后台任务都恢复以主工作区为基准；草稿目录与记忆目录不变。" +
                   "已登记的 worktree 仍在，用 worktree.use <path> 可再切回去。";
        }

        (string resolved, string pathError) = ResolvePath(workspaceFull, session.EffectiveWorktreeRoot(), wanted);
        if (resolved.Length == 0) return $"Error: path 解析不了：{pathError}";

        IReadOnlyList<ProjectWorktree> worktrees =
            await CollectProjectWorktreesAsync(session, workspaceFull, cancellationToken).ConfigureAwait(false);
        string? root = FindProjectRoot(worktrees, resolved);
        if (root == null)
            return $"Error: 当前项目里没有 worktree {resolved}。用 worktree.list 查看，或先 worktree.create / worktree.set。";

        session.AddSessionApprovedWorktreeRoot(root);
        session.SetActiveWorktreeRoot(root, register: false);
        return $"已切换 worktree：{Display(workspaceFull, root)}\n" +
               $"本会话的有效工作目录现在是 {root}；相对路径、Shell、文件工具与后台任务都以它为基准。" +
               "草稿目录 $DRAFT 与记忆目录 $MEMORY 不变。\n" +
               "用 worktree.use main 切回主工作区，worktree.status 查询当前基准。";
    }

    /// <summary>
    /// 把主工作区最新状态同步进已登记的 worktree：
    /// <list type="bullet">
    /// <item>git worktree：父仓库 merge --ff-only 到主工作区当前分支（共享 .git ⇒ 未推送的本地提交也带得过来，不联网）；
    /// 子模块直接 fetch 主工作区子模块目录（本地路径，不依赖 origin）后快进到其当前分支。</item>
    /// <item>纯副本：重新把主工作区内容复制过去（覆盖已有）。</item>
    /// </list>
    /// 只报告，不强制：快进失败（有分叉/冲突/未提交改动）照实写明，交用户处理。
    /// </summary>
    /// <param name="session">会话（读工作目录与登记）</param>
    /// <param name="path">要同步的 worktree 根（项目里任意树均可）；不填只同步本会话认领的树</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> SyncAsync(ChatSession session, string? path, CancellationToken cancellationToken)
    {
        string workspace = WorkspaceOf(session)?.Trim() ?? string.Empty;
        if (workspace.Length == 0) return "Error: 会话没有绑定工作目录，无法同步 worktree。";
        string workspaceFull = Full(workspace, "工作目录");
        if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";

        IReadOnlyList<ProjectWorktree> worktrees =
            await CollectProjectWorktreesAsync(session, workspaceFull, cancellationToken).ConfigureAwait(false);
        List<string> roots;
        if (path is { Length: > 0 } && !string.IsNullOrWhiteSpace(path))
        {
            (string wanted, string pathError) = ResolvePath(workspaceFull, path.Trim());
            if (wanted.Length == 0) return $"Error: path 解析不了：{pathError}";
            string? root = FindProjectRoot(worktrees, wanted);
            if (root == null) return $"Error: 当前项目里没有 worktree {wanted}。用 worktree.list 查看项目里的 worktree。";
            roots = [root];
        }
        else
        {
            // 无参只同步本会话认领的树：别的会话正在用的纯副本可能有未提交改动，
            // 而纯副本同步是覆盖式复制，无差别同步会把人家的活儿抹掉。要动别的树请显式给 path。
            roots = worktrees.Where(x => x.Registered).Select(x => x.Root).ToList();
            if (roots.Count == 0)
            {
                return worktrees.Count == 0
                    ? "当前项目没有 worktree，无从同步。先 worktree.create 建一个。"
                    : $"本会话没有认领的 worktree（项目里有 {worktrees.Count} 个），无从批量同步。" +
                      "要同步指定的树请用 worktree.sync <path>，或先 worktree.set 认领。";
            }
        }

        StringBuilder sb = new(path is { Length: > 0 }
            ? $"同步 {roots.Count} 个 worktree 到主工作区（{workspaceFull}）：\n"
            : $"同步 {roots.Count} 个本会话认领的 worktree 到主工作区（{workspaceFull}）：\n");
        if (path is not { Length: > 0 })
        {
            int others = worktrees.Count - roots.Count;
            if (others > 0)
                sb.AppendLine($"（项目里另有 {others} 个未认领的 worktree 未同步——它们可能有别的会话的未提交改动；" +
                              "要同步请 worktree.sync <path> 指定。）");
        }
        foreach (string root in roots)
        {
            sb.AppendLine($"- {root}");
            if (!Directory.Exists(root))
            {
                sb.AppendLine("    目录已不存在，跳过（不用了可 worktree.remove 清理登记）。");
                continue;
            }

            WorktreeGitResult isGit = await _git.RunAsync(root, ["rev-parse", "--git-common-dir"], cancellationToken)
                .ConfigureAwait(false);
            sb.Append(isGit.Succeeded
                ? await SyncGitWorktreeAsync(workspaceFull, root, cancellationToken).ConfigureAwait(false)
                : await SyncCopyWorktreeAsync(workspaceFull, root, cancellationToken).ConfigureAwait(false));
        }

        sb.AppendLine("同步只报告、不强改：有分叉或未提交改动请先处理再 sync；会话工作目录没有变。");
        return sb.ToString();
    }

    /// <summary>git worktree 的同步：父仓库快进到主工作区分支，子模块 fetch 主工作区（本地）后快进</summary>
    private async Task<string> SyncGitWorktreeAsync(string workspaceFull, string root,
        CancellationToken cancellationToken)
    {
        StringBuilder sb = new();

        // 1) 父仓库：快进到主工作区当前分支。merge --ff-only：能快进就到最新，有分叉/未提交改动就拒、报告
        WorktreeGitResult wsBranchResult = await _git.RunAsync(workspaceFull, ["branch", "--show-current"],
            cancellationToken).ConfigureAwait(false);
        string wsBranch = wsBranchResult.Succeeded ? wsBranchResult.Output.Trim() : string.Empty;
        if (wsBranch.Length == 0)
        {
            sb.AppendLine("    父仓库：主工作区不在分支上（detached HEAD），跳过。");
        }
        else
        {
            WorktreeGitResult merge = await _git.RunAsync(root, ["merge", "--ff-only", wsBranch], cancellationToken)
                .ConfigureAwait(false);
            sb.AppendLine(merge.Succeeded
                ? $"    父仓库：已快进到主工作区分支 {wsBranch}（merge --ff-only，本地提交也带过来了）。"
                : $"    父仓库：同步未完成：{Brief(merge)}（可能 worktree 有自己的提交、或有未提交改动）。");
        }

        // 2) 子模块：直接从主工作区子模块目录 fetch（不依赖 origin，origin 可能被改成别的源），再快进到其当前分支
        WorktreeGitResult list = await _git.RunAsync(root,
            ["config", "-z", "--file", ".gitmodules", "--get-regexp", "^submodule\\..*\\.path$"],
            cancellationToken).ConfigureAwait(false);
        int handled = 0;
        if (list.Succeeded)
        {
            foreach (string path in ParseSubmodulePaths(list.Output))
            {
                string wsSub = Path.Combine(workspaceFull, path);
                string rootSub = Path.Combine(root, path);
                if (!IsPopulatedSubmodule(rootSub) || !IsPopulatedSubmodule(wsSub))
                {
                    sb.AppendLine($"    子模块 {path}：新树或主工作区里没有检出，跳过。");
                    continue;
                }

                WorktreeGitResult wsSubBranchResult = await _git.RunAsync(wsSub, ["branch", "--show-current"],
                    cancellationToken).ConfigureAwait(false);
                string wsSubBranch = wsSubBranchResult.Succeeded ? wsSubBranchResult.Output.Trim() : string.Empty;
                if (wsSubBranch.Length == 0)
                {
                    sb.AppendLine($"    子模块 {path}：主工作区里不在分支上（detached），跳过。");
                    continue;
                }

                WorktreeGitResult fetch = await _git.RunAsync(rootSub, ["fetch", wsSub, wsSubBranch],
                    cancellationToken).ConfigureAwait(false);
                if (!fetch.Succeeded)
                {
                    sb.AppendLine($"    子模块 {path}：从主工作区 fetch 未完成：{Brief(fetch)}");
                    continue;
                }

                WorktreeGitResult merge = await _git.RunAsync(rootSub, ["merge", "--ff-only", "FETCH_HEAD"],
                    cancellationToken).ConfigureAwait(false);
                sb.AppendLine(merge.Succeeded
                    ? $"    子模块 {path}：已快进到主工作区 {wsSubBranch}（本地 fetch + merge --ff-only）。"
                    : $"    子模块 {path}：同步未完成：{Brief(merge)}（有分叉/未提交改动？）。");
                handled++;
            }
        }

        if (handled == 0) sb.AppendLine("    子模块：无（或 .gitmodules 不可读）。");
        return sb.ToString();
    }

    /// <summary>纯副本的同步：把主工作区内容重新复制过去（覆盖已有文件，不删 worktree 里多出的）</summary>
    private async Task<string> SyncCopyWorktreeAsync(string workspaceFull, string root,
        CancellationToken cancellationToken)
    {
        List<string> excluded = [];
        try
        {
            await CopyDirectoryAsync(workspaceFull, root, excluded, cancellationToken, overwrite: true)
                .ConfigureAwait(false);
            string excludedNote = excluded.Count > 0 ? $"（跳过：{string.Join("、", excluded)}）" : string.Empty;
            return $"    纯副本：已从主工作区重新复制内容{excludedNote}。\n";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            return $"    纯副本：同步未完成：{e.Message}\n";
        }
    }

    /// <summary>
    /// 清理（删除）一个已登记的 worktree：git worktree remove + 取消登记。
    /// 有未提交改动时 git 会拒删，默认不强制；确认后传 force
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="path">要删除的 worktree 根</param>
    /// <param name="force">是否强制删除（丢弃未提交改动）；默认 false</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> RemoveAsync(ChatSession session, string? path, bool force,
        CancellationToken cancellationToken)
    {
        string workspace = WorkspaceOf(session)?.Trim() ?? string.Empty;
        if (workspace.Length == 0) return "Error: 会话没有绑定工作目录。";
        if (string.IsNullOrWhiteSpace(path)) return "Error: path 必填（要删除的 worktree 根）。";

        string workspaceFull = Full(workspace, "工作目录");
        if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";
        (string wanted, string pathError) = ResolvePath(workspaceFull, path.Trim());
        if (wanted.Length == 0) return $"Error: path 解析不了：{pathError}";

        IReadOnlyList<ProjectWorktree> worktrees =
            await CollectProjectWorktreesAsync(session, workspaceFull, cancellationToken).ConfigureAwait(false);
        string? root = FindProjectRoot(worktrees, wanted);
        if (root == null) return $"Error: 当前项目里没有 worktree {wanted}。用 worktree.list 查看项目里的 worktree。";

        // 目录已不在（可能被外部删了）：取消登记（若有）+ prune 一下 git 登记表
        if (!Directory.Exists(root))
        {
            session.RemoveSessionApprovedWorktreeRoot(root);
            if (RootComparer.Equals(session.EffectiveWorktreeRoot() ?? string.Empty, root))
                session.SetActiveWorktreeRoot(null, register: false);
            _ = await _git.RunAsync(workspaceFull, ["worktree", "prune"], cancellationToken).ConfigureAwait(false);
            return $"目录已不存在，已清理：{root}（git worktree prune 已清理）。";
        }

        // 目标是 git 工作树 → git worktree remove（脏树默认拒删）；纯副本 → 直接删目录
        WorktreeGitResult isGitTree = await _git.RunAsync(root, ["rev-parse", "--git-common-dir"], cancellationToken)
            .ConfigureAwait(false);
        if (isGitTree.Succeeded)
        {
            List<string> args = ["worktree", "remove"];
            if (force) args.Add("--force");
            args.Add(root);
            WorktreeGitResult removed = await _git.RunAsync(workspaceFull, args, cancellationToken).ConfigureAwait(false);
            if (!removed.Succeeded)
            {
                return $"Error: 删除 worktree 失败：{Brief(removed)}" +
                       (force
                           ? string.Empty
                           : "（可能有未提交改动；确认丢弃后可用 force=true 重试，或先处理改动。）");
            }
        }
        else
        {
            // 纯副本：非空目录默认拒删（与 git 的脏树拒删同一语义）；force=true 才递归删
            if (!force && Directory.EnumerateFileSystemEntries(root).Any())
            {
                return $"Error: 删除失败：{root} 非空（可能有改动）；确认清理后传 force=true。";
            }

            Directory.Delete(root, recursive: true);
        }

        bool registered = worktrees.FirstOrDefault(x => RootComparer.Equals(x.Root, root))?.Registered ?? false;
        bool wasActive = RootComparer.Equals(session.EffectiveWorktreeRoot() ?? string.Empty, root);
        session.RemoveSessionApprovedWorktreeRoot(root);
        if (wasActive) session.SetActiveWorktreeRoot(null, register: false);
        return $"已删除 worktree：{root}{(registered ? "（并取消本会话登记）" : string.Empty)}" +
               (wasActive ? "；本会话已切回主工作区。" : "。");
    }

    /// <summary>项目共享的一个 worktree：路径 + 本会话是否已登记（免审批）</summary>
    /// <param name="Root">规范化后的绝对路径</param>
    /// <param name="Registered">只影响审批，不影响可见性</param>
    private sealed record ProjectWorktree(string Root, bool Registered);

    /// <summary>
    /// 当前项目的全部 worktree：git 注册表（同一 .git）∪ 项目共享 Worktrees 根下的目录 ∪ 本会话登记。
    /// 主工作区自身不算；同一路径只留一条，登记标记按「或」合并。
    /// </summary>
    private async Task<IReadOnlyList<ProjectWorktree>> CollectProjectWorktreesAsync(
        ChatSession session, string workspaceFull, CancellationToken cancellationToken)
    {
        IReadOnlyList<ChatSession.SessionWorktreeGrant> grants = session.SnapshotSessionApprovedWorktreeRoots();
        IReadOnlyList<string> roots = await WorktreeCatalog.ListAsync(workspaceFull, _git,
            grants.Select(x => x.Root), cancellationToken).ConfigureAwait(false);
        return roots.Select(root => new ProjectWorktree(root,
            grants.Any(g => RootComparer.Equals(g.Root, root)))).ToList();
    }

    /// <summary>create 完成后在纯副本根写标记，供枚举认领（复制已完成，不会被同步带进副本）</summary>
    private static void WriteWorktreeMarker(string target) =>
        File.WriteAllText(Path.Combine(target, WorktreeLayout.MarkerFileName),
            $"uiharu worktree副本，created {DateTimeOffset.UtcNow:u}\n");

    /// <summary>回滚半途失败的副本目录；清理失败不掩盖原始错误</summary>
    private static void TryDeleteDirectory(string target)
    {
        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
        catch
        {
            // 清理失败只留孤儿目录，不影响已经给用户的报错
        }
    }

    /// <summary>
    /// 认领一个没有 git 身份的隔离副本（set 的两条非 git 路径共用）：登记 + 根内补标记。
    /// 补标记是为消除「可写但不可见」——审批认根内界内（可写），没标记则 list/sync/remove 扫不到。
    /// 标记写失败不撤销认领（写入仍免审批），只如实告知
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="workspaceFull">主工作区</param>
    /// <param name="root">要认领的副本根</param>
    /// <param name="lead">话术开头（区分工作目录非 git / git 区里手工放的副本）</param>
    /// <returns>给模型的文本</returns>
    private static string ClaimPlainCopy(ChatSession session, string workspaceFull, string root, string lead)
    {
        session.AddSessionApprovedWorktreeRoot(root);
        session.SetActiveWorktreeRoot(root, register: false);
        bool inRoot = AgentPathResolver.IsUnder(root, WorktreeLayout.GetWorktreesRoot(workspaceFull));
        string markNote = string.Empty;
        if (inRoot && !WorktreeCatalog.IsWorktreeMarker(root))
        {
            try
            {
                WriteWorktreeMarker(root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                markNote = $"（补写目录标记失败：{e.Message}；可重新 set 一次）";
            }
        }
        return $"{lead}（已切换）：{root}{markNote}\n" +
               (inRoot
                   ? "它落在项目 Worktrees 根内，里面的文件写入天然免审批（AutoEdit/FullAuto 档）。\n"
                   : "它在项目 Worktrees 根外，认领后里面的文件写入免审批（AutoEdit/FullAuto 档）。\n") +
               "认领只标记本会话归属（决定无参 worktree.sync 的范围），子代理派活时继承。\n" +
               $"本会话已切换到这棵树：相对路径、Shell、文件工具与后台任务都以 {root} 为基准；" +
               "草稿目录 $DRAFT 与记忆目录 $MEMORY 都不变。\n" +
               "用 worktree.use main 切回主工作区，worktree.status 查询当前基准，worktree.remove 清理磁盘。";
    }

    /// <summary>路径规范化：绝对化 + 去尾分隔符；失败返回空串</summary>
    private static string NormalizeRoot(string path) => Full(path, "worktree").TrimEnd(
        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>在项目 worktree 集合里按解析后的路径找根；找不到返回 null</summary>
    private static string? FindProjectRoot(IReadOnlyList<ProjectWorktree> trees, string resolved)
    {
        string normalized = NormalizeRoot(resolved);
        return trees.FirstOrDefault(x => RootComparer.Equals(x.Root, normalized))?.Root;
    }

    /// <summary>
    /// 列出当前项目的全部 worktree（跨会话共享）：分支、上次提交时间（无提交时回落到目录改动时间）、
    /// 有无未提交改动，并标出本会话已登记（免审批）的那些
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> ListAsync(ChatSession session, CancellationToken cancellationToken)
    {
        string workspaceFull = Full(WorkspaceOf(session)?.Trim() ?? string.Empty, "工作目录");
        IReadOnlyList<ProjectWorktree> worktrees =
            await CollectProjectWorktreesAsync(session, workspaceFull, cancellationToken).ConfigureAwait(false);
        if (worktrees.Count == 0)
            return "当前项目没有 worktree。用 worktree.create 建一个，或用 worktree.set 登记已有的目录。";

        StringBuilder sb = new($"当前项目的 worktree（{worktrees.Count} 个；[已登记] = 本会话写入免审批）：\n");
        foreach (ProjectWorktree tree in worktrees)
        {
            string root = tree.Root;
            WorktreeGitResult branch = await _git.RunAsync(root, ["branch", "--show-current"], cancellationToken)
                .ConfigureAwait(false);
            string branchName = branch.Succeeded ? branch.Output.Trim() : "—";

            WorktreeGitResult lastCommit = await _git.RunAsync(root, ["log", "-1", "--format=%cI"], cancellationToken)
                .ConfigureAwait(false);
            string modified = lastCommit.Succeeded && lastCommit.Output.Trim().Length > 0
                ? lastCommit.Output.Trim()
                : Directory.Exists(root) ? Directory.GetLastWriteTimeUtc(root).ToString("u") : "目录已不存在";

            WorktreeGitResult status = await _git.RunAsync(root, ["status", "--porcelain"], cancellationToken)
                .ConfigureAwait(false);
            // 非 git 副本没有状态可查：显示「—」而不是假装是干净的
            string dirty = status.Succeeded
                ? (status.Output.Trim().Length > 0 ? "有未提交改动" : "干净")
                : "—";

            sb.AppendLine($"- {Display(workspaceFull, root)} {(tree.Registered ? "[已登记]" : "[未登记]")}");
            sb.AppendLine($"    分支：{branchName}；上次修改：{modified}；{dirty}");
        }

        sb.AppendLine("未登记的写入照常审批；要免审批用 worktree.set <path>。清理用 worktree.remove <path>。" +
                      "（用 junction 重建目录链接的 worktree，git status 会一直把那几个条目报成已删除，属预期。）");
        return sb.ToString();
    }

    /// <summary>
    /// 取消登记（动态切回）：只取消指定 path，或全部。
    /// 只撤豁免、不动磁盘；切回后提示清理，让模型决定是否删目录
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="path">要取消的 worktree 根；空则全部取消</param>
    /// <returns>给模型的文本</returns>
    public static string Reset(ChatSession session, string? path)
    {
        if (path is { Length: > 0 } && !string.IsNullOrWhiteSpace(path))
        {
            string workspaceFull = Full(WorkspaceOf(session) ?? string.Empty, "工作目录");
            if (workspaceFull.Length == 0) return "Error: 工作目录路径不成形。";
            (string wanted, string pathError) = ResolvePath(workspaceFull, path.Trim());
            if (wanted.Length == 0) return $"Error: path 解析不了：{pathError}";

            bool existed = session.SnapshotSessionApprovedWorktreeRoots().Any(x =>
                RootComparer.Equals(x.Root, wanted.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (!existed) return $"Error: 没有登记过 {wanted}。用 worktree.status 查询当前登记。";

            session.RemoveSessionApprovedWorktreeRoot(wanted);
            return $"已取消登记 worktree：{wanted}。该目录不再免审批，若它正是当前生效目录则已切回主工作区。\n" +
                   $"提示：{wanted} 目录还在磁盘上；不用了就 worktree.remove {wanted} 清理。";
        }

        int count = session.SnapshotSessionApprovedWorktreeRoots().Count;
        if (count == 0) return "当前没有登记的 worktree。";

        string cleared = string.Join("、", session.SnapshotSessionApprovedWorktreeRoots().Select(x => x.Root));
        session.ClearSessionApprovedWorktreeRoots();
        session.SaveMeta(); // Clear 不落盘，这里补
        return $"已取消全部 {count} 个 worktree 登记，当前生效目录已切回主工作区。\n" +
               $"提示：目录仍在磁盘上（{cleared}）；不用了就 worktree.remove 清理。";
    }

    /// <summary>
    /// 当前状态：工作目录、项目的 worktree（标注本会话登记）、草稿与记忆目录
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>给模型的文本</returns>
    public async Task<string> StatusAsync(ChatSession session, CancellationToken cancellationToken)
    {
        AgentPathResolver paths = AgentBuildProfile.PathResolverOf(session);
        string? workspace = WorkspaceOf(session);
        string workspaceFull = Full(workspace?.Trim() ?? string.Empty, "工作目录");
        IReadOnlyList<ProjectWorktree> worktrees =
            await CollectProjectWorktreesAsync(session, workspaceFull, cancellationToken).ConfigureAwait(false);

        string active = session.EffectiveWorktreeRoot() ?? string.Empty;
        string effective = active.Length > 0 ? active : workspace?.Trim() ?? string.Empty;
        StringBuilder sb = new();
        sb.AppendLine($"当前有效工作目录（相对路径基准）：{(effective.Length > 0 ? effective : "（未绑定）")}");
        sb.AppendLine($"主工作区：{(workspace?.Length > 0 ? workspace : "（未绑定）")}");
        if (active.Length > 0) sb.AppendLine($"已激活 worktree：{active}（用 worktree.use main 切回主工作区）");
        sb.Append(worktrees.Count == 0
            ? "当前项目的 worktree：无\n"
            : "当前项目的 worktree（[已登记] = 本会话写入免审批）：\n  " +
              string.Join("\n  ", worktrees.Select(x => $"{Display(workspaceFull, x.Root)} {(x.Registered ? "[已登记]" : "[未登记]")}" +
                                                        (RootComparer.Equals(x.Root, active) ? " [当前]" : string.Empty))) + "\n");
        if (paths.DraftRoot.Length > 0) sb.AppendLine($"草稿目录 $DRAFT：{paths.DraftRoot}");
        if (paths.MemoryRoot.Length > 0) sb.AppendLine($"记忆目录 $MEMORY：{paths.MemoryRoot}");
        sb.AppendLine("说明：相对路径、Shell、文件工具与后台任务都以当前有效工作目录为基准；" +
                      "项目 Worktrees 根内与已登记的根外 worktree 写入免审批，主工作区与其它目录的写入走正常审批；" +
                      "草稿与记忆不变。用 worktree.use <path|main> 切换基准。");
        return sb.ToString();
    }

    /// <summary>缺省落盘位置：数据目录里项目共享的 Worktrees 下（跟 memory 同家，跨会话共享）</summary>
    private static string DefaultDirectory(string workspaceFull, string name) =>
        Path.Combine(WorktreeLayout.GetWorktreesRoot(workspaceFull), name);

    /// <summary>worktree 工具的路径口径：与文件工具同源（认 $WORKTREES/$DRAFT/$MEMORY 简写、~ 与工作区相对路径）</summary>
    private static AgentPathResolver PathsOf(string workspaceFull) =>
        new(workspaceFull, worktreesRoot: WorktreeLayout.GetWorktreesRoot(workspaceFull));

    /// <summary>解析一个路径参数；失败时 Error 非空，它是能直接回给模型的错因</summary>
    private static (string Path, string Error) ResolvePath(string workspaceFull, string path) =>
        ResolvePath(workspaceFull, null, path);

    /// <summary>同上，相对路径按 <paramref name="effectiveRoot"/> 解析（已切到 worktree 时以它为基准）</summary>
    private static (string Path, string Error) ResolvePath(string workspaceFull, string? effectiveRoot, string path)
    {
        AgentPathResolver paths = new(effectiveRoot ?? workspaceFull,
            worktreesRoot: WorktreeLayout.GetWorktreesRoot(workspaceFull));
        return paths.TryResolve(path, out string full, out string error) ? (full, string.Empty) : (string.Empty, error);
    }

    /// <summary>
    /// 给模型的写法：落在 worktree 根下的写成 <c>$WORKTREES/…</c> 简写（shell 与文件工具都认）；
    /// 别处给绝对路径（落点要说清，不推成工作区相对——那是“怎么找”不是“落在哪”）
    /// </summary>
    private static string Display(string workspaceFull, string root)
    {
        string full = Path.GetFullPath(root);
        AgentPathResolver paths = PathsOf(workspaceFull);
        return paths.WorktreesRoot.Length > 0 && AgentPathResolver.IsUnder(full, paths.WorktreesRoot)
            ? paths.ToPortable(full)
            : full;
    }

    /// <summary>
    /// worktree 根简写的说明句：create 不给 directory 就落在那个根下，简写省掉带哈希的长前缀。
    /// 正文固定写 POSIX 形式，与提示词里 $DRAFT 的口径一致（ADR 0080）
    /// </summary>
    private static string ShorthandNote(string workspaceFull)
    {
        string root = WorktreeLayout.GetWorktreesRoot(workspaceFull);
        if (root.Length == 0) return string.Empty;
        string token = "$" + AgentPathResolver.WorktreesVariable;
        return $"worktree 根 {token}：{root}（该环境变量已注入 shell，文件工具与命令行都认这个简写，不必抄绝对路径）\n";
    }

    /// <summary>绝对化；相对路径按 <paramref name="baseDirectory"/> 拼（缺省按进程 cwd——worktree 参数一律给 baseDirectory，
    /// 别让相对路径落到应用 cwd）。失败返回空串（报错话术在调用方）</summary>
    private static string Full(string path, string label, string? baseDirectory = null)
    {
        try
        {
            return Path.GetFullPath(string.IsNullOrWhiteSpace(baseDirectory) ? path : Path.Combine(baseDirectory, path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>git rev-parse 输出的公共 git 目录可能相对（主工作树给 ".git"）；统一绝对化再比</summary>
    private static string NormalizeGitDir(string workingDirectory, string output)
    {
        if (output.Length == 0) return string.Empty;
        string full = Path.IsPathRooted(output)
            ? Path.GetFullPath(output)
            : Path.GetFullPath(Path.Combine(workingDirectory, output));
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static StringComparer RootComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static StringComparison RootComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>公共 git 目录归到仓库根：主工作区是 <c>&lt;repo&gt;/.git</c>，链接 worktree 是
    /// <c>&lt;repo&gt;/.git/worktrees/&lt;name&gt;</c>——逐级上溯到段名为 <c>.git</c> 的那一级</summary>
    private static string CommonRootOf(string commonDirFull)
    {
        string current = commonDirFull;
        while (true)
        {
            string? parent = Path.GetDirectoryName(current);
            if (parent == null) return commonDirFull;
            if (Path.GetFileName(current).Equals(".git", RootComparison)) return current;
            current = parent;
        }
    }

    /// <summary>失败消息截短给模型看，别把整屏堆栈塞进上下文</summary>
    private static string Brief(WorktreeGitResult result)
    {
        string text = result.Error.Length > 0 ? result.Error : result.Output;
        text = text.Trim();
        return text.Length <= 200 ? text : text[..200] + "…";
    }
}
