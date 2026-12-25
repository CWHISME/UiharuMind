/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Tools.Worktree;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Conversation.SidePanels;

/// <summary>切换菜单里的一行：主工作区或一棵 worktree</summary>
/// <param name="Name">显示名</param>
/// <param name="Path">绝对路径；主工作区为 null</param>
/// <param name="IsMain">是否是主工作区</param>
/// <param name="Parent">父路径（折叠 home 前缀）</param>
public sealed record WorktreeOption(string Name, string? Path, bool IsMain, string Parent);

/// <summary>
/// 右栏工作目录下方的 worktree 切换器。<b>没有 worktree 时不显示</b>（<see cref="HasWorktrees"/>）。
/// 候选来自 <see cref="WorktreeCatalog"/>（git 注册表 ∪ 项目 Worktrees 根 ∪ 会话登记），
/// 切换只写 <see cref="ChatSession.ActiveWorktreeRoot"/>，不动系统提示与请求前缀。
/// </summary>
public partial class WorktreePickerViewData : ObservableObject
{
    private readonly Func<string?> _workspaceSource;
    private readonly Func<ChatSession?> _sessionSource;
    private readonly Func<bool> _canSwitch;

    [ObservableProperty] private string? _activeRoot;

    /// <summary>切换候选（第一项恒为主工作区）</summary>
    public ObservableCollection<WorktreeOption> Options { get; } = new();

    /// <summary>当前工作区是否有 worktree；没有时右栏整块隐藏</summary>
    public bool HasWorktrees => Options.Count > 1;

    /// <summary>当前生效目录的显示名</summary>
    public string CurrentName => ActiveRoot is { Length: > 0 }
        ? Options.FirstOrDefault(x => x.Path == ActiveRoot)?.Name ?? WorkspaceDisplay.NameOf(ActiveRoot)
        : Loc.Text(LangKey.AgentWorktreeMain);

    /// <summary>当前生效目录的完整路径（悬浮提示）</summary>
    public string CurrentTip => ActiveRoot is { Length: > 0 } ? ActiveRoot : _workspaceSource() ?? string.Empty;

    /// <param name="workspaceSource">当前会话的主工作区</param>
    /// <param name="sessionSource">当前会话本体；空态为 null</param>
    /// <param name="canSwitch">切换前问一声（如会话正忙）；null 不拦</param>
    public WorktreePickerViewData(Func<string?> workspaceSource, Func<ChatSession?> sessionSource,
        Func<bool>? canSwitch = null)
    {
        _workspaceSource = workspaceSource;
        _sessionSource = sessionSource;
        _canSwitch = canSwitch ?? (static () => true);
    }

    partial void OnActiveRootChanged(string? value)
    {
        OnPropertyChanged(nameof(CurrentName));
        OnPropertyChanged(nameof(CurrentTip));
    }

    /// <summary>
    /// 重新发现候选并同步当前激活态。工作区变化、会话装载、worktree 工具完成与菜单展开时调用
    /// </summary>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>异步任务</returns>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        string? workspace = _workspaceSource();
        ChatSession? session = _sessionSource();
        if (string.IsNullOrWhiteSpace(workspace))
        {
            Apply([], null);
            return;
        }

        try
        {
            IReadOnlyList<string> roots = await WorktreeCatalog.ListAsync(workspace,
                session?.SnapshotSessionApprovedWorktreeRoots().Select(x => x.Root),
                cancellationToken).ConfigureAwait(true);
            List<WorktreeOption> options = [new(Loc.Text(LangKey.AgentWorktreeMain), null, true, string.Empty)];
            foreach (string root in roots)
            {
                string name = WorkspaceDisplay.NameOf(root);
                string parent = WorkspaceDisplay.ParentOf(root);
                // 项目 Worktrees 根下的树：把「根的名字/」去掉，显示相对名字更短
                string worktreesRoot = WorktreeLayout.GetWorktreesRoot(workspace);
                if (worktreesRoot.Length > 0 && root.StartsWith(worktreesRoot, StringComparison.Ordinal))
                {
                    string rel = root[worktreesRoot.Length..].TrimStart(
                        System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                    if (rel.Length > 0) name = rel.Replace('\\', '/');
                    parent = "Worktrees";
                }

                options.Add(new WorktreeOption(name, root, false, parent));
            }

            Apply(options, session?.EffectiveWorktreeRoot());
        }
        catch (OperationCanceledException)
        {
            // 切会话/切工作区途中的取消不算错误
        }
    }

    /// <summary>切到选定分支；传主工作区时清掉激活态</summary>
    /// <param name="option">候选行</param>
    /// <returns>异步任务</returns>
    [RelayCommand]
    private async Task SelectAsync(WorktreeOption? option)
    {
        if (option == null || !_canSwitch()) return;
        ChatSession? session = _sessionSource();
        if (session == null) return;

        session.SetActiveWorktreeRoot(option.IsMain ? null : option.Path);
        await RefreshAsync().ConfigureAwait(true);
    }

    private void Apply(IReadOnlyList<WorktreeOption> options, string? active)
    {
        void Update()
        {
            Options.Clear();
            foreach (WorktreeOption option in options) Options.Add(option);
            ActiveRoot = active;
            OnPropertyChanged(nameof(HasWorktrees));
            OnPropertyChanged(nameof(CurrentName));
            OnPropertyChanged(nameof(CurrentTip));
        }

        if (Dispatcher.UIThread.CheckAccess()) Update();
        else Dispatcher.UIThread.Post(Update);
    }
}
