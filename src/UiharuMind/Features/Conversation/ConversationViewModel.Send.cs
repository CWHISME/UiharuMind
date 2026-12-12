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
/// 备份档被别的实例占着要拦下来——每一条都必须在<b>画气泡之前</b>决定，画了再拒会留下一条要被对账抹掉的假气泡。
///
/// <para>
/// <b>入口</b>：<see cref="SendMessage"/> 发送/插话
///   · <see cref="SendCoreAsync"/> 全部分叉的落点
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

    /// <summary>
    /// 采纳补全候选。命令面板上那一个的转发——回车与 Tab 的改道点必须留在本类的
    /// 命令入口上（见 <see cref="SendMessage"/>），这个转发让调用方不必绕道面板
    /// </summary>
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

    private async Task SendCoreAsync(string text)
    {
        ReturnToLatestIfDetached(); //停在搜索跳到的旧消息那里时发话:先回到末尾,新气泡才接得上
        // 群壳永不跑轮:打的字一律是群发言,交给调度器——闲着就开一圈,跑着就插进当前发言人那一轮。
        // 排在最前:压缩命令、以角色身份发送、插话这几条路对群壳都不成立
        if (Group is { } group)
        {
            (string postText, List<DataContent>? images) = Tray.BuildGroupPost(text, Tray.TakePending());
            Tray.FlushOwnedFiles(); //粘贴图落的盘归群壳：删群时一并删
            ScrollToEnd = true;
            await group.PostAsync(postText, images);
            return;
        }

        // 手动压缩:任务的自然边界由你比水位更清楚,在边界上压缩,交接文档质量高得多。
        // 命令后跟的文字作为额外指示随写文档的请求一起交给模型(见 TryParseCompact)
        if (CommandPaletteViewData.TryParseCompact(text, out string? compactExtra))
        {
            if (IsGenerating)
            {
                // 运行中命令没处安放:把字还给输入框并明说,静默吞掉就是"点了没反应"
                InputText = text;
                _messages.ShowNotification(
                    Loc.Text(LangKey.CompactWhileRunning), severity: MessageSeverity.Warning);
                return;
            }

            if (CurrentSession is not { } current)
            {
                // 空会话(新建未发首轮):没有可压缩的内容,明说而不是静默吞掉
                _messages.ShowNotification(
                    Loc.Text(LangKey.HandoffNothingToCompact), severity: MessageSeverity.Information);
                return;
            }

            // 用全局事实而非本地 Busy:同会话可能被另一窗口/外驱压缩,本地 driver 看不到
            if (TurnDriver.IsCompacting(current.SessionId))
            {
                // 正在整理时再敲一次:防重复写两份交接文档、出两张卡
                _messages.ShowNotification(
                    Loc.Text(LangKey.CompactAlreadyInProgress), severity: MessageSeverity.Information);
                return;
            }

            if (RefuseBlockedTurn(text)) return;
            await _driver.CompactAsync(current, current.Runner, compactExtra);
            return;
        }

        // 清空记忆 = 不带总结的记忆压缩:模型从清空提示起看不见之前的内容,界面与原始文件(转录)保留
        if (CommandPaletteViewData.TryParseClear(text))
        {
            if (IsGenerating)
            {
                InputText = text;
                _messages.ShowNotification(
                    Loc.Text(LangKey.ClearWhileRunning), severity: MessageSeverity.Warning);
                return;
            }

            if (CurrentSession is not { } toClear)
            {
                _messages.ShowNotification(
                    Loc.Text(LangKey.ClearNothing), severity: MessageSeverity.Information);
                return;
            }

            // 正在整理时再敲一次同样拒绝:清空提示与交接文档都会写进历史,并发两条会搞乱供给起点
            if (TurnDriver.IsCompacting(toClear.SessionId))
            {
                _messages.ShowNotification(
                    Loc.Text(LangKey.CompactAlreadyInProgress), severity: MessageSeverity.Information);
                return;
            }

            if (RefuseBlockedTurn(text)) return;
            // 破坏性操作,先确认再清;确认文案说明界面与原始文件会保留
            if (!await _messages.ConfirmAsync(Loc.Text(LangKey.ClearConfirmText))) return;
            await _driver.ClearAsync(toClear, toClear.Runner);
            return;
        }

        // 运行中输入 = 插话:入注入队列,agent 下一次机会消费。
        // 此刻<b>不进时间轴</b>:它在时间轴上的位置是"模型消费它的那一刻",由执行者在那一刻
        // 发 UserMessageContent 画出来。发送时就画会把它排在正在流的回复前面,而历史里它在后面。
        // 等待期间在输入区挂一条待发提示,免得看着像没发出去
        if (IsGenerating)
        {
            // 群成员会话正在跑群里那一轮:打字不该插话——插话的回应会被群轮按「这一轮正文」
            // 收成群发言,私聊就泄进群里了。掉到正常发送路径:轮次运行器过闸时叫停那一轮,私聊完再接回(ADR 0063)
            if (GroupMember?.IsRunningGroupTurn(_driver.IsRunning) != true)
            {
                // 插话与正常发送共用同一套组装:附件盘上的图要进消息,不能只发 text
                List<ConversationAttachment>? interjectionAttachments = Tray.TakePending();
                ChatMessage? interjection = CurrentSession == null
                    ? null
                    : BuildOutgoingMessage(text, interjectionAttachments);
                if (await Interjections.TryInjectAsync(interjection, text, interjectionAttachments)) return;

                // 排不进去(执行者还在装配、或这个执行者不支持注入):字和附件已还回去,明说一声
                _messages.ShowNotification(
                    Loc.Text(LangKey.AgentInterjectUnavailable), severity: MessageSeverity.Warning);
                return;
            }

            // 他正在群里发言:明说先停下那一轮,接着走下面的正常发送路径
            _messages.ShowNotification(
                Loc.Text(LangKey.GroupMemberPreemptTip), severity: MessageSeverity.Information);
        }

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

        // 乐观显示的气泡此刻就接上来源:轮首流里会再来一次同一个实例(UserMessageContent),
        // 转录器按引用认出它才不会画第二遍;副本落盘时由 WireStreamed 换成历史里那一条
        // 乐观气泡：用户消息创建时就带了标识，所以身份是正式的，落盘后不需要回填
        TextConversationItem optimistic = _itemActions.Wire(
            ConversationItemFactory.CreateUser(text, userMessage, attachments), userMessage);
        optimistic.SetIdentity(ConversationItemIdentity.ForMessage(userMessage, EConversationItemKind.Text));
        ItemSink.Add(optimistic);
        ScrollToEnd = true;
        await _turns.RunAsync(userMessage, text);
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
        // 这一整条线分六段打点（置 UIHARU_STARTUP_PROBE=1 才出）：点击那一帧的几段在本方法里，
        // 取消回调在后台那段自己报，轮末对账在 Signals 那边报，最后总账是 click-to-idle。
        // 要定位「卡在哪」就看这六个数，别再靠猜
        long stopBegin = StartupPhaseProbe.Begin();

        // 这两个必须在 UI 线程上先读：它们是视图状态，交出去之后就读到别人的了
        bool externallyDriven = IsExternallyDriven;
        string? sessionId = CurrentMeta?.SessionId;
        // 点击这一刻记下来：轮末转空闲时（可能在别的线程上）用它报「点了到界面真的松手」多久
        _stopClickTicks = sessionId == null ? 0 : StartupPhaseProbe.Begin();
        _stopClickSessionId = sessionId;
        long cancelBegin = StartupPhaseProbe.Begin();

        _ = Task.Run(() =>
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
            finally
            {
                StartupPhaseProbe.End("conversation/stop:cancel", cancelBegin);
            }

            // 令牌先停、再收卡：反过来的话那张「已拒」的回应可能让这一轮抢在取消落地前
            // 又发一次请求。卡在界面集合上，回 UI 线程收
            Dispatcher.UIThread.Post(() =>
            {
                long approvalsBegin = StartupPhaseProbe.Begin();
                _transcript.CancelPendingApprovals();
                StartupPhaseProbe.End("conversation/stop:approvals", approvalsBegin);
            });
        });

        // 群壳的「在跑」是调度器那一圈,停它才停得下当前发言人与后面还没轮到的人
        long groupBegin = StartupPhaseProbe.Begin();
        Group?.Stop();
        StartupPhaseProbe.End("conversation/stop:group", groupBegin);

        long interjectionsBegin = StartupPhaseProbe.Begin();
        _ = Interjections.CancelAllAsync(); //停止后待发的插话不该还挂在输入区,也从队列撤掉
        StartupPhaseProbe.End("conversation/stop:interjections", interjectionsBegin);

        StartupPhaseProbe.End("conversation/stop:ui", stopBegin);
    }

    // 点击停止那一刻的时间戳与所属会话：轮末转空闲时（可能在后台线程上）用它报总账。
    // 0 表示探针没开或没有会话，End 会忽略
    private long _stopClickTicks;
    private string? _stopClickSessionId;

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
