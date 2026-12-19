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
/// 运行态的投影与轮次通知的落点：此刻在不在跑、跑的哪一段、界面该显示什么，以及一轮结束前后发生的那些事。
///
/// 「在跑」不止一个判据（自己的装配、自己的驱动、别处驱动的那一轮），三者不能互相替代；
/// 而「未了结的工作」又是另一个量，它不驱动忙碌与停止，只驱动那颗状态点。
///
/// <para>
/// <b>入口</b>：<see cref="IsGenerating"/> / <see cref="CanStop"/> / <see cref="HasPendingWork"/>
///   · 轮次通知 <see cref="OnTurnNotice"/>
///   · 消息边界 <see cref="OnMessageBoundaryReached"/>
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    /// <summary>本轮已跑的时长（发送那一刻起，每秒刷一次；空闲时为空串）</summary>
    [ObservableProperty] private string _runningElapsedText = string.Empty;

    private DispatcherTimer? _runTimer; //跑着的时候才存在，每秒把时长刷进界面

    private DateTimeOffset _runStartedAt; //本轮起点(墙钟)：自己那轮是发送时刻，外驱那轮从会话本体取

    /// <summary>是否有可重新生成的目标。会话构建中沿用可见状态,避免切会话时按钮闪烁</summary>
    public bool CanRegenerate => !IsGenerating && (IsSessionLoading || Items.Any(x => x.CanRetry));

    partial void OnIsSessionLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRegenerate));
    }

    /// <summary>
    /// 本轮是否正在跑。装配会话的那一小段也算在内——那时执行者还没接手，
    /// 但界面必须已经显示停止按钮，否则用户能在装配期间再发一条。
    /// </summary>
    public bool IsGenerating => _turns.IsPreparing || _driver.IsRunning || IsExternallyDriven;

    /// <summary>此刻是否正在整理交接文档（压缩不是轮次，<c>IsGenerating</c> 不涵盖它）</summary>
    public bool IsCompacting => _driver.Busy == ETurnBusy.Compacting;

    /// <summary>
    /// 停止按钮此刻该不该在。
    ///
    /// 压缩<b>不是轮次</b>（<see cref="IsGenerating"/> 为假），但它同样是一次模型请求、同样要停得下来：
    /// 按钮在那几秒里消失的话，用户看着"正在进行记忆压缩…"却无从下手。
    /// 停止键按下去走的是同一条路——<c>TurnDriver.Cancel</c> 连带取消压缩自己那个取消源
    /// </summary>
    public bool CanStop => IsGenerating || IsCompacting;

    /// <summary>
    /// 此刻有没有<b>本实例自己发起</b>的活在跑（装配、一轮、整理交接文档）。弃用本实例会取消它；
    /// 旁观别处跑的那一轮（<see cref="IsExternallyDriven"/>）不算，弃了不影响那边。
    /// 变化随 <see cref="IsGenerating"/> 一起通知
    /// </summary>
    public bool IsRunningOwnWork => _turns.IsPreparing || _driver.IsRunning || IsCompacting;

    /// <summary>
    /// 本会话名下还有<b>未了结的工作</b>：自己这一轮，或者名下还没交回报告的后台子代理、还在跑的后台任务。
    ///
    /// ⚠️ 它<b>不是</b> <see cref="IsGenerating"/>，两者不可合并（见 CONTEXT.md「未了结的工作」）。
    /// 这一个只驱动指示器；<see cref="IsGenerating"/> 还管着停止按钮与「打字走插话还是走发送」，
    /// 而后台子代理跑着时主代理那一轮<b>已经结束、没有轮次可插</b>——拿它去点亮忙碌，
    /// 用户打的字会进注入队列，一直等到几分钟后的唤醒轮才被消费。
    /// </summary>
    public bool HasPendingWork => IsGenerating
                                  || PendingWork.Has(CurrentMeta?.SessionId);

    /// <summary>
    /// 本会话这一轮是<b>别处</b>在驱动的（子代理跑着、定时任务无人值守跑着、
    /// 或者同一个会话在另一个界面壳里跑着）。
    ///
    /// 判据只能取运行态登记处：自己的 <see cref="_driver"/> 闲着并不代表会话空闲。
    /// 认错的后果不是显示不好看——用户打的字会走「发下一轮」而不是「插话」，
    /// 排进了队列却什么都不说（见 ADR 0021 的外驱条目）。
    /// </summary>
    public bool IsExternallyDriven =>
        !_driver.IsRunning && SessionManager.Instance.Running.IsBusy(CurrentMeta?.SessionId);

    /// <summary>
    /// 状态点配色键。三档而不是两档：本会话闲着、但名下还有后台子代理没交回报告，
    /// 既不是「在跑」也不是「空」——用户此刻要知道的正是这一档（见 CONTEXT.md「未了结的工作」）
    /// </summary>
    public string RunStatusKey => IsGenerating ? "Ready" : HasBackgroundWorkOnly ? "Progress" : "Idle";

    /// <summary>本会话这一轮没在跑，但名下还有后台子代理没交回报告</summary>
    public bool HasBackgroundWorkOnly => !IsGenerating && HasPendingWork;

    /// <summary>输入区上方的子代理状态行（等审批 / 在跑 / 压着等交回）</summary>
    public SubAgentStatusBarViewData SubAgentStatuses { get; } = new();

    /// <summary>输入区上方的后台任务行（每个在跑的任务一行，带停止）</summary>
    public BackgroundTaskStatusBarViewData BackgroundTasks { get; } = new();

    /// <summary>名下子代理或后台任务的处境变了：状态行跟着刷。只在 UI 线程上调</summary>
    private void NotifySubAgentStatusChanged()
    {
        SubAgentStatuses.Refresh(CurrentMeta?.SessionId);
        BackgroundTasks.Refresh(CurrentMeta?.SessionId);
    }

    /// <summary>
    /// 本会话此刻卡在什么具名的事情上。两个来源合并成一处：驱动那一层（整理交接文档）
    /// 与执行者那一层（MCP 预连退役后暂时没有，ADR 0079）；驱动优先，正在发请求的那件事更该说。
    /// </summary>
    public ETurnBusy Busy => _driver.Busy != ETurnBusy.None
        ? _driver.Busy
        : CurrentRunner?.Busy ?? ETurnBusy.None;

    /// <summary>
    /// 忙碌提示的文案；不忙时为空串，那一处整块不显示。
    /// 枚举 → 本地化键的映射只此一处——Core 侧不带文案，见 <see cref="ETurnBusy"/>
    /// </summary>
    public string BusyLabel
    {
        get
        {
            // 群壳自己那一轮不跑（ADR 0046），忙碌文案单独说：谁在发言
            if (Group?.BusyLabel() is { } groupBusy) return groupBusy;

            return Busy switch
            {
                ETurnBusy.Compacting => Loc.Text(LangKey.HandoffWriting),
                _ => string.Empty,
            };
        }
    }

    private void OnDriverStateChanged()
    {
        NotifyRunStateChanged();
        NotifyBusyChanged();
    }

    private void NotifyRunStateChanged()
    {
        OnPropertyChanged(nameof(IsGenerating));
        OnPropertyChanged(nameof(CanStop)); //压缩期间也显示停止按钮，它随 IsGenerating 一起翻
        OnPropertyChanged(nameof(RunStatusKey));
        OnPropertyChanged(nameof(CanRegenerate));
        OnPropertyChanged(nameof(SendButtonText)); //跑着的时候它显示「插话」
        OnPropertyChanged(nameof(HasPendingWork)); //自己这一轮也算「未了结的工作」
        OnPropertyChanged(nameof(HasBackgroundWorkOnly));
        SyncRunTimer();
    }

    /// <summary>
    /// 运行计时与 <see cref="IsGenerating"/> 同步：进入运行态就从此刻起每秒刷一次，
    /// 回到空闲就停掉并清空。起点是「发送」而不是「首 token」——装配那几秒也算在内，
    /// 否则模型迟迟不回时显示的时间对不上用户的体感。
    /// 外驱那一轮在打开窗口之前就开跑了，起点从会话本体取（<c>TurnDriver</c> 起跑时盖章），
    /// 取不到才按装载时刻起算。
    /// </summary>
    private void SyncRunTimer()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncRunTimer);
            return;
        }

        if (IsGenerating)
        {
            if (_runTimer != null) return; //已经在计了：起点保持发送那一刻，不重来
            DateTimeOffset startedAt = CurrentSession?.CurrentRunStartedAt ?? DateTimeOffset.Now;
            if (startedAt > DateTimeOffset.Now) startedAt = DateTimeOffset.Now;
            _runStartedAt = startedAt;
            RefreshRunningElapsed();
            _runTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
                (_, _) => RefreshRunningElapsed());
            _runTimer.Start();
        }
        else
        {
            _runTimer?.Stop();
            _runTimer = null;
            RunningElapsedText = string.Empty;
        }
    }

    private void RefreshRunningElapsed() =>
        RunningElapsedText = FormatRunElapsed(DateTimeOffset.Now - _runStartedAt);

    /// <summary>
    /// 时长排版：语言无关，只放数字（60 秒内 <c>12s</c>，1 小时内 <c>01:23</c>，再长 <c>1:02:03</c>）。
    /// </summary>
    internal static string FormatRunElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        int total = (int)elapsed.TotalSeconds;
        if (total < 60) return $"{total}s";
        int seconds = total % 60;
        int minutes = total / 60;
        if (minutes < 60) return $"{minutes:D2}:{seconds:D2}";
        return $"{minutes / 60}:{(minutes % 60):D2}:{seconds:D2}";
    }

    /// 忙碌态可能从后台线程上抛(装配在后台线程上),而绑定要求属性变更在 UI 线程上发生
    private void NotifyBusyChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(Busy));
            OnPropertyChanged(nameof(BusyLabel));
            OnPropertyChanged(nameof(CanStop)); //压缩开始/收尾各翻一次，停止按钮跟着出现与收起
        });
    }

    /// <summary>
    /// 轮内的一次消息边界：<b>不在界面上的实例</b>在此把条目压回后台上限。
    ///
    /// 为什么非得在这里插一手：落盘通知一整轮才来一次，而一轮 agent 回复可以跑几十次
    /// 服务调用、堆出几百个条目。只在轮末裁，等于「切走的会话按一屏留」这条口径
    /// 在长轮次里整轮失效——切回去照样是几百条一次性重新实体化，
    /// 用户看到的就是「明明做过截断，切回运行中的会话还是很长」。
    ///
    /// 前台也裁，只是按宽得多的运行期上限（Agent 120 / Chat 30），而且<b>只在跟底时</b>——
    /// 那道闸在裁剪器里（<c>canTrimSource</c>），用户一上滚就自动关掉，正在读的内容不会被抽走。
    /// 前台这一半本来出于「流式中途裁会打乱跟底与 Offset」的顾虑没做，实测把它按回去了：
    /// 一轮长下来光会话流的控件对象图就能涨 86MB（一张卡上百个控件，列表还没有虚拟化），
    /// 而那个峰值正是 GC 提交量下不来的源头。消息边界是轮内最安稳的时机：流段刚收尾，
    /// 来源消息也刚落盘，锚点与滚动位置都是确定的。
    ///
    /// 回填必须走在裁剪前面——锚点就是回填出来的那些来源消息。
    /// </summary>
    private void OnMessageBoundaryReached()
    {
        // 一次边界只取一份快照，配对与补尾巴共用：两者紧挨着跑，各取一份就是白复制一遍整份历史
        IReadOnlyList<ChatMessage> history = CurrentRunner?.GetHistory() ?? [];
        _itemActions.WireStreamed(history);
        // 驱动方在这次落盘后已把统计盖进内存历史（轮内盖章，见 TurnDriver），
        // 上一批冻成纯字数/空白的卡此刻就能认领存档，不必等到轮末。只读不写，幂等；
        // 正在流的那几张来源还没配好，自动跳过。
        AdoptPersistedTimings();
        // 边界是轮内唯一「历史与界面都该自洽」的时刻：这次调用已落盘、流也收了段，
        // 流那一侧漏画的在这里补上。不补就只剩轮末对账——一轮十几分钟界面就冻十几分钟
        _stream.CatchUpTail("message boundary", history);
        _stream.TrimToBudget();
    }

    /// <summary>
    /// 运行侧通知 → 界面动作。措辞在这里落地：Core 只说发生了什么，本地化不下沉。
    /// </summary>
    /// <param name="notice">通知</param>
    private void OnTurnNotice(TurnNotice notice)
    {
        switch (notice.Kind)
        {
            case ETurnNotice.Started:
                OnPropertyChanged(nameof(SessionModelLabel)); //本轮实际使用的模型此刻可解析
                // 没选过模型的会话在这一刻已被定格成本轮实际用的那个（见 TurnDriver），
                // 下拉里的「默认」要跟着变成那一项，否则会话头说不跟随、下拉还指着跟随
                SessionModel.Refresh();
                break;

            case ETurnNotice.RoundCompleted:
                // 与转录器的内务工具通知同一口径:不等它,todo 面板迟一步刷无妨,
                // 等的话会与下一轮的 RunAsync 抢执行者那把门闸
                _ = RefreshTodosAsync();
                // 装配可能在本轮开头因事实变化而重建(换模型、改角色卡、MCP 取回新工具),
                // 所以能力面板跟着每轮刷一次,而不是只在挂接时刷
                _ = RefreshCapabilitiesAsync();
                break;

            case ETurnNotice.Persisted:
                _itemActions.WireStreamed(CurrentRunner?.GetHistory() ?? []);
                AdoptPersistedTimings();
                // 裁剪必须排在回填之后:锚点就是回填出来的那些来源消息。
                // 不在界面上的会话直接按首屏量级裁——它在后台可能还要跑很多轮,
                // 每轮都只裁回运行期上限的话,切回去照样是一屏之外的条目在重新实体化
                _stream.TrimToBudget();
                break;

            case ETurnNotice.Ended:
                _transcript.ResolveApprovals(_transcript.PendingApprovals.ToList());
                SessionsChanged?.Invoke();
                // 流式期间的 UsageObserved 走防抖合并,停流后立刻补刷最终值,
                // 不能等下一个事件或防抖窗口——否则最后一个数要拖 250ms 才上屏
                Usage.RefreshCoalesced(force: true);
                // 这轮结束还没消费的插话不会再有机会被这轮消费,留着只会让下一轮莫名收到旧话
                _ = Interjections.CancelAllAsync();
                // 一轮跑完额度大概变了。挂在 Ended 而不是 OnObservedTurnEnded：后者对自己那一轮
                // 直接早退(`_driver.IsRunning`)，而用户自己发的那一轮正是烧额度的那一轮（ADR 0094）
                ProviderStatus.NotifyTurnEnded();
                break;

            case ETurnNotice.Failed:
                ItemSink.Add(new ErrorItem { Message = notice.Payload ?? string.Empty });
                break;

            case ETurnNotice.ProviderRejected:
                // 上游拒收（安全检查未通过）：SDK 的英文原文对用户没有可操作性，换成一句能照着做的，
                // 原话附在下面供查证。不说「你的内容没问题」——这一码也可能是真的内容判决，我们分不出来
                ItemSink.Add(new ErrorItem
                {
                    Message = string.IsNullOrWhiteSpace(notice.Payload)
                        ? Loc.Text(LangKey.UpstreamRejected)
                        : $"{Loc.Text(LangKey.UpstreamRejected)}\n{notice.Payload}",
                });
                break;

            case ETurnNotice.Refused:
                // 发送前已问过一次,能走到这里是问过之后、开跑之前那一瞬的竞态。用提示而不是错误条目:
                // 用户消息没进历史,空闲对帐会按历史重放,条目留不住
                if (Enum.TryParse(notice.Payload, out ETurnBlock refused)) ShowTurnBlocked(refused);
                break;

            case ETurnNotice.ScrollToEnd:
                ScrollToEnd = true;
                break;

            case ETurnNotice.UsageObserved:
                // 流式期间 provider 通常每个 chunk 都带 UsageContent,逐块直达会让状态栏文本与
                // ToolTip 面板跟着每个 chunk 重排而闪烁;合并到 250ms 窗口内一次性刷新。
                // 账本值仍逐块记准,这里只是界面刷新频率的节流,与打字防抖同一套路
                Usage.RefreshCoalesced();
                break;

            case ETurnNotice.KnowledgeRetrieved:
                // 落盘那份由 SessionChatHistoryProvider 在轮末插进历史,这里只管本轮即时可见;
                // 两者内容同源,重载会话后由回放分支再造出同一张卡
                // 实时知识卡没有来源消息（落盘那份才有），但两侧用的是<b>同一份检索文本</b>，
                // 所以按内容建身份：落盘补画时键相等，重复的那张被挡掉
                ToolCallItem knowledgeCard = ConversationItemFactory.CreateKnowledgeCard(notice.Payload ?? string.Empty);
                knowledgeCard.SetIdentity(ConversationItemIdentity.ForContent(
                    notice.Payload ?? string.Empty, EConversationItemKind.Knowledge));
                ItemSink.Add(knowledgeCard);
                break;

            case ETurnNotice.HandoffWritten:
                _handoffWriting.Hide();
                // 压缩完成时占用已被重置(见 TurnDriver),进度条立即补刷,不等下一轮 Ended
                Usage.RefreshCoalesced(force: true);
                // 卡片默认由落盘/回放路径渲染(ConversationHistoryRenderer.Build 的 HandoffNote 分支),这里只收掉占位。
                // 但自己那一轮跑着时落盘路径走 AppendHandedBackReports——它只补后续报告，不画交接文档，
                // 所以这一条得在这里补。判据不再是「驱动方在不在跑」（那只是半条：外驱轮与空闲时
                // 落盘路径会画），而是「界面上到底有没有这张卡」——身份判重自己会挡掉重复
                if (CurrentSession is { } session) _history.EnsureHandoffCard(session.History.Snapshot());
                break;

            case ETurnNotice.HandoffFailed:
                _handoffWriting.Hide();
                ItemSink.Add(new ErrorItem { Message = Loc.Text(LangKey.HandoffFailed) });
                break;

            case ETurnNotice.HandoffAborted:
                // 自动压缩没写成：只收占位卡。它会随下一轮水位再试，每轮挂一张一样的错误卡只是噪音
                _handoffWriting.Hide();
                break;

            case ETurnNotice.HandoffNothingToCompact:
                _handoffWriting.Hide();
                ItemSink.Add(new ErrorItem
                    { Message = Loc.Text(LangKey.HandoffNothingToCompact) });
                break;

            case ETurnNotice.HandoffStarted:
                _handoffWriting.Show();
                break;

            case ETurnNotice.HandoffProgress:
                // 每几十字一次，只记数：上屏由占位卡自己的 1 秒跑表统一做
                _handoffWriting.ReportOutputTokens(notice.Count);
                break;
        }
    }

    /// <summary>
    /// 把驱动方盖进历史的耗时认回来（思考与工具同一条路）。只读不写：计时权威在 Core，
    /// 存档轮末已落过盘，这里把各卡 live 的 provisional 换成存档值。
    /// 取消打断的那轮不走 Persisted，它的思考段本就没进历史，不认领。
    /// </summary>
    private void AdoptPersistedTimings()
    {
        ThinkingItem.AdoptPersistedStats(Items);
        ToolCallItem.AdoptPersistedDurations(Items);
    }
}
