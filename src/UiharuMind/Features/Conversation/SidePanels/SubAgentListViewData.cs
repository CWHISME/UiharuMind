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
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.SidePanels;

/// <summary>
/// 右栏「子代理」面板：本会话总共派过哪些活、哪个还没收尾。
///
/// 存在的理由是<b>入口</b>：子会话不进左栏（那是跨会话导航），而工具卡片在一个跑了几十轮的
/// 会话里早就滚没了。两个入口各说一件事——卡片说「它在上下文里的位置」，这里说「全会话索引」，
/// 点进去是同一个动作（<see cref="SubSessionWindowOpener"/>）。
///
/// 数据不需要新存储：子会话本来就在会话索引里，按 <c>ParentSessionId</c> 过滤即得。
/// </summary>
public partial class SubAgentListViewData : ObservableObject, IDisposable
{
    private readonly Func<string?> _parentSessionIdSource;
    private readonly DispatcherTimer _tickTimer;
    private bool _hasRelevantChange; //合并窗口内是否出现过相关变化（只在 UI 线程读写）
    private bool _flushScheduled; //是否已排了那次收口重建（只在 UI 线程读写）

    /// <summary>本会话派出去的子会话，运行中置顶、组内按本轮开始倒序。整批替换而非逐条增删，避免 N 次集合通知</summary>
    public ObservableCollection<SubSessionDisplayItem> Items { get; private set; } = new();

    /// <summary>
    /// 此刻还在跑的条数。与 <c>Items.Count</c> 分开说：后者是「总共派过多少活」（只增不减），
    /// 而用户要知道的是「现在还有几件没完」。委派默认后台执行之后这个数常态大于 1
    /// </summary>
    public int RunningCount { get; private set; }

    /// <summary>还有没有在跑的（面板标题据此显示计数）</summary>
    public bool HasRunning => RunningCount > 0;

    /// <summary>名下脑会话数量（ADR 0082）：脑不列条目，只在页签内容顶部给一个数量提示</summary>
    public int BrainCount { get; private set; }

    /// <summary>有没有脑（显示顶部提示用）</summary>
    public bool HasBrains => BrainCount > 0;

    /// <summary>整理会话的数量提示文案（如「另有 M 次整理」）；空串不显示。界面上不提「脑」——那是内部叫法</summary>
    public string BrainCountText => HasBrains ? Loc.Text(LangKey.AgentSubAgentBrainCount, BrainCount) : string.Empty;

    /// <param name="parentSessionIdSource">当前展示会话的标识来源（窄依赖，不反向持有主壳）</param>
    public SubAgentListViewData(Func<string?> parentSessionIdSource)
    {
        _parentSessionIdSource = parentSessionIdSource;
        SessionManager.Instance.Running.StateChanged += OnRunningStateChanged;
        BackgroundSubAgentDispatcher.PendingWorkChanged += OnPendingWorkChanged;

        // 秒表只对「在跑」的条目有意义：只在有运行时才开，tick 只刷文本不重建集合。
        // 数据本体在落盘的 LastRunStartedAt 上，timer 停了数字不跳而已，切回来重算即恢复
        _tickTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _tickTimer.Tick += (_, _) =>
        {
            foreach (SubSessionDisplayItem item in Items)
            {
                if (item.IsRunning) item.RefreshRunTime();
            }
        };
    }

    public void Dispose()
    {
        _tickTimer.Stop();
        SessionManager.Instance.Running.StateChanged -= OnRunningStateChanged;
        BackgroundSubAgentDispatcher.PendingWorkChanged -= OnPendingWorkChanged;
    }

    /// <summary>
    /// 切换会话/类型/新建时换一套子代理索引。集合整批替换，只发一次属性通知——
    /// 原来逐条 Clear/Add 会发 N+1 次集合通知，虚拟化列表每次都要响应，数百条时就是数百次
    /// </summary>
    public void Reload() => Rebuild();

