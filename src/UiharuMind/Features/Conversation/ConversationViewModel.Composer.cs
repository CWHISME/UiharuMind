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
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Runtime.Backends;
using UiharuMind.Core.AI.Audio;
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
/// 输入区工具行那一排开关：模式 / 权限档 / 扩展询问 / 发送身份 / 自动朗读 / 纯文本 / 折叠思考。
/// 这几个值都存两个地方——界面上的档位与「会话头上落盘的那一份」——读写口径因此必须一处收口，
/// 否则加载会话时的一次赋值就会顺手把刚读上来的设置又写回去。
///
/// <para>
/// <b>入口</b>：档位开关（ChangeSendMode / CycleMode / OnPermissionModeIndexChanged / ExtensionsApproved）·
///   显示用的状态键与提示（ModeKey / PermissionModeKey / ExtensionApprovalKey / SenderModeKey）
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    [ObservableProperty] private SendMode _senderMode = SendMode.User;

    [ObservableProperty] private bool _isPlaintext;

    private bool _draftExtensionsApproved; //还没建会话时勾的「扩展不再询问」，建会话那一刻写进去

    [ObservableProperty] private bool _isAutoCollapseThinking;

    [ObservableProperty] private int _permissionModeIndex = 1; //默认 AutoEdit

    [ObservableProperty] private EAgentMode _currentMode = EAgentMode.Execute;

    /// <summary>输入框旁的「自动朗读」开关可见：接了朗读、不是群壳（群里各成员在角色卡上各自开）</summary>
    public bool CanToggleAutoReadAloud => _readAloud != null && !IsGroupSession;

    /// <summary>本会话角色的新回复自动朗读（存在角色卡上，随会话切换刷新）</summary>
    public bool AutoReadAloud => SessionCharacter.AutoReadAloud;

    /// <summary>输入框的模式切换是否可见(agent 会话且计划模式门控开启);随会话切换刷新</summary>
    public bool IsModeSwitchVisible => IsAgentSession && SessionCharacter.Tools.EnableAgentMode;

    /// <summary>侧栏任务清单是否可见(任务清单门控开启);随会话切换刷新</summary>
    public bool IsTodoListVisible => IsAgentSession && SessionCharacter.Tools.EnableTodoList;

    /// <summary>当前模式显示标签</summary>
    public string ModeLabel => ConversationModeLabels.ModeLabel(CurrentMode);

    // 文案与状态键全在 ConversationModeLabels,这里只是绑定用的转发
    /// <summary>模式状态键(Plan/Execute)</summary>
    public string ModeKey => CurrentMode.ToString();

    /// <summary>模式悬停提示</summary>
    public string ModeTooltip => ConversationModeLabels.ModeTooltip(CurrentMode);

    /// <summary>权限档状态键(ReadOnly/AutoEdit/FullAuto)</summary>
    public string PermissionModeKey => ConversationModeLabels.PermissionKey(PermissionModeIndex);

    /// <summary>权限档悬停提示</summary>
    public string PermissionTooltip => IsGroupMemberSession
        ? GroupMemberSessionViewData.PermissionTooltip(ConversationModeLabels.PermissionTooltip(PermissionModeIndex))
        : ConversationModeLabels.PermissionTooltip(PermissionModeIndex);

    /// <summary>权限档能不能在这里改：群成员跟群走，只在群视图设</summary>
    public bool IsPermissionEditable => !IsGroupMemberSession;

    /// <summary>
    /// 本会话扩展调用不再询问（ADR 0079）：一般级的扩展命令直接放行；
    /// 本机服务（localhost、回环、*.local）与工作区之外的本地文件也跟着这一格，
    /// 但只认它（卡片上「本会话允许某个扩展」不够）；接管、上传、内网设备照问。
    /// 存在会话上，与审批卡上「本会话允许某个扩展」同一份名单（<c>*</c> 代表全部）；群壳上勾的对全体成员生效。
    /// 还没建会话时记成草稿，建会话那一刻写进去；选着会话而本体不在（文件坏了、正在装载）时读作未勾、写也不落
    /// </summary>
    public bool ExtensionsApproved
    {
        get => CurrentMeta == null
            ? _draftExtensionsApproved
            : CurrentSession?.SnapshotSessionApprovedExtensions().Contains(ExtensionCalls.AllExtensions) == true;
        set
        {
            if (value == ExtensionsApproved) return;
            if (CurrentMeta == null) _draftExtensionsApproved = value;
            else CurrentSession?.SetSessionApprovedExtension(ExtensionCalls.AllExtensions, value);
            NotifyExtensionsApprovedChanged();
        }
    }

    // 状态键与提示跟着勾选一起变：工具行那个图标靠它们上色
    private void NotifyExtensionsApprovedChanged()
    {
        OnPropertyChanged(nameof(ExtensionsApproved));
        OnPropertyChanged(nameof(ExtensionApprovalKey));
        OnPropertyChanged(nameof(ExtensionApprovalTooltip));
    }

    /// <summary>「扩展不再询问」能不能在这里勾：群成员跟群走，在群视图里勾</summary>
    public bool CanApproveExtensions => IsAgentSession && !IsGroupMemberSession;

    /// <summary>
    /// 工具行那个设置图标的状态键（Ask / Silent）：勾着「不再询问」时变红——
    /// 窗口上常驻看得见，才不会忘了自己把本机服务与本地文件也放开了。
    /// 群成员自己那份名单恒为空（勾选跟群走），所以这里看的是「事实上生效」的那份
    /// </summary>
    public string ExtensionApprovalKey => EffectiveExtensionsApproved ? "Silent" : "Ask";

    /// <summary>设置图标的悬停提示：勾着时说明放开了什么、怎么关掉</summary>
    public string ExtensionApprovalTooltip => ExtensionsApproved
        ? Loc.Text(LangKey.ChatComposerSettingsSilent)
        : EffectiveExtensionsApproved
            ? Loc.Text(LangKey.ChatComposerSettingsSilentInherited)
            : Loc.Text(LangKey.ChatComposerSettings);

    // 事实上生效的那份名单：群成员看群壳、子代理看派活者（自己那份对它们恒为空）
    private bool EffectiveExtensionsApproved => ExtensionsApproved ||
        (CurrentSession is { } session &&
         AgentBuildProfile.EffectiveApprovalsOf(session).Contains(ExtensionCalls.AllExtensions));

    /// <summary>发送身份对应的图标名(user/bot)</summary>
    public string SenderIconName => ConversationModeLabels.SenderIcon(SenderMode == SendMode.User);

    /// <summary>发送身份状态键(User/Assistant)</summary>
    public string SenderModeKey => SenderMode.ToString();

    /// <summary>发送身份悬停提示</summary>
    public string SenderTooltip => ConversationModeLabels.SenderTooltip(SenderMode == SendMode.User);

    partial void OnSenderModeChanged(SendMode value)
    {
        OnPropertyChanged(nameof(SenderIconName));
        OnPropertyChanged(nameof(SenderModeKey));
        OnPropertyChanged(nameof(SenderTooltip));
    }

    /// <summary>输入区是否可见</summary>
    public bool IsComposerVisible => true;

    /// <summary>「以角色身份发送」切换是否可见：普通对话才有，群里没有「替谁说话」这回事</summary>
    public bool IsSenderSwitchVisible => !IsAgentSession && !IsGroupSession;

    /// <summary>群改了权限档（成员跟群走）：只刷显示、不写回，写回由群那边做过了</summary>
    private void ApplyGroupPermission(int permissionModeIndex)
    {
        _isLoadingSession = true;
        try
        {
            PermissionModeIndex = permissionModeIndex;
        }
        finally
        {
            _isLoadingSession = false;
        }
    }

    [RelayCommand]
    private void ChangeSendMode()
    {
        SenderMode = SenderMode == SendMode.User ? SendMode.Assistant : SendMode.User;
    }

    partial void OnIsPlaintextChanged(bool value)
    {
        ChatSettingConfig.Current.IsChatPlainText = value;
        ChatSettingConfig.Current.Save();
    }

    partial void OnIsAutoCollapseThinkingChanged(bool value)
    {
        _transcript.AutoCollapseThinking = value;
        ChatSettingConfig.Current.IsChatAutoCollapseThinking = value;
        ChatSettingConfig.Current.Save();
    }

    [RelayCommand]
    private void CycleMode()
    {
        CurrentMode = CurrentMode.Next();
    }

    private void OnInputExtra()
    {
        CycleMode();
    }

    partial void OnCurrentModeChanged(EAgentMode value)
    {
        ApplyMode();
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeKey));
        OnPropertyChanged(nameof(ModeTooltip));
    }

    partial void OnPermissionModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(PermissionModeKey));
        OnPropertyChanged(nameof(PermissionTooltip));
        if (CurrentMeta == null || _isLoadingSession) return;
        CurrentMeta.PermissionModeIndex = value;
        ConversationSessionBinder.PersistSettings(CurrentMeta);
    }

    // 智能体要开口：只在界面正看着这个会话时念，用会话角色的声音、它这一句给的语气
    private Task<bool> OnSpeechRequested(SpeechRequest request) =>
        Dispatcher.UIThread.InvokeAsync(() => IsDisplayed && _readAloud != null
            ? _readAloud.SpeakAsync(request, SessionCharacter.CharacterId)
            : Task.FromResult(false));

    // 开关存在角色卡上：同一个角色的别的会话、角色编辑里都跟着变。关掉时正在自动念的也停
    [RelayCommand]
    private void ToggleAutoReadAloud()
    {
        CharacterData character = SessionCharacter;
        character.AutoReadAloud = !character.AutoReadAloud;
        CharacterManager.Instance.SaveCharacterData(character);
        OnPropertyChanged(nameof(AutoReadAloud));
        if (!character.AutoReadAloud) _readAloud?.StopAuto();
    }

    private void ApplyMode()
    {
        // 模式是装饰性状态:后台写入,失败由实现内部记日志
        if (CurrentRunner is { } runner) _ = runner.SetModeAsync(CurrentMode);
    }
}
