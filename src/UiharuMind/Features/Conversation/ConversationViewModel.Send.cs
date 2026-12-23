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
using UiharuMind.Core.Core.Diagnostics;
using UiharuMind.Core.AI.Execution.Skills;
using UiharuMind.Core.AI.Chat.CrossProcess;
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
/// 输入与发送：一条消息从输入框到进入运行循环的全部路径，外加停止与重试。
///
/// 这里的分叉多于别处：运行中打字是插话、清空记忆与手动压缩是命令、群里是群发言、
/// 备份档被别的实例占着要拦下来。
///
/// <para>
/// <b>入口</b>：<see cref="SendMessage"/> 发送/插话
///   · <see cref="SendCoreAsync"/> 四段分叉（顺序即优先级），落点是 <see cref="SendAsMessageAsync"/>
///   · <see cref="OnStopSending"/> 停止
///   · <see cref="RegenerateLast"/> 重试最后一条
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    /// <summary>输入框上方的附件盘(待发附件与「附件怎么变成一条用户消息」)</summary>
    public AttachmentTrayViewData Tray { get; }

    /// <summary>输入框的 / 命令面板(点名调用补全与内置命令)</summary>
    public CommandPaletteViewData Palette { get; }

    [ObservableProperty] private string _inputText = string.Empty;

    [ObservableProperty] private string _inputPlaceholder = string.Empty;

    /// <summary>
    /// 发送/插话。
    ///
    /// <b>必须允许并发</b>：插话的入口就是再次点这个按钮——流式输出中 SendMessage 自己还在跑，
    /// AsyncRelayCommand 的默认禁并发会让 CanExecute 在执行期间返回 false，Avalonia 按钮据此把
    /// 整个按钮禁掉（走 <c>Button.IsEnabledCore && _commandCanExecute</c>，与 IsEnabled 绑定无关），
    /// 于是「跑着的时候想插话」永远点不动。这正是用户报告的置灰。
    /// 并发安全由 <see cref="SendCoreAsync"/> 内部自持：IsGenerating 分支只入注入队列，不碰时间轴。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SendMessage()
    {
        // 补全开着时回车应当是"采纳候选"而不是发送。这里必须在命令入口改道:
        // Avalonia 的 KeyBindings 由 KeyboardDevice.ProcessRawEvent 沿视觉父链处理,
        // 时机在 KeyDown 路由事件被 raise 之前,连 Tunnel 都拦不住它
        if (Palette.AcceptCandidate()) return;

        string text = InputText.Trim();
        if (string.IsNullOrEmpty(text)) return;
        InputText = string.Empty;
        // 发送即视为消费掉草稿,不再回填
        if (CurrentSession is { } sent) sent.ComposerDraft = "";
        await SendCoreAsync(text);
    }

    [RelayCommand]
    private void StopSending()
    {
        OnStopSending();
    }

    [RelayCommand]
    private void InputExtra()
    {
        // Tab 同理:补全开着时先采纳候选,否则会去切 plan/execute 模式
        if (Palette.AcceptCandidate()) return;
        OnInputExtra();
    }

    /// <summary>采纳补全候选。转发面板那一个：回车与 Tab 的改道点必须留在本类的命令入口上（见 <see cref="SendMessage"/>）</summary>
    /// <returns>是否采纳了候选</returns>
    public bool AcceptCandidate() => Palette.AcceptCandidate();

    /// <summary>
    /// 输入框光标动了（视图报上来）：@ 补全看的是光标前那一段，光标挪走就该收起或换候选
    /// </summary>
    /// <param name="caret">光标位置</param>
    public void OnComposerCaretChanged(int caret)
    {
        _composerCaret = caret;
        _ = Palette.RefreshAsync(InputText, caret);
    }

    private int _composerCaret = -1; //输入框光标（视图报上来）；-1 表示不知道，按末尾算

    /// <summary>输入区上方待发的插话（已入注入队列、模型还没消费）</summary>
    public InterjectionQueueViewData Interjections { get; }

    /// <summary>
    /// 发送按钮的文案。跑着的时候它是<b>插话</b>：消息进注入队列，agent 下一次机会消费。
    /// 那时按钮不能藏——藏了用户就只剩快捷键这一条路，而这正是"中途发不出消息"的由来。
    /// </summary>
    public string SendButtonText =>
        Loc.Text(IsGenerating ? LangKey.AgentInterject : LangKey.Send);

    private LangKey _inputPlaceholderKey = LangKey.AgentInputWatermark;

    /// <summary>输入框占位文案的本地化键,页面壳按场景覆盖(agent 页描述任务,聊天页输入消息)</summary>
    public LangKey InputPlaceholderKey
    {
        get => _inputPlaceholderKey;
        set
        {
            _inputPlaceholderKey = value;
            InputPlaceholder = Loc.Text(value);
        }
    }

    /// <summary>
    /// 重新生成最后一条回复:等价于对最后一条可重试的消息执行重试
    /// </summary>
    [RelayCommand]
    private async Task RegenerateLast()
    {
        if (IsGenerating) return;
        // 停在旧消息那段时条目里的「最后一条」不是历史的最后一条:先回到最新再挑,否则重试会截掉后面整段历史
        ReturnToLatestIfDetached();
        ConversationItemBase? target = Items.LastOrDefault(x => x.CanRetry);
        if (target != null) await _itemActions.Retry(target);
    }

    /// <summary>
    /// 发送/插话的落点：先回最新，再按优先级问四段分叉，最后落到正常发送。
    ///
    /// <b>顺序即优先级</b>（群 → 压缩 → 清空 → 插话 → 发送）。每段都在<b>画气泡之前</b>决定：
    /// 画了再拒会留下一条要被对账抹掉的假气泡。加一条分叉就在这五行里插一行。
    /// </summary>
    private async Task SendCoreAsync(string text)
    {
        ReturnToLatestIfDetached(); //停在搜索跳到的旧消息那里时发话:先回到末尾,新气泡才接得上

        if (await TryPostToGroupAsync(text)) return;
        if (await TryRunCompactCommandAsync(text)) return;
        if (await TryRunClearCommandAsync(text)) return;
        if (await TryInterjectAsync(text)) return;

        await SendAsMessageAsync(text);
    }

    /// <summary>
    /// 群发言：群壳永不跑轮，打的字一律交给调度器——闲着就开一圈，跑着就插进当前发言人那一轮。
    /// 排在最前：压缩命令、以角色身份发送、插话这几条路对群壳都不成立
    /// </summary>
    private async Task<bool> TryPostToGroupAsync(string text)
    {
        if (Group is not { } group) return false;

        (string postText, List<DataContent>? images) = Tray.BuildGroupPost(text, Tray.TakePending());
        Tray.FlushOwnedFiles(); //粘贴图落的盘归群壳：删群时一并删
        ScrollToEnd = true;
        await group.PostAsync(postText, images);
        return true;
    }

    /// <summary>
    /// 手动压缩：任务的自然边界由你比水位更清楚，在边界上压缩，交接文档质量高得多。
    /// 命令后跟的文字作为额外指示随写文档的请求一起交给模型（见 <see cref="CommandPaletteViewData.TryParseCompact"/>）
    /// </summary>
    /// <returns>是压缩命令返回 true（含各种拒绝：拒绝都已明说，不再往下走）</returns>
    private async Task<bool> TryRunCompactCommandAsync(string text)
    {
        if (!CommandPaletteViewData.TryParseCompact(text, out string? extraInstructions)) return false;

        // 运行中命令没处安放:字还给输入框并明说
        if (IsGenerating)
        {
            RefuseCommandWhileRunning(text, LangKey.CompactWhileRunning);
            return true;
        }

        // 空会话(新建未发首轮):没有可压缩的内容,明说而不是静默吞掉
        if (CurrentSession is not { } current)
        {
            _messages.ShowNotification(
                Loc.Text(LangKey.HandoffNothingToCompact), severity: MessageSeverity.Information);
            return true;
        }

        if (RefuseWhileCompacting(current)) return true;
        if (RefuseBlockedTurn(text)) return true;

        await _driver.CompactAsync(current, current.Runner, extraInstructions);
        return true;
    }

    /// <summary>
    /// 清空记忆 = 不带总结的记忆压缩：模型从清空提示起看不见之前的内容，界面与原始文件（转录）保留
    /// </summary>
    /// <returns>是清空命令返回 true（含拒绝与用户取消确认）</returns>
    private async Task<bool> TryRunClearCommandAsync(string text)
    {
        if (!CommandPaletteViewData.TryParseClear(text)) return false;

        if (IsGenerating)
        {
            RefuseCommandWhileRunning(text, LangKey.ClearWhileRunning);
            return true;
        }

        if (CurrentSession is not { } toClear)
        {
            _messages.ShowNotification(
                Loc.Text(LangKey.ClearNothing), severity: MessageSeverity.Information);
            return true;
        }

        if (RefuseWhileCompacting(toClear)) return true;
        if (RefuseBlockedTurn(text)) return true;

        // 破坏性操作,先确认再清;确认文案说明界面与原始文件会保留
        if (!await _messages.ConfirmAsync(Loc.Text(LangKey.ClearConfirmText))) return true;
        await _driver.ClearAsync(toClear, toClear.Runner);
        return true;
    }

    /// <summary>
    /// 运行中输入 = 插话：入注入队列，agent 下一次机会消费。
    ///
    /// 此刻<b>不进时间轴</b>：它在时间轴上的位置是"模型消费它的那一刻"，由执行者在那一刻
    /// 发 UserMessageContent 画出来。发送时就画会把它排在正在流的回复前面，而历史里它在后面。
    /// 等待期间在输入区挂一条待发提示，免得看着像没发出去
    /// </summary>
    /// <returns>认下了（入队成功、或排不进去并已明说）返回 true；要掉到正常发送返回 false</returns>
    private async Task<bool> TryInterjectAsync(string text)
    {
        if (!IsGenerating) return false;

        // 群成员会话正在跑群里那一轮:打字不该插话——插话的回应会被群轮按「这一轮正文」
        // 收成群发言,私聊就泄进群里了。掉到正常发送路径:轮次运行器过闸时叫停那一轮,私聊完再接回(ADR 0063)
        if (GroupMember?.IsRunningGroupTurn(_driver.IsRunning) == true)
        {
            _messages.ShowNotification(
                Loc.Text(LangKey.GroupMemberPreemptTip), severity: MessageSeverity.Information);
            return false;
        }

        // 插话与正常发送共用同一套组装:附件盘上的图要进消息,不能只发 text
        List<ConversationAttachment>? attachments = Tray.TakePending();
        ChatMessage? interjection = CurrentSession == null
            ? null
            : BuildOutgoingMessage(text, attachments);
        if (await Interjections.TryInjectAsync(interjection, text, attachments)) return true;

        // 排不进去(执行者还在装配、或这个执行者不支持注入):字和附件已还回去,明说一声
        _messages.ShowNotification(
            Loc.Text(LangKey.AgentInterjectUnavailable), severity: MessageSeverity.Warning);
        return true;
    }

    /// <summary>最后一段：真的发一条用户消息——过闸、以角色身份直写、或画乐观气泡交给运行循环</summary>
    private async Task SendAsMessageAsync(string text)
    {
        // 同一档案的另一个实例改过或正跑着这个会话(ADR 0064):不画气泡,字还给输入框并明说。
        // 画了气泡再被拒,空闲时的对帐会按历史重放把它连同错误一起抹掉,看上去就是点了没反应
        if (RefuseBlockedTurn(text)) return;

        // 以角色身份发送:直接写入一条回复,不触发生成
        if (SenderMode == SendMode.Assistant)
        {
            await AppendAssistantMessageAsync(text);
            return;
        }

        List<ConversationAttachment>? attachments = Tray.TakePending();
        Palette.ClosePicker();

        // 点名调用:/技能名 [参数]。技能正文直接进本轮并常驻历史,气泡只显示用户敲的那一行。
        // 见 docs/adr/0001——框架的 load_skill 取不到退出模型自选的技能,所以不走它
        SkillInvocation? invocation = await Palette.TryBuildSkillInvocationAsync(text);

        ChatMessage userMessage = BuildOutgoingMessage(invocation?.InjectedText ?? text, attachments);
        if (invocation != null) NamedSkillAnnotations.Mark(userMessage, invocation, text);

        // 乐观气泡此刻就接上来源:轮首流里会再来一次同一个实例(UserMessageContent),
        // 转录器按引用认出它才不会画第二遍;身份由消息标识给出,落盘后不必回填
        TextConversationItem optimistic = _itemActions.Wire(
            ConversationItemFactory.CreateUser(text, userMessage, attachments), userMessage);
        optimistic.SetIdentity(ConversationItemIdentity.ForMessage(userMessage, EConversationItemKind.Text));
        ItemSink.Add(optimistic);
        ScrollToEnd = true;
        await _turns.RunAsync(userMessage, text);
    }

    /// <summary>跑着的时候命令没处安放：把字还给输入框并明说，静默吞掉就是"点了没反应"</summary>
    private void RefuseCommandWhileRunning(string text, LangKey reason)
    {
        InputText = text;
        _messages.ShowNotification(Loc.Text(reason), severity: MessageSeverity.Warning);
    }

    /// <summary>
    /// 同会话正在整理交接文档时拒绝再敲一次（防两份文档、两张卡，也防并发写历史搞乱供给起点）。
    /// 用全局事实而非本地 Busy——同会话可能被另一窗口/外驱压缩，本地 driver 看不到
    /// </summary>
    /// <returns>正在整理（已明说）返回 true</returns>
    private bool RefuseWhileCompacting(ChatSession session)
    {
        if (!TurnDriver.IsCompacting(session.SessionId)) return false;

        _messages.ShowNotification(
            Loc.Text(LangKey.CompactAlreadyInProgress), severity: MessageSeverity.Information);
        return true;
    }

    /// <summary>当前会话此刻不能在本实例里开跑时，把字还给输入框并明说</summary>
    private bool RefuseBlockedTurn(string text)
    {
        if (CurrentSession is not { } session) return false;
        ETurnBlock block = SessionManager.Instance.CheckTurnBlock(session);
        if (block == ETurnBlock.None) return false;

        InputText = text;
        ShowTurnBlocked(block);
        return true;
    }

    private void ShowTurnBlocked(ETurnBlock block)
    {
        LangKey message = block == ETurnBlock.StaleCopy ? LangKey.SessionUpdatedElsewhere : LangKey.SessionRunningElsewhere;
        _messages.ShowNotification(Loc.Text(message), severity: MessageSeverity.Warning);
    }

    /// <summary>组装要发出去的用户消息。群成员会话里用户直接打的话是私聊，见 <see cref="GroupMemberSessionViewData.BuildPrivateMessage"/>；
    /// 化身是例外（私聊即正常消息）——私聊就是正常消息，不包私聊说明</summary>
    private ChatMessage BuildOutgoingMessage(string text, List<ConversationAttachment>? attachments) =>
        IsGroupMemberSession && !IsAvatarSession
            ? GroupMemberSessionViewData.BuildPrivateMessage(text, body => Tray.BuildUserMessage(body, attachments))
            : Tray.BuildUserMessage(text, attachments);

    /// <summary>
    /// 以角色身份写入一条回复(角色扮演的"替角色说话"),写入历史并立即持久化
    /// </summary>
    private async Task AppendAssistantMessageAsync(string text)
    {
        ChatSession session;
        try
        {
            session = await EnsureSessionAsync(text, CancellationToken.None);
        }
        catch (Exception e)
        {
            Log.Error($"Append assistant message failed: {e}");
            ItemSink.Add(new ErrorItem { Message = e.Message });
            return;
        }

        ChatMessage message = session.CreateMessage(ChatRole.Assistant, text);
        // 下标与追加一次拿到：后台写方（子代理交回、群投递）可能正往同一份历史里追加
        int before = session.History.AddReturningIndex(message);
        session.SaveAppended(before); //只追加这一条,不重写整份历史

        TextConversationItem item = ConversationItemFactory.CreateAssistant(_currentCharacter);
        item.Append(text);
        item.IsDone = true;
        item.SetIdentity(ConversationItemIdentity.ForMessage(message, EConversationItemKind.Text));
        ItemSink.Add(_itemActions.Wire(item, message));
        ScrollToEnd = true;
    }

    /// <summary>
    /// 停止按钮：<b>取消本身不在 UI 线程上跑</b>。
    ///
    /// <see cref="CancellationTokenSource.Cancel"/> 会在<b>调用线程</b>上同步跑完所有已注册回调
    /// （BCL 语义）：HTTP 断流、MCP 子进程收尾、本地推理中止都在里面。唤醒轮（目标模式、
    /// 子代理报告唤起的那些）比普通轮次多几层嵌套令牌，压在 UI 线程上就是「点一下停止卡一下」，
    /// 卡得久一点就是假死。收尾不要求在点击这一帧完成，所以整段交出去；
    /// 按钮与跑表的复位仍由驱动状态回调驱动，口径不变。
    /// </summary>
    private void OnStopSending()
    {
        CancelRunningTurn();

        // 群壳的「在跑」是调度器那一圈,停它才停得下当前发言人与后面还没轮到的人
        Group?.Stop();

        _ = Interjections.CancelAllAsync(); //停止后待发的插话不该还挂在输入区,也从队列撤掉
    }

    /// <summary>
    /// 取消当前在跑的轮次：停 driver、停外驱那一轮、收审批卡。停止按钮与实时打断共用；
    /// 不含群调度停止与插话撤销（那两件只在 OnStopSending 里做）。
    /// 不等取消核，留给停止按钮（不能在 UI 线程等）。
    /// </summary>
    private void CancelRunningTurn() => _ = CancelRunningTurnAsync();

    /// <summary>
    /// 取消当前在跑的轮次，返回的 Task 完成表示取消核已跑完（实时打断要等它落地）。
    /// 取消本身始终在后台线程执行，不阻塞 UI 线程；视图状态只能在 UI 线程读，不在就回 UI 线程取快照。
    /// </summary>
    private async Task CancelRunningTurnAsync()
    {
        bool externallyDriven;
        string? sessionId;
        if (Dispatcher.UIThread.CheckAccess())
        {
            externallyDriven = IsExternallyDriven;
            sessionId = CurrentMeta?.SessionId;
        }
        else
        {
            (externallyDriven, sessionId) = await Dispatcher.UIThread.InvokeAsync(
                () => (IsExternallyDriven, CurrentMeta?.SessionId));
        }
        await CancelRunningTurnCoreAsync(externallyDriven, sessionId).ConfigureAwait(false);
    }

    private Task CancelRunningTurnCoreAsync(bool externallyDriven, string? sessionId) =>
        Task.Run(() =>
        {
            try
            {
                _turns.Cancel(); //还卡在装配阶段时也要停得下来
                // 外驱时要停的是别处那一轮——自己的 driver 根本没在跑。
                // 停止按钮既然显示出来了就必须真能停,否则是个骗人的按钮
                if (externallyDriven) TurnDriver.CancelSession(sessionId);
            }
            catch (Exception e)
            {
                Log.Warning($"Cancel turn off the UI thread failed: {e.Message}");
            }

            // 令牌先停、再收卡：反过来的话那张「已拒」的回应可能让这一轮抢在取消落地前
            // 又发一次请求。卡在界面集合上，回 UI 线程收
            Dispatcher.UIThread.Post(_transcript.CancelPendingApprovals);
        });

    partial void OnInputTextChanged(string value)
    {
        // 同步到会话草稿(纯内存)。落盘时机交给宿主:切会话/切页/弃用时由页面壳调 SaveMeta
        if (CurrentSession is { } session) session.ComposerDraft = value;

        // 补全：/ 技能（整行）与群里的 @ 成员（光标前）。光标由视图另报，文本先到时按上次的光标算，
        // 越界（比如整段被替换）就当在末尾
        int caret = _composerCaret < 0 || _composerCaret > value.Length ? value.Length : _composerCaret;
        _ = Palette.RefreshAsync(value, caret);

        // 草稿的 token 估算不跟着打字刷（见 ConversationUsageViewData.CountDraft）：
        // 打开上下文面板时数一次就够，这里只负责清空时归零
        if (value.Length == 0) Usage.ClearDraft();
    }
}