    /// <summary>
    /// 整批重读并一次性替换集合，避免逐条增删的通知风暴。
    /// 一次委派开始时会话刚进索引，所以运行态变化也是整批重读而不是只更新状态点；
    /// 差量更新要同时维护排序与「运行中置顶」，另配无头测试再上。
    /// </summary>
    private void Rebuild()
    {
        // GetSubSessions 已按 UpdatedAt 倒序返回，Split 单趟完成脑/在跑/已完成分组，
        // 每条只判一次运行态（进一次 Running 锁）；已有完成组天然保序，不必再排。
        (List<ChatSessionMeta> ordered, int running, int brainCount) = Split(
            SessionManager.Instance.GetSubSessions(_parentSessionIdSource()));
        BrainCount = brainCount;
        List<SubSessionDisplayItem> fresh = new(ordered.Count);
        foreach (ChatSessionMeta meta in ordered) fresh.Add(new SubSessionDisplayItem(meta));

        Items = new ObservableCollection<SubSessionDisplayItem>(fresh);
        RunningCount = running;
        OnPropertyChanged(nameof(Items));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(BrainCount));
        OnPropertyChanged(nameof(HasBrains));
        OnPropertyChanged(nameof(BrainCountText));

        // 计时器跟着「有没有在跑」走：没有就不空转
        if (HasRunning) _tickTimer.Start();
        else _tickTimer.Stop();
    }

    /// <summary>
    /// 运行登记处广播（<b>后台线程、同步</b>，订阅方只许判归属 + Post）。
    /// 参数是「状态变的那个会话」，主会话自己每轮起止、别的会话的子代理都会广播到这里，
    /// 但只有当前父会话名下的子会话才与本面板有关。归属判定要看 ParentSessionId，
    /// 需读 UI 持有的父会话标识并拿 SessionManager 锁，故放到 UI 线程回调里做。
    /// </summary>
    private void OnRunningStateChanged(string sessionId) => PostRebuild(() =>
    {
        string? parentId = _parentSessionIdSource();
        if (parentId == null) return false;
        if (string.Equals(sessionId, parentId, StringComparison.Ordinal)) return false; //主会话自己的轮次
        ChatSessionMeta? meta = SessionManager.Instance.GetMeta(sessionId);
        //查不到时保守重建：子会话可能刚进索引还没登记
        return meta == null || string.Equals(meta.ParentSessionId, parentId, StringComparison.Ordinal);
    });

    /// <summary>
    /// 后台活增减广播（<b>后台线程、静态事件</b>，所有父会话共用）。参数直接就是父会话标识。
    /// </summary>
    private void OnPendingWorkChanged(string parentId) => PostRebuild(() =>
        parentId != null && string.Equals(parentId, _parentSessionIdSource(), StringComparison.Ordinal));

    /// <summary>
    /// 合并同一帧内的连续变化：派活一轮里起止、审批挂起/放开、交回入队/出队会连着发好几条。
    /// 判归属放在 UI 线程回调里（后台那条路径只闭包捕获参数、不读 UI 属性也不拿锁）；
    /// 相关的先置脏标记，再排一次 Background 优先级的 flush——它天然排在已入队的 Normal 回调之后，
    /// 同一帧内的事件合并成一次重建。不用序号：两条 StateChanged 可能来自不同线程，
    /// Increment 的顺序不等于 Post 的入队顺序，靠序号判断「最后一条」会丢变化。
    /// </summary>
    /// <param name="isRelevant">在 UI 线程判定这次变化是否与当前面板相关</param>
    private void PostRebuild(Func<bool> isRelevant) => Dispatcher.UIThread.Post(() =>
    {
        if (!isRelevant()) return;
        _hasRelevantChange = true;
        if (_flushScheduled) return;
        _flushScheduled = true;
        Dispatcher.UIThread.Post(FlushRebuild, DispatcherPriority.Background);
    });

    /// <summary>收口重建：把合并窗口内的全部相关变化一次做完（UI 线程）</summary>
    private void FlushRebuild()
    {
        _flushScheduled = false;
        if (!_hasRelevantChange) return;
        _hasRelevantChange = false;
        Rebuild();
    }

    /// <summary>
    /// 单趟分组并排序：脑只计数不列条目；运行中置顶、组内按本轮起点倒序；已完成按 UpdatedAt 倒序。
    /// 不用 UpdatedAt 当单一排序键：运行中每次落盘它都变，状态一变就重排，顺序来回跳看着就是无序的。
    /// 每组各自排序、不依赖入参顺序，纯函数可单测；每条只判一次运行态，只进一次 Running 锁。
    /// <see cref="Rebuild"/> 与测试共用这一条路径，不再有生产/测试两套实现漂移。
    /// </summary>
    /// <returns>排好序的委派列表、运行中条数、脑条数</returns>
    public static (List<ChatSessionMeta> Ordered, int Running, int BrainCount) Split(
        IEnumerable<ChatSessionMeta> subs)
    {
        List<ChatSessionMeta> running = [];
        List<ChatSessionMeta> done = [];
        int brainCount = 0;
        foreach (ChatSessionMeta meta in subs)
        {
            if (meta.IsBrain)
            {
                brainCount++;
                continue;
            }
            if (SubSessionDisplayItem.IsRunningMeta(meta)) running.Add(meta);
            else done.Add(meta);
        }

        running.Sort((a, b) => (b.LastRunStartedAt ?? b.CreatedAt).CompareTo(a.LastRunStartedAt ?? a.CreatedAt));
        done.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        int runningCount = running.Count; //AddRange 之后 running 就含 done 了，先取
        running.AddRange(done);
        return (running, runningCount, brainCount);
    }
}

