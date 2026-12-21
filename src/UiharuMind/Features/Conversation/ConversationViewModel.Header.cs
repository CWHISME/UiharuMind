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
using UiharuMind.Core.AI;
using UiharuMind.Shared.Utils;
using UiharuMind.Features.Characters;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Models;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Composer;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.QuickChat;
using UiharuMind.Features.Conversation.Search;
using UiharuMind.Features.Conversation.SidePanels;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Features.Models.Usage;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation.Session;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 会话头：标题、模型名与供应商读数、会话编号、子会话动作，以及「当前是谁在说话」的那份角色。
///
/// 这些值几乎全是<b>派生</b>的——空态与有会话两种口径、会话钉的模型与全局模型两种来源、
/// 子会话与主会话两种身份。派生集中在这里，绑定的 getter 才不会各算各的。
///
/// <para>
/// <b>入口</b>：<see cref="SessionModelLabel"/>
///   · <see cref="ProviderStatus"/>
///   · <see cref="ActiveCharacterName"/>
///   · <see cref="HandBackToParent"/>
///   · <see cref="ChangeCharacter"/>
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    [ObservableProperty] private string _title = string.Empty;

    /// <summary>无会话时首轮发送创建新会话所用的角色;agent 页默认主代理,聊天页由页面壳指定</summary>
    public string NewSessionCharacterId { get; set; } = nameof(DefaultCharacter.RationalAgent);

    /// <summary>
    /// 空态下新建会话的形态（ADR 0050）：由页面壳按左侧类型指定——普通对话侧恒为 false，
    /// 即使预选了 agent 卡，首轮建出的也是普通对话形态；智能体侧恒为 true。
    /// </summary>
    public bool NewSessionIsAgentForm { get; set; } = true;

    /// <summary>
    /// 当前会话是否 agent 形态(决定工具行显示模式/权限还是发送身份)。
    /// 有会话看会话<b>存的形态</b>（agent 卡开成普通对话时这里为 false，工具行随之收起）；
    /// 空态看本侧的新建默认形态。
    /// </summary>
    public bool IsAgentSession => CurrentMeta is { } meta
        ? SessionManager.IsAgentSide(meta)
        : NewSessionIsAgentForm;

    /// <summary>目标模式入口是否显示：右侧栏工作区卡右上角，只对已建成的 agent 档单聊会话</summary>
    public bool CanOpenGoalMode => CurrentMeta is { } meta && !meta.IsGroup && SessionManager.IsAgentSide(meta);

    /// <summary>打开当前会话的目标模式设置弹窗（入口在右栏工作区卡右上角）</summary>
    [RelayCommand]
    public Task OpenGoalModeSetup()
    {
        ChatSession? session = CurrentSession;
        return session == null ? Task.CompletedTask : Single.GoalModeSetupWindow.OpenForAsync(session, _messages);
    }

    /// <summary>
    /// 本会话的角色。尚无会话时取页面的新建默认角色——工具开关、技能清单、
    /// 计划模式与任务清单的可见性都按它判定(它们现在长在角色身上,见 ADR 0003)
    /// </summary>
    private CharacterData SessionCharacter =>
        _currentCharacter ?? CharacterManager.Instance.GetCharacterData(NewSessionCharacterId);

    private CharacterData? _currentCharacter; //当前会话所属角色,决定助手气泡的名字与头像

    /// <summary>
    /// 当前会话对应的模型名:会话覆写名(找不到时回落全局但保留名字) → 全局当前模型 →
    /// 将被自动解析的偏好模型(未选模型时发送会走同一解析函数,显示与实际使用一致)。
    ///
    /// 没有会话覆写时缀一个「默认」:光报一个名字看不出它是<b>这个会话钉的</b>还是
    /// <b>跟着全局走的</b>,而这两件事的后续行为完全不同——后者会随用户换全局模型而变。
    /// </summary>
    public string SessionModelLabel
    {
        get
        {
            // 空态尚无会话：面板的预选记在草稿里，头部据此跟随，不回落全局。
            // 草稿只在空态有效（面板 SyncSelection 同口径），有会话时不读，避免旧草稿污染已落盘的会话
            string? pinned = CurrentSession?.SessionModelName;
            if (pinned == null && CurrentSession == null) pinned = SessionModel.PeekDraft();
            string name = pinned
                          ?? CurrentSession?.ChatModelRunningData?.ModelName
                          ?? LlmManager.Instance.CurrentRunningModel?.ModelName
                          ?? LlmManager.Instance.GetPreferredModelName(false)
                          ?? string.Empty;
            if (name.Length == 0 || !string.IsNullOrEmpty(pinned)) return name;
            return string.Format(Loc.Text(LangKey.SessionModelDefaultFormat), name);
        }
    }

    /// <summary>
    /// 本会话的供应商额度读数（会话头里模型名右边那条）。<b>归会话视图模型持有</b>——
    /// 它报的是「这个会话用的那家供应商」的额度，所以它的生死跟着会话视图模型走，
    /// 不是跟着页面或全局。
    ///
    /// 取数与轮询归公共调度器（<c>ProviderStatusHub</c>）管：多个会话/窗口同时看着同一家供应商时，
    /// 一共一个拍子、一次请求（ADR 0094）。
    /// </summary>
    public ProviderStatusViewData ProviderStatus { get; }

    /// <summary>
    /// 本会话<b>自己指定</b>的模型：已落盘的钉选 / 运行期覆写；空态看右栏面板里选好还没发出去的那个。
    /// <b>不回落全局</b>——「本会话没指定」就是没指定，不是「跟全局走」。
    ///
    /// 顶栏的供应商额度读数按它决定报哪家（ADR 0094）：会话钉了哪家就报哪家，
    /// 没钉才看全局当前选择。
    /// </summary>
    public ModelRunningData? SessionOwnModel
    {
        get
        {
            ChatSession? session = CurrentSession;
            if (session != null) return session.OwnModelRunningData;
            string? draft = SessionModel?.PeekDraft();
            return draft == null ? null : LlmManager.Instance.CacheModelDictionary.GetValueOrDefault(draft);
        }
    }

    /// <summary>
    /// 这个会话此刻「实际会用哪家供应商」：会话自己指定的优先，钉着但指望不上（本地没在跑）就落全局。
    /// 与 <see cref="ServingModel"/> 同一条判据，只是取的是「候选」那一侧——额度读数要报的是
    /// 这个会话指给哪家供应商，不是请求最后发给了谁。
    /// </summary>
    private ModelRunningData? EffectiveStatusModel() =>
        LazyChatClient.ServingModel(SessionOwnModel, LlmManager.Instance.CurrentRunningModel);

    /// <summary>
    /// 本会话<b>真正会用来发请求</b>的模型：会话钉的优先，钉着但指望不上（本地没在跑）就落全局。
    ///
    /// 顶栏的供应商额度读数按它决定报哪家（ADR 0094）——判据与 <see cref="ContextLength"/> 和请求路径
    /// 同一条（<c>LazyChatClient.ServingModel</c>），否则会出现「读数报 A 家、请求其实发给 B 家」。
    /// </summary>
    public ModelRunningData? ServingModel =>
        LazyChatClient.ServingModel(CurrentSession?.ChatModelRunningData, LlmManager.Instance.CurrentRunningModel);

    /// <summary>
    /// 本会话是不是一个子会话（决定要不要显示「交回主代理」）。
    /// 会话身份一确定（装载已有 / 首轮新建）就<b>发一次变更通知</b>，
    /// 否则绑定停在初始的 false 上，那个按钮永远不出现
    /// </summary>
    public bool IsSubSession => CurrentSession?.IsSubSession == true;

    /// <summary>
    /// 会话编号的短写（前 8 位）。<c>ContinueSubAgent</c>、日志与 <c>Agent/Workspaces</c> 的
    /// 房间目录后缀认的都是它，出了问题要贴出来的也是它——原先只能去右栏面板或日志里翻。
    /// 与 <see cref="IsSubSession"/> 一样在会话身份确定时发变更通知。
    /// </summary>
    public string SessionIdShort =>
        CurrentMeta?.SessionId is { Length: > ShortSessionIdLength } id ? id[..ShortSessionIdLength] : SessionIdFull;

    /// <summary>会话编号全串（悬停时显示，也是复制走的那一份）</summary>
    public string SessionIdFull => CurrentMeta?.SessionId ?? string.Empty;

    private const int ShortSessionIdLength = 8; //与 Agent/Workspaces 的房间目录后缀同宽

    /// <summary>
    /// 本视图模型是否宿主在独立会话窗口里（页面壳里的那份为 false）。
    /// 与「从这里建群」同一类：会话级动作只放在主页面的会话头，已经是弹窗的那一扇不必再自带一个
    /// 「弹到独立窗口」——点了只会聚焦自己。由 QuickChatViewWindow 在装载时置位。
    /// </summary>
    [ObservableProperty] private bool _isHostedInStandaloneWindow;

    /// <summary>头部「弹到独立窗口」按钮：有会话、且不在独立窗口里才显示</summary>
    public bool CanOpenInWindow => !IsHostedInStandaloneWindow && !string.IsNullOrEmpty(SessionIdFull);

    partial void OnIsHostedInStandaloneWindowChanged(bool value) =>
        OnPropertyChanged(nameof(CanOpenInWindow));

    /// <summary>
    /// 复制会话编号：显示的是短写，进剪贴板的是全串。
    /// </summary>
    [RelayCommand]
    private void CopySessionId()
    {
        if (SessionIdFull.Length == 0) return;
        App.Clipboard.CopyToClipboard(SessionIdFull, true, true);
    }

    /// <summary>
    /// 把当前会话弹到独立窗口。原会话留在原处不动：这与打开子会话走同一条路
    /// （<see cref="QuickChatViewWindow.Show"/> 按会话 id 去重，重复点击只会聚焦已开的那扇窗）。
    /// </summary>
    [RelayCommand]
    private void OpenInWindow()
    {
        string? sessionId = CurrentMeta?.SessionId;
        if (string.IsNullOrEmpty(sessionId)) return;

        ChatSession? session = SessionManager.Instance.Load(sessionId);
        if (session == null) return;

        QuickChatViewWindow.Show(session);
    }

    /// <summary>
    /// 把本子会话最新的结论交回派活者。
    ///
    /// 手动而不是自动：用户开这个窗口未必是为了帮派活者干活，手动那一下就是表态。
    /// 交回之后<b>不起新轮</b>——让派活者在用户没要求时自己动起来，
    /// 「这一轮的用户消息是什么」就没法回答了（见 ADR 0022 的轮次归属）。
    /// 唤醒轮只属于后台委派跑完那条路（见 <c>BackgroundSubAgentDispatcher</c> 与 ADR 0025）。
    /// </summary>
    [RelayCommand]
    private void HandBackToParent()
    {
        if (CurrentSession is not { } session) return;

        EHandoffOutcome outcome = SubAgentReportHandoff.Submit(session);
        LangKey key = outcome switch
        {
            EHandoffOutcome.Appended => LangKey.SubAgentHandoffDone,
            EHandoffOutcome.Replaced => LangKey.SubAgentHandoffReplaced,
            EHandoffOutcome.ParentBusy => LangKey.SubAgentHandoffParentBusy,
            EHandoffOutcome.ParentMissing => LangKey.SubAgentHandoffParentMissing,
            EHandoffOutcome.NothingToReport => LangKey.SubAgentHandoffNothing,
            _ => LangKey.SubAgentHandoffNothing,
        };
        HandoffNotice = Loc.Text(key);
    }

    /// <summary>「交回主代理」的结果提示（交回是一次性动作，没有别的反馈渠道）</summary>
    [ObservableProperty] private string _handoffNotice = string.Empty;

    /// <summary>当前会话的角色(尚无会话时是新建会话将使用的那个)</summary>
    private CharacterData ActiveCharacter =>
        _currentCharacter ?? CharacterManager.Instance.GetCharacterData(NewSessionCharacterId);

    /// <summary>当前角色标识(选择器据此把自己排除掉)</summary>
    public string ActiveCharacterId => ActiveCharacter.CharacterId;

    /// <summary>当前角色名(右侧栏角色行)</summary>
    public string ActiveCharacterName => ActiveCharacter.CharacterName;

    /// <summary>当前角色描述(右侧栏角色行副文本)</summary>
    public string ActiveCharacterDescription => ActiveCharacter.Description;

    /// <summary>当前角色头像</summary>
    public Bitmap? ActiveCharacterIcon => IconUtils.GetCharacterBitmapOrDefault(ActiveCharacter);

    /// <summary>
    /// 编辑当前角色。右栏那三个能力徽章要能就地点进去改——
    /// 「这个工具贵」与「关掉它」隔着一次跳页的话，那笔账摆出来也没人会动。
    ///
    /// 改完<b>不立即刷能力面板</b>：面板显示的是「此刻实际挂上的」，而装配要到
    /// 下一轮发送才按快照差异重建，提前刷会显示一份还没生效的名单。
    /// </summary>
    [RelayCommand]
    private void EditActiveCharacter()
    {
        CharacterDraft draft = CharacterDraft.ForEdit(ActiveCharacter, _messages);
        // 让编辑页能按开关标出「关掉这一档能省多少 token」。必须在能力面板首次建之前给
        draft.CapabilitySnapshot = CurrentRunner?.GetCapabilities();
        CharacterWindows.ShowEditCharacterWindow(draft);
    }

    /// <summary>
    /// 换角色。有会话就换会话的角色，还没有会话就只改新建默认值。
    ///
    /// 刻意不在此处重挂执行者：装配快照含角色标识与重算的系统提示，
    /// <b>下一轮发送时自然重建</b>——因此生成中换角色不会打断当前这一轮。
    /// </summary>
    /// <param name="character">新角色</param>
    public void ChangeCharacter(CharacterData character)
    {
        NewSessionCharacterId = character.CharacterId;
        if (CurrentMeta != null && character.CharacterId != CurrentMeta.CharacterId)
        {
            CurrentMeta.CharacterId = character.CharacterId;
            CurrentSession?.ChangeCharacter(character);
            ConversationSessionBinder.PersistSettings(CurrentMeta);
        }

        _currentCharacter = character;
        OnPropertyChanged(nameof(ActiveCharacterName));
        OnPropertyChanged(nameof(ActiveCharacterDescription));
        OnPropertyChanged(nameof(ActiveCharacterIcon));
        NotifyCharacterKindChanged();
        SessionsChanged?.Invoke(); //会话列表里的角色头像/名字跟着变
        // 换角色即换预演输入:空态没会话,能力面板的固定开销统计正是按角色算的,
        // 不刷就停在旧角色的数字上。非空态以当前 runner 为准、下一轮发送自然重建,这里不强行重启
        _ = RefreshCapabilitiesAsync();
    }

    /// <summary>角色档位变了：四处可见性判据都挂在它身上（发图有没有退路也是按档位判的）</summary>
    private void NotifyCharacterKindChanged()
    {
        OnPropertyChanged(nameof(IsAgentSession));
        OnPropertyChanged(nameof(CanOpenGoalMode));
        OnPropertyChanged(nameof(CanApproveExtensions));
        OnPropertyChanged(nameof(IsModeSwitchVisible));
        OnPropertyChanged(nameof(IsTodoListVisible));
        OnPropertyChanged(nameof(AutoReadAloud));
        Tray.NotifyVisionStateChanged();
    }
}
