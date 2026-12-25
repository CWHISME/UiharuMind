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
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Models;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Composer;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Search;
using UiharuMind.Features.Conversation.SidePanels;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Features.Models.Usage;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation.Session;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 右栏与工具行背后那几份派生数据：用量、上下文预算、能力清单、任务清单、搜索、工作区、会话模型。
///
/// 每一份都只吃窄依赖（取会话的委托、取上限的委托），由本类组合进来；刷新时机跟着
/// 「换会话 / 换模型 / 换工作区 / 一轮结束」这几个事实走，不各自定拍子。
///
/// <para>
/// <b>入口</b>：<see cref="RefreshCapabilitiesAsync"/>
///   · <see cref="RefreshTodosAsync"/>
///   · <see cref="OnWorkspacePathChanged"/>
///   · 面板本体（Usage / Budget / Capabilities / Search）
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    public ObservableCollection<TodoDisplayItem> Todos { get; } = new();

    /// <summary>右栏「能力」页签的数据（本会话实际挂上的工具、技能与 MCP）</summary>
    public ConversationCapabilityViewData Capabilities { get; } = new();

    /// <summary>工作目录选择器(当前目录与最近列表);工作目录这份状态由它持有</summary>
    public WorkspacePickerViewData Workspace { get; }

    /// <summary>右栏工作目录下方的 worktree 切换器；没有 worktree 时整块隐藏</summary>
    public WorktreePickerViewData Worktree { get; }

    /// <summary>本会话模型（默认跟随全局，选过即钉选）。右栏面板绑这一份</summary>
    public SessionModelViewData SessionModel { get; }

    [ObservableProperty] private bool _hasTodos;

    /// <summary>当前会话的记忆库面板(未挂接会话时为空)</summary>
    [ObservableProperty] private ConversationMemoryViewData? _memoryPanel;

    /// <summary>token 用量（输入框工具行的环形进度与它弹出的上下文面板）</summary>
    public ConversationUsageViewData Usage { get; }

    /// <summary>
    /// 本会话上下文上限的编辑。能改的东西单开一份：右侧栏复用的 <c>ContextUsagePanel</c> 是只读的统计，
    /// 设置混进去会让「看一眼」变成「顺手改坏」
    /// </summary>
    public SessionContextBudgetViewData Budget { get; }

    /// <summary>会话内搜索栏（关键词、范围、结果与上下条）</summary>
    public ConversationSearchViewData Search { get; }

    /// <summary>搜索跳转的决策：命中怎么进窗、落到哪张卡（滚动归视图）</summary>
    public ConversationSearchNavigator SearchNavigator { get; }

    /// <summary>本会话的覆写变了，有效模型与用量分母都跟着变，走与全局切换同一套刷新</summary>
    private void OnSessionModelChanged()
    {
        OnPropertyChanged(nameof(SessionModelLabel));
        Tray.NotifyVisionStateChanged();
        Usage.Refresh();
    }

    /// <summary>
    /// 工作目录变化：写回会话头字段。装载会话期间不写——那是读取，不是用户改动
    /// </summary>
    /// <param name="value">新工作目录</param>
    private void OnWorkspacePathChanged(string? value)
    {
        // 会话头字段只在已有会话时写回；而 MCP 那一段与有没有会话无关——
        // 新会话（CurrentMeta 为空）恰恰是最需要知道"这个项目会连什么"的时候
        if (!_isLoadingSession) _ = OnWorkspaceChangedAsync(value);
        if (CurrentMeta == null || _isLoadingSession) return;
        CurrentMeta.WorkspacePath = value;
        ConversationSessionBinder.PersistSettings(CurrentMeta);
        // 群的草稿目录、成员预演都跟着工作区走；单聊的草稿目录同理
        Group?.OnWorkspaceChanged();
        if (Artifacts != null) Artifacts = CreateSessionArtifacts(CurrentSession);
        OnPropertyChanged(nameof(MarkdownPaths));
    }

    /// 换了工作区:先把该项目的授权要到手,再无条件刷一次面板。
    /// 刷新不能只在"有待确认项"时做——项目级名单本身跟着工作区变,
    /// 换到一个没有 .mcp.json 的目录时,上一个项目那几条必须从预告区消失
    private async Task OnWorkspaceChangedAsync(string? workspacePath)
    {
        await _mcpApproval.PromptAsync(workspacePath);
        await Worktree.RefreshAsync();
        await RefreshCapabilitiesAsync();
    }

    /// <summary>
    /// 刷新右栏能力面板。挂接完成后调用——装配就在挂接里做，早于此调用拿到的是上一轮的工具集
    /// </summary>
    private async Task RefreshCapabilitiesAsync()
    {
        try
        {
            // 所有档都报固定开销:agent 报五档,普通对话只报角色提示词段(见
            // PreviewCapabilitiesAsync 对普通角色的处理)。以前这里对普通对话传 null,
            // 于是空态一片空白——而恰恰是发送前最该知道"这段对话固定占多少"
            await Capabilities.RefreshAsync(CurrentRunner, SessionCharacter, ContextLength(),
                Workspace.Path, PermissionModeIndex, IsAgentSession);
        }
        catch (Exception e)
        {
            Log.Warning($"Refresh capabilities failed: {e.Message}");
        }
    }

    private async Task RefreshTodosAsync()
    {
        if (CurrentRunner is not { HasSession: true } runner) return;
        try
        {
            IReadOnlyList<TodoSnapshot> todos = await runner.GetTodosAsync();
            Todos.Clear();
            foreach (TodoSnapshot todo in todos)
            {
                Todos.Add(new TodoDisplayItem(todo));
            }

            HasTodos = Todos.Count > 0;
        }
        catch (Exception e)
        {
            Log.Warning($"Refresh todos failed: {e.Message}");
        }
    }
}