/// <summary>
/// 面板里的一项：一次委派。
///
/// 一个子会话可能被续跑多次（<c>ContinueAsync</c> 复用同一会话），所以「运行时间」指的是
/// <b>最近一轮</b>：运行中显示「本次已运行」，跑完显示「末轮耗时」——而不是把中间所有空档
/// 都算进去的墙钟跨度。旧数据（无 <c>LastRunStartedAt</c>）回退显示最后更新时间戳。
/// </summary>
public sealed partial class SubSessionDisplayItem : ObservableObject
{
    private readonly ChatSessionMeta _meta;
    private bool _wasLongRunning; //上次 tick 的长跑档，跨阈值时补一次状态点通知

    /// <param name="meta">子会话元数据</param>
    public SubSessionDisplayItem(ChatSessionMeta meta)
    {
        _meta = meta;
        _wasLongRunning = IsLongRunning; //本来就已超阈值的条目不必在首次 tick 多推一次状态点
        Open = new RelayCommand(() => SubSessionWindowOpener.Open(_meta.SessionId));
        CopyId = new RelayCommand(() => App.Clipboard.CopyToClipboard(_meta.SessionId, true, true));
    }

    /// <summary>任务摘要（子会话标题）</summary>
    public string Title => _meta.Title;

    /// <summary>被点名的子智能体名；匿名时为空</summary>
    public string AgentName => _meta.SubAgentName;

    /// <summary>有没有点名（匿名的那些不显示名字行）</summary>
    public bool HasAgentName => _meta.SubAgentName.Length > 0;

    /// <summary>
    /// 是否仍在跑（含卡在审批上）。<b>兼看后台标记</b>：报告还没交回就算没完，
    /// 哪怕那一瞬间执行者正好闲着（两次服务调用之间）
    /// </summary>
    public bool IsRunning => IsRunningMeta(_meta);

    /// <summary>
    /// 已经跑完、报告还没交回（父会话忙着，那封回信还排在队里）。
    ///
    /// <para>
    /// <b>这一档不能按「在跑」显示秒表</b>：那一轮早就结束了，秒表却一直往上跳，
    /// 看起来就是「停在那儿不动，状态还是在跑」。它不是失败，只是还没送到，所以照实写这三个字。
    /// </para>
    /// </summary>
    public bool IsAwaitingHandoff =>
        !SessionManager.Instance.Running.IsBusy(_meta.SessionId) && _meta.BackgroundReportPending;

    /// <summary>
    /// 跑得太久了。<c>SubAgentTool.Timeout</c>（24 小时）刻意没动，靠这一档把它顶到用户眼前。
    /// 判据用<b>本轮起点</b>而不是创建时刻：续跑多次的会话创建很早，用创建时刻会把
    /// 「本轮刚开」的续跑误标成跑了很久（见 ADR 0025 的同一背景）
    /// </summary>
    public bool IsLongRunning => IsRunning && !IsAwaitingHandoff
                                 && DateTimeOffset.Now - RunStart > BackgroundSubAgentDispatcher.LongRunNotice;

