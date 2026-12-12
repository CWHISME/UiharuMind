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
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.Core.Diagnostics;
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
/// 会话信号与外部事件：历史被追加或替换、运行态变了、名下委派交回了、全局换了模型或语言。
///
/// 这些回调<b>大多来自后台线程</b>，所以每个都先判归属再 marshal，界面属性只在 UI 线程上动；
/// 判据一律取登记处而非本地驱动——本地闲着不代表会话空闲。
///
/// <para>
/// <b>入口</b>：<see cref="OnSessionHistoryAppended"/> 落盘了一段
///   · <see cref="OnObservedTurnEnded"/> 旁观的那轮结束
///   · <see cref="OnSessionRunStateChanged"/> 运行态变了
///   · <see cref="ReconcileHistoryTail"/> 尾部对账兜底
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    /// <summary>
    /// 某个会话刚报了一次用量（来自执行线程）。两处要跟：群的成员列表那一行；
    /// 以及本窗口正旁观着别处跑的那一轮（群轮、子代理）——自己跑的那一轮由逐块通知刷，不走这里。
    /// 归属在执行线程上先认：报用量是高频事件，缓存着的每个实例都收得到，不相干的不该排进 UI 线程
    /// </summary>
    private void OnSessionUsageReported(string sessionId)
    {
        Group?.OnSessionUsageReported(sessionId);
        if (sessionId != CurrentMeta?.SessionId) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_driver.IsRunning || CurrentSession is not { } session) return;

            Usage.RestoreFrom(session);
            Usage.Refresh();
            // 别处驱动的那一轮每发一次请求报一次用量，借这个信号把界面追到历史末尾。
            // 它<b>不依赖本视图挂在哪个会话本体上</b>：历史追加与内容流观察都挂在会话实例上，
            // 那一份一旦不是正在被写的那一份，两条通道会同时哑掉，界面就只剩轮末对账可等
            // （实机：唤醒轮跑十几分钟，界面一动不动）。用量上报走的是全局事件，不会跟着一起哑
            _stream.CatchUpTail("service call usage");
        });
    }

    /// <summary>
    /// 运行态登记处变了。<b>可能来自后台线程</b>（无头执行与子代理都不在 UI 线程上），
    /// 所以 marshal 之后再动界面属性
    /// </summary>
    /// <param name="sessionId">状态变化的会话</param>
    private void OnSessionRunStateChanged(string sessionId)
    {
        // 别人的运行态也要看一眼:派出去的子会话卡在审批上时,派活那张卡要挂出提示。
        // 只认自己名下的:并行群聊里成员运行态抖得很勤,缓存着的每个实例都收得到
        if (sessionId != CurrentMeta?.SessionId)
        {
            if (IsOwnSubSession(sessionId)) RefreshSubSessionApprovalWait(sessionId);
            Group?.OnSessionRunStateChanged(sessionId);
            return;
        }

        // 本会话转空闲了：唤醒轮之类别处驱动的轮次到此应该已经把内容留在了历史里，
        // 还对不上就是实时通道漏了，对一次尾部（方法内部只在没人跑时动手）
        bool busy = SessionManager.Instance.Running.IsBusy(sessionId);
        if (!busy)
        {
            // 若这是刚被「停止」的那一轮：报「点了到真的转空闲」有多久。探针没开时为 0，End 忽略
            if (sessionId == _stopClickSessionId)
            {
                StartupPhaseProbe.End("conversation/stop:click-to-idle", _stopClickTicks);
                _stopClickSessionId = null;
                _stopClickTicks = 0;
            }

            ReconcileHistoryTail("session idle");
        }
        Dispatcher.UIThread.Post(() =>
        {
            // 别处开跑了(唤醒轮、子会话被续跑):实时流要往条目末尾追加,停在旧消息那段就接不上。
            // 运行登记早于第一段内容,这一步排在内容之前
            if (busy) ReturnToLatestIfDetached();
            NotifyRunStateChanged();
            NotifyBusyChanged(); //忙碌文案里有"别处正在跑"那一档,它跟着运行态变
        });
    }

    /// <summary>
    /// 这个会话的历史被追加了。两条来路：一轮跑完/跑到某次服务调用时的落盘，
    /// 以及别处往我的历史里写了东西（子会话把后续报告交回派活者）。
    ///
    /// 粒度是每次服务调用，不是逐 token——逐 token 走的是实时内容流
    /// （<c>ChatSession.LiveTurn</c>），本方法据此分三档处理。
    /// </summary>
    /// <param name="fromIndex">新增段的起始下标</param>
    private void OnSessionHistoryAppended(int fromIndex)
    {
        // 自己正在跑的那一轮由实时流渲染,整段再补一遍就是每条显示两次
        bool ownTurn = _driver.IsRunning;
        // 别人驱动的那一轮也在往我这里流内容,同理:流已经渲染过的不能再渲染一遍
        bool streaming = CurrentSession?.LiveTurn.IsTurnRunning == true;

        Dispatcher.UIThread.Post(() =>
        {
            if (CurrentSession is not { } session) return;
            // 定格一份：这个回调本身就是「刚有人写完了历史」，写方随时可能再追加，
            // 取活引用再按下标切片，尾巴一变就 ArgumentOutOfRange 或者少画几条
            ChatMessage[] history = session.History.Snapshot();
            if (fromIndex < 0 || fromIndex >= history.Length) return;
            _stream.AppendPersisted(history, fromIndex, ownTurn, streaming);
            // 只念正在看的会话：后台跑着的会话不该突然出声
            if (IsDisplayed) _readAloud?.ReadNew(history.Skip(fromIndex), _currentCharacter?.CharacterId);
            if (!ownTurn) Usage.Refresh(); //本轮的用量由 UsageObserved 逐块刷,这里重复一次只会抖
            Search.NotifyHistoryChanged();
        });
    }

    /// <summary>
    /// 观察的那一轮结束了：拿历史对一遍自己画出来的东西，顺序对不上就重放这一窗。
    ///
    /// 为什么要有这道网：一轮跑着的时候条目仍来自两股（实时内容流、历史落盘）。
    /// 边界与用户消息已由执行者在流里明说（推演那版错过两次："回答排在提问前面"
    /// "同一句话两条"），这里兜的是剩下那几类历史专属条目的顺序。<b>错了能自己纠正</b>
    /// 比每次靠截图发现强，顺带在日志里留痕——不然下一次还是只能靠用户告诉我。
    ///
    /// 代价是重放那一窗会让 markdown 重新渲染（闪一下），所以只在真的对不上时做。
    /// </summary>
    private void OnObservedTurnEnded()
    {
        if (_driver.IsRunning) return; //自己那一轮由 Persisted 通知负责配对,不走这里

        Dispatcher.UIThread.Post(() =>
        {
            if (CurrentSession is null) return;
            // 观察窗里没被认领的审批卡（复开的窗口、超时已拒的）到此不会再有人点，
            // 按拒绝收视觉。已认领已决出的不受影响（幂等）。
            _transcript.CancelPendingApprovals();
            _stream.Reconcile("observed turn ended");
            // 群成员那一轮的进群标记是落盘之后才盖的，接来源那一刻可能还没有：轮末补读一遍
            if (IsGroupMemberSession)
            {
                foreach (ConversationItemBase item in Items) item.RefreshFromSource();
            }
        });
    }

    /// <summary>
    /// 名下某个子会话的状态变了。
    ///
    /// 「等待审批」从前挂在父会话流里那张工具卡上，已删——审批是<b>报警</b>，
    /// 而一张跑了几十轮就滚没的卡找不到人（见 ADR 0025）。这里只刷卡片的
    /// 「已派出 / 结果待回」，那一档说的是这张卡此刻是不是在说实话，不是报警。
    /// </summary>
    /// <param name="subSessionId">子会话标识（本方法只用它判归属，刷的是整批卡）</param>
    private void RefreshSubSessionApprovalWait(string subSessionId)
    {
        if (subSessionId.Length == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            _transcript.RefreshSubSessionPending();
            NotifySubAgentStatusChanged();
        });
    }

    /// <summary>这个会话是不是本会话派出去的子会话。只读索引，后台线程上也可调</summary>
    private bool IsOwnSubSession(string sessionId) =>
        CurrentMeta?.SessionId is { } self && SessionManager.Instance.GetMeta(sessionId)?.ParentSessionId == self;

    /// <summary>历史里的某一条被别处原地换掉了（后续报告替换了上一份），见 <see cref="ConversationHistoryRenderer.Replace"/></summary>
    /// <param name="index">被替换的下标</param>
    /// <param name="replaced">被换掉的那一条（界面靠它认回自己渲染出的条目）</param>
    private void OnSessionHistoryReplaced(int index, ChatMessage replaced)
    {
        if (_driver.IsRunning) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (CurrentSession is not { } session) return;
            ChatMessage[] history = session.History.Snapshot();
            if (index < 0 || index >= history.Length) return;

            _history.Replace(history, index, replaced);
            Search.NotifyHistoryChanged();
        });
    }

    /// <summary>
    /// 尾部对账兜底：交回报告/唤醒回复已落盘、但实时通道都没画出来时补齐。
    /// 只做 marshal，判定与执行归 <see cref="ConversationHistoryReconciler"/>。
    ///
    /// 守卫全部放到 UI 线程上判：两个调用点都可能来自后台线程，在后台读共享状态本身就是
    /// 数据竞争，还容易读到旧值误判「空闲」。Post 一次的成本远低于赌一个线程安全。
    /// </summary>
    /// <param name="reason">触发来源，进日志，方便区分是哪条路兜住的</param>
    private void ReconcileHistoryTail(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            long reconcileBegin = StartupPhaseProbe.Begin();
            _stream.Reconcile(reason);
            StartupPhaseProbe.End($"conversation/reconcile:{reason}", reconcileBegin);
        });
    }

    /// <summary>名下的后台委派多了或少了一个。<b>可能来自后台线程</b>，marshal 之后再通知绑定</summary>
    private void OnPendingWorkChanged(string sessionId)
    {
        if (sessionId != CurrentMeta?.SessionId) return;
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(HasPendingWork));
            OnPropertyChanged(nameof(HasBackgroundWorkOnly));
            OnPropertyChanged(nameof(RunStatusKey));
            NotifySubAgentStatusChanged();
            // 流里那几张委派卡也要跟着改档:工具调用早返回了,光看结果它们全是「成功」
            _transcript.RefreshSubSessionPending();

            // 全部交回了：该到的报告都已落盘，此刻还对不上就是实时通道漏了，对一次尾部。
            // pending 判据必须在这里重读：事件来自后台线程，在外面读到的是旧值，
            // 会把「还没交完」看成「交完了」提前对一次空账。
            if (!PendingWork.Has(sessionId)) _stream.Reconcile("background work settled");
        });
    }

    /// <summary>
    /// 全局当前模型变了。<b>这个通知来自后台线程</b>——远程模型就绪那一下是
    /// <c>StartChatModelAsync</c> 的异步续体回调的（见 <c>LlmManager.TryCheckModelRunning</c>），
    /// 而这里要改的全是绑定属性：模型名、附件警示、用量分母，还有由此触发的顶栏读数
    /// （<see cref="ProviderStatusViewData.Pump"/>）。不在 UI 线程上站定，第一个读控件属性的
    /// 订阅者就会抛「The calling thread cannot access this object」。
    /// </summary>
    private void OnCurrentModelChanged(ModelRunningData? model)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnCurrentModelChanged(model));
            return;
        }

        OnPropertyChanged(nameof(SessionModelLabel));
        SessionModel.Refresh(); //默认项的跟随对象变了,下拉标签跟着变
        Tray.NotifyVisionStateChanged(); //换成非视觉模型时,待发的图就该立刻出警示
        // 上限是跟着模型走的:换个模型,占用的分母、三条水位与配色档位全都变了
        Usage.Refresh();
    }

    private void OnLanguageChanged()
    {
        InputPlaceholder = Loc.Text(_inputPlaceholderKey);
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeTooltip));
        OnPropertyChanged(nameof(PermissionTooltip));
        OnPropertyChanged(nameof(SenderTooltip));
        Usage.Refresh(); //压缩水位那句提示是在 C# 里拼的,不会自己跟着语言变
        SubAgentStatuses.Refresh(CurrentMeta?.SessionId, force: true); //同上:那几行的文案也是取一次存一次
    }

    /// <summary>
    /// 主题切换后重取工作目录卡上的项目色。<c>WorkspaceColor</c> 是绑定值，
    /// 不通知就不会重算，而 <see cref="WorkspaceTint.For"/> 是按当前主题取亮度的。
    /// </summary>
    private void OnWorkspaceThemeVariantChanged(object? sender, EventArgs e)
    {
        Workspace.RefreshWorkspaceColor();
    }
}
