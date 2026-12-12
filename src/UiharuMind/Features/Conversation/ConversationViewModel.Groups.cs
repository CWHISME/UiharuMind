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
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Features.Conversation.Artifacts;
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

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 群壳与群成员会话那一份界面数据，以及「建群」的几个入口。
///
/// 群在界面上的形态与单聊不同：群壳自己不跑轮（它把发言交给调度器），成员会话跑的是群里那一轮，
/// 权限档跟群走。这三条差异决定了本文件里那些可见性判据。
///
/// <para>
/// <b>入口</b>：<see cref="IsGroupSession"/>
///   · <see cref="IsGroupMemberSession"/>
///   · <see cref="CreateGroupChatAsync"/> / <see cref="CreateGroupFromHereAsync"/>
///   · <see cref="ContinueGroupRound"/>
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    /// <summary>群壳那一份（右栏群卡、成员、产物、待审批条）；打开的不是群壳为 null</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGroupSession), nameof(IsSenderSwitchVisible))]
    private GroupShellViewData? _group;

    /// <summary>群成员会话那一份（待接收的群发言、群投递渲染、权限跟群）；打开的不是成员会话为 null</summary>
    [ObservableProperty] private GroupMemberSessionViewData? _groupMember;

    /// <summary>单聊智能体会话的右栏产物区；群壳（产物在 <see cref="Group"/> 里）与普通对话为 null</summary>
    [ObservableProperty] private ArtifactsViewData? _artifacts;

    /// <summary>
    /// 本会话是不是群壳（ADR 0046）：输入框发的是群发言，气泡不给编辑/删除/重试（送达即不可改）
    /// </summary>
    public bool IsGroupSession => Group != null;

    /// <summary>能不能「从这里建群」：普通的单聊或群壳都行（群聊另开一个参数照抄的群）。与 <see cref="IsSubSession"/> 一样在会话装载完成时发变更通知</summary>
    public bool CanCreateGroupFromHere =>
        GroupFromChat.CanStartFrom(CurrentMeta) || GroupFromGroup.CanStartFrom(CurrentMeta);

    /// <summary>「从这里建群」按钮的悬停说明：单聊说的是带摘要，群聊说的是复参数</summary>
    public string CreateGroupFromHereToolTip => CurrentMeta?.IsGroup == true
        ? Loc.Text(LangKey.GroupFromGroupTip)
        : Loc.Text(LangKey.GroupFromChatTip);

    /// <summary>
    /// 本会话是不是群成员会话。已解锁私聊：打字过轮次闸门，群轮占着就叫停它，见 <see cref="GroupMemberTurnGate"/>（ADR 0063）。
    /// 看会话头而不是 <see cref="GroupMember"/>：后者挂接之后才建，而权限档的可改与否在装载一开始就要对
    /// </summary>
    public bool IsGroupMemberSession => CurrentMeta?.IsGroupMember == true;

    /// <summary>本会话是不是群的化身会话（ADR 0055）：私聊就是正常消息（私聊即正常消息），不包私聊说明</summary>
    public bool IsAvatarSession => CurrentMeta?.IsGroupAvatar == true;

    partial void OnGroupChanged(GroupShellViewData? oldValue, GroupShellViewData? newValue)
    {
        if (oldValue != null)
        {
            oldValue.SpeakersChanged -= NotifyBusyChanged;
            oldValue.Dispose();
        }

        if (newValue != null) newValue.SpeakersChanged += NotifyBusyChanged;
        OnPropertyChanged(nameof(CanToggleAutoReadAloud));
    }

    partial void OnGroupMemberChanged(GroupMemberSessionViewData? oldValue, GroupMemberSessionViewData? newValue)
    {
        oldValue?.Dispose();
    }

    partial void OnArtifactsChanged(ArtifactsViewData? oldValue, ArtifactsViewData? newValue)
    {
        oldValue?.Dispose();
    }

    private ArtifactsViewData? CreateSessionArtifacts(ChatSession? session) =>
        session is { IsGroup: false } && CurrentMeta is { } meta && SessionManager.IsAgentSide(meta)
            ? new ArtifactsViewData(new SessionArtifactSource(session))
            : null;

    /// <summary>
    /// 建群（ADR 0046）。群的类型跟着当前这一侧：空态下 <see cref="IsAgentSession"/> 与切换器的类型一一对应；
    /// 智能体群的工作区取右栏卡片上此刻选着的那个。落在 VM 而不是页面：中间空态寄在
    /// ConversationView 的槽里，DataContext 是 VM，页面命令在那里不可用
    /// </summary>
    [RelayCommand]
    private async Task CreateGroupChatAsync()
    {
        bool isAgentGroup = IsAgentSession;
        string? workspace = isAgentGroup ? Workspace.Path : null;
        GroupCreateRequest? request = await GroupCreateWindow.ShowAsync(isAgentGroup, workspace);
        if (request == null) return;

        ChatSession group = GroupChatSessions.Create(request.Name, isAgentGroup, request.Members, workspace,
            request.MemberModelNames, request.Schedule);
        SessionsChanged?.Invoke();
        OpenSessionRequested?.Invoke(group.SessionId);
    }

    /// <summary>不开口也让大家接着说，见 <see cref="GroupShellViewData.ContinueAsync"/></summary>
    [RelayCommand]
    private async Task ContinueGroupRound()
    {
        if (Group is not { } group) return;
        ScrollToEnd = true;
        await group.ContinueAsync();
    }

    /// <summary>
    /// 从这里建群（方案 v6 §6.6b 规则 5 的轻量落地）：另开一个群、带上这段单聊的背景，原单聊不动，见 <see cref="GroupFromChat"/>。
    /// 从群聊进来则参数照抄原群（成员/模型/调度/工作区/权限），见 <see cref="GroupFromGroup"/>
    /// </summary>
    [RelayCommand]
    private async Task CreateGroupFromHereAsync()
    {
        if (CurrentSession is not { } source || !CanCreateGroupFromHere) return;
        ChatSession? group = source.IsGroup
            ? await GroupFromGroup.CreateAsync(source)
            : await GroupFromChat.CreateAsync(source, Workspace.Path, _messages);
        if (group == null) return;
        SessionsChanged?.Invoke();
        OpenSessionRequested?.Invoke(group.SessionId);
    }
}