    /// <summary>
    /// 卡在审批上等人点选。<b>与「在跑」分开一档</b>：它是唯一需要用户动手的状态，
    /// 而且有时限（<c>SubAgentTool.NestedApprovalTimeout</c> 到期按拒绝收口，那次委派基本白跑）。
    /// 共用一个绿点的话，用户没有任何理由点进去看
    /// </summary>
    public bool IsAwaitingApproval =>
        SessionManager.Instance.Running.StateOf(_meta.SessionId) == ESessionRunState.AwaitingApproval;

    /// <summary>
    /// 状态点配色键（status-dot 样式按 Tag 选色）。
    /// 优先级即紧迫度：要你动手 &gt; 跑太久 &gt; 在跑 &gt; 空
    /// </summary>
    public string StatusKey => IsAwaitingApproval ? "Warning"
        : IsLongRunning ? "Progress"
        : IsRunning ? "Ready"
        : "Idle";

    /// <summary>打开这次委派的子会话</summary>
    public RelayCommand Open { get; }

    /// <summary>
    /// 复制这次委派的编号。
    ///
    /// 存在的理由：`ContinueSubAgent` 认的是编号，而用户想点名让主代理续跑某一次委派时，
    /// 编号在界面上本来只出现在工具卡的结果里——那张卡跑几十轮就滚没了。
    /// </summary>
    public RelayCommand CopyId { get; }

    /// <summary>本轮起点：新字段优先，旧数据回退创建时刻</summary>
    private DateTimeOffset RunStart => _meta.LastRunStartedAt ?? _meta.CreatedAt;

    /// <summary>
    /// 时间列文本：在跑 = 「本次」秒表；跑完且有本轮起点 = 「末轮」耗时；
    /// 旧数据（没有本轮起点） = 最后更新时间戳，不硬算墙钟跨度去骗人
    /// </summary>
    public string RunTimeText
    {
        get
        {
            // 跑完了、报告还没交回：这里不该再走秒表（那一轮已经结束），照实说它在等什么
            if (IsAwaitingHandoff) return "待交回";
            if (IsRunning) return $"本次 {FormatDuration(DateTimeOffset.Now - RunStart)}";
            if (_meta.LastRunStartedAt is { } started)
            {
                return $"末轮 {FormatDuration(_meta.UpdatedAt - started)}";
            }
            return _meta.UpdatedAt.ToLocalTime().ToString("MM/dd HH:mm");
        }
    }

    /// <summary>时间列悬停提示：完整起止时刻。原「最后更新时间」挪到这里，信息不丢</summary>
    public string RunTimeTip
    {
        get
        {
            string start = RunStart.ToLocalTime().ToString("MM/dd HH:mm:ss");
            if (IsAwaitingHandoff) return $"开始 {start} · 已跑完，报告还没交给派活者";
            return IsRunning
                ? $"开始 {start} · 进行中"
                : $"开始 {start} · 结束 {_meta.UpdatedAt.ToLocalTime():MM/dd HH:mm:ss}";
        }
    }

    /// <summary>
    /// 秒表 tick 用：只刷随时间变的文本。
    /// <see cref="RunTimeTip"/> 运行中恒为「开始 xx · 进行中」，不随时间变，不必每秒推绑定；
    /// <see cref="IsLongRunning"/> 却依赖 Now，到 30 分钟会从绿点转 Progress，
    /// 但 Rebuild 不会自己发生，所以这里在跨阈值那一秒补一次状态点通知。
    /// 待交回条目的文本恒为「待交回」，不随时间变，整条跳过。
    /// </summary>
    public void RefreshRunTime()
    {
        if (IsAwaitingHandoff) return;
        OnPropertyChanged(nameof(RunTimeText));
        bool longRunning = IsLongRunning;
        if (longRunning != _wasLongRunning)
        {
            _wasLongRunning = longRunning;
            OnPropertyChanged(nameof(StatusKey));
        }
    }

    /// <summary>判断一次委派是否仍在跑。挂在条目上供列表排序共用，避免两份实现漂移</summary>
    public static bool IsRunningMeta(ChatSessionMeta meta) =>
        SessionManager.Instance.Running.IsBusy(meta.SessionId) || meta.BackgroundReportPending;

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }
}
