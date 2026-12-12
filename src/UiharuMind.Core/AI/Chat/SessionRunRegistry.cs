/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Chat;

/// <summary>
/// 这一轮是谁发起的（ADR 0115）。开跑时随 <see cref="SessionRunRegistry.BeginRun"/> 登记，
/// 会话转空闲时由 <c>TurnSettled</c> 带出去：唤醒循环据此认「我自己那一轮跑完了」，
/// 不必再靠「收场广播早于我的尾巴」这种时序约定去猜
/// </summary>
public enum ETurnOwner
{
    /// <summary>用户说的话（界面上那一条）</summary>
    User,

    /// <summary>目标模式排在到点时刻上的唤醒轮</summary>
    GoalMode,

    /// <summary>别处送来的活：子代理自己那一轮、后台任务的收尾轮</summary>
    Delivery,

    /// <summary>群调度器排的一波（含化身替用户说的）</summary>
    Group,
}

/// <summary>会话运行态</summary>
public enum ESessionRunState
{
    /// <summary>没有轮次在跑</summary>
    Idle,

    /// <summary>有轮次在跑</summary>
    Running,

    /// <summary>有轮次卡在工具审批上等人回应</summary>
    AwaitingApproval,
}

/// <summary>
/// 会话运行态登记处：谁在跑、谁在等审批。
///
/// 记在这一层而不是会话本体或执行者上，因为取用方只有会话标识：界面列表拿到的是
/// <see cref="ChatSessionMeta"/> 投影，本体可能还没加载、也可能已被 <c>Release</c> 放掉，
/// 执行者更会被 <c>DisposeRunnerAsync</c> 抛掉后惰性重建，状态挂在它们身上都会随之消失。
///
/// <b>用引用计数而不是布尔</b>：同一个会话可能有多个消费方先后发起轮次——界面那一轮与
/// 定时任务的无头那一轮就会在执行者的闸门上排队。布尔会被先结束的那个抹掉，
/// 于是指示器提前熄灭、「跑时禁用删除」提前解禁，而另一轮还在写这个会话的文件。
/// </summary>
public sealed class SessionRunRegistry
{
    private readonly object _locker = new();
    private readonly Dictionary<string, int> _runs = new(); //会话 → 在跑的轮次数
    private readonly Dictionary<string, int> _approvals = new(); //会话 → 卡在审批上的轮次数

    /// <summary>
    /// 某个会话的运行态变了。可能来自后台线程（无头执行不在 UI 线程上）。
    ///
    /// <para>
    /// <b>回调在改状态的那个线程上同步跑</b>——而这多半是某一轮的收尾（<see cref="BeginRun"/>
    /// 作用域的 <c>Dispose</c>、审批的收放），用户那一轮甚至可能落在 UI 线程的续体上。
    /// 所以订阅方在这里只许做两件事：判归属，然后 <c>Post</c> 出去。读盘、扫历史、等锁
    /// 都别做，那等于把它们压进那一轮的 finally，点一下停止、跑完一轮都可能先卡一下。
    /// </para>
    /// <para>
    /// 顺序是「改状态的先后次序」，且<b>同步</b>。这条广播本身<b>不带</b>「哪一轮收场了」，
    /// 所以别拿它判「我那一轮跑完没有」——那是 <see cref="TurnSettled"/> 的事（ADR 0115）。
    /// 从前目标模式靠「本广播早于自己那一轮清 IsRunning」去猜，那是一次不可测的时序约定，
    /// 现在不依赖了；真有人想把它改成排队延迟发送，界面这一侧仍然可用。
    /// </para>
    /// </summary>
    public event Action<string>? StateChanged;

    /// <summary>
    /// 一轮<b>收场</b>了：这个会话从「有轮在跑」回到空闲，带最后放开的那一轮的归属。
    ///
    /// <para>
    /// 与 <see cref="StateChanged"/> 的分工：那一个说的是「有什么变了」（审批挂起/放开、
    /// 多轮并存时加减一次都算），界面靠它刷在跑状态；这一个只在<b>真正收场那一刻</b>发一次，
    /// 且答案是确定的——唤醒循环不必再靠「我这轮还没收尾」去猜该由谁排下一次唤醒（ADR 0115）。
    /// </para>
    /// <para>
    /// 只认「在跑」那条计数归零：审批作用域放开不算收场（那一轮还在跑）。
    /// 与 <see cref="StateChanged"/> 同在改状态的那个线程上同步发，订阅方仍只许判归属 + Post。
    /// </para>
    /// </summary>
    public event Action<string, ETurnOwner>? TurnSettled;

    /// <summary>
    /// 不改变任何登记状态，只广播一次状态变化。
    /// 压缩这类<b>具名忙碌态</b>不进登记处（它不是轮次，见 <c>TurnDriver.WriteHandoffAsync</c>），
    /// 但会话列表等取用方要跟着它刷新——借这条通道发出通知
    /// </summary>
    /// <param name="sessionId">会话标识；为空是空操作</param>
    public void NotifyStateChanged(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        RaiseStateChanged(sessionId);
    }

    /// <summary>
    /// 逐个回调、各自 <c>try</c>。多播委托一次 <c>Invoke</c> 里，头一个订阅方抛异常，
    /// 后面的人就再也收不到——而这条广播是界面追上真实状态的唯一信号，丢一条就有一处停在旧值上；
    /// 更糟的是它会顺着 <c>Dispose</c> 抛进那一轮的收尾，把取消与结算搅乱。
    /// </summary>
    private void RaiseStateChanged(string sessionId)
    {
        if (StateChanged?.GetInvocationList() is not { } handlers) return;
        foreach (Delegate handler in handlers)
        {
            try
            {
                ((Action<string>)handler)(sessionId);
            }
            catch (Exception e)
            {
                Log.Error($"Run state listener failed: session={sessionId}: {e}");
            }
        }
    }

    /// <summary>
    /// 取会话的运行态
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>运行态；标识为空视为空闲</returns>
    public ESessionRunState StateOf(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return ESessionRunState.Idle;
        lock (_locker)
        {
            if (_approvals.ContainsKey(sessionId)) return ESessionRunState.AwaitingApproval;
            return _runs.ContainsKey(sessionId) ? ESessionRunState.Running : ESessionRunState.Idle;
        }
    }

    /// <summary>
    /// 会话是否有轮次未结束（含卡在审批上的）。删除、清空历史这类会动文件的操作据此拦下
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>是否忙</returns>
    public bool IsBusy(string? sessionId) => StateOf(sessionId) != ESessionRunState.Idle;

    /// <summary>
    /// 当前所有非空闲会话的快照。导航栏的角标要按「哪一页有会话在忙」聚合，
    /// 而分页归属只有取用方（按会话档位）分得清，所以这里只给原始清单
    /// </summary>
    /// <returns>会话标识与其状态</returns>
    public List<KeyValuePair<string, ESessionRunState>> ActiveSessions()
    {
        lock (_locker)
        {
            List<KeyValuePair<string, ESessionRunState>> active = new(_runs.Count + _approvals.Count);
            foreach (string sessionId in _runs.Keys)
            {
                active.Add(new(sessionId, _approvals.ContainsKey(sessionId)
                    ? ESessionRunState.AwaitingApproval
                    : ESessionRunState.Running));
            }

            // 理论上审批一定嵌在某一轮里面,但别让这个假设决定清单的完整性
            foreach (string sessionId in _approvals.Keys)
            {
                if (!_runs.ContainsKey(sessionId))
                    active.Add(new(sessionId, ESessionRunState.AwaitingApproval));
            }

            return active;
        }
    }

    /// <summary>
    /// 标记一轮开始，<see cref="IDisposable.Dispose"/> 时标记结束。
    /// 必须放在 <c>using</c> 或 try/finally 里——漏一次这个会话就永久停在「在跑」上
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>结束标记用的作用域</returns>
    public IDisposable BeginRun(string? sessionId, ETurnOwner owner = ETurnOwner.User) =>
        new Scope(this, sessionId, _runs, owner);

    /// <summary>
    /// 只有这个会话此刻<b>完全空闲</b>时才标记一轮开始；已经有轮次（或卡在审批上）就返回 null。
    ///
    /// 「查一下忙不忙，不忙就开跑」写成两步是有竞态的：查与开之间用户正好发了一条，
    /// 两轮就并行起来了。<b>唤醒轮</b>必须走这一条——它是给用户让路的那一方，
    /// 而它与用户那一轮共用会话本体、执行者与转录器。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>抢到了返回结束标记用的作用域；已经有轮次在跑返回 null</returns>
    public IDisposable? TryBeginRun(string? sessionId, ETurnOwner owner = ETurnOwner.User)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        lock (_locker)
        {
            if (_runs.ContainsKey(sessionId) || _approvals.ContainsKey(sessionId)) return null;
            //在同一把锁里占住,查与占之间没有窗口
            _runs[sessionId] = 1;
        }

        RaiseStateChanged(sessionId);
        return new Scope(this, sessionId, _runs, owner, alreadyCounted: true);
    }

    /// <summary>
    /// 标记一轮开始等待工具审批，<see cref="IDisposable.Dispose"/> 时结束等待。
    /// 嵌在 <see cref="BeginRun"/> 的作用域内部使用
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>结束等待用的作用域</returns>
    public IDisposable BeginApprovalWait(string? sessionId) => new Scope(this, sessionId, _approvals);

    private void Increase(string sessionId, Dictionary<string, int> counters)
    {
        lock (_locker)
        {
            counters[sessionId] = counters.GetValueOrDefault(sessionId) + 1;
        }

        RaiseStateChanged(sessionId);
    }

    private void Decrease(string sessionId, Dictionary<string, int> counters, ETurnOwner owner)
    {
        bool settled;
        lock (_locker)
        {
            int count = counters.GetValueOrDefault(sessionId) - 1;
            if (count > 0) counters[sessionId] = count;
            else counters.Remove(sessionId);
            // 只有「在跑」那条计数归零才算收场：审批放开时那一轮还在跑
            settled = count <= 0 && ReferenceEquals(counters, _runs);
        }

        RaiseStateChanged(sessionId);
        if (settled) RaiseTurnSettled(sessionId, owner);
    }

    /// <summary>逐个回调、各自 try，理由同 <see cref="RaiseStateChanged"/></summary>
    private void RaiseTurnSettled(string sessionId, ETurnOwner owner)
    {
        if (TurnSettled?.GetInvocationList() is not { } handlers) return;
        foreach (Delegate handler in handlers)
        {
            try
            {
                ((Action<string, ETurnOwner>)handler)(sessionId, owner);
            }
            catch (Exception e)
            {
                Log.Error($"Turn settled listener failed: session={sessionId}: {e}");
            }
        }
    }

    /// <summary>
    /// 等到这个会话<b>下一次收场</b>，最多等 <paramref name="maxWait"/>。
    ///
    /// <para>
    /// 给「等他那一轮跑完再动手」的取用方（送信要等收信人那一轮结束才写历史）：从前按固定间隔
    /// 反复问 <see cref="IsBusy"/>，快则白等一个间隔，慢则用户看得见地迟一拍。收场事件是权威信号，
    /// 有它就别猜。
    /// </para>
    /// <para>
    /// <b>只等下一次事件，不读当前状态</b>：若此刻已经空闲，这里会老实等到超时。读出「已空闲就立刻返回」
    /// 会让「状态还是 Pending 但此刻没在跑」的调用方变成热循环（每次立刻返回、马上重试），
    /// 而多等一个间隔的代价只是迟一拍——两者不对称。
    /// </para>
    /// </summary>
    /// <param name="sessionId">会话标识；为空视为等到（没有会话就没有要等的事）</param>
    /// <param name="maxWait">最多等多久（兜底：事件漏掉也不至于永远等下去）</param>
    /// <param name="cancellationToken">放弃等待</param>
    /// <returns>等到收场为 true；超时为 false</returns>
    public async Task<bool> WaitForSettleAsync(string? sessionId, TimeSpan maxWait,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sessionId)) return true;
        if (maxWait <= TimeSpan.Zero) return false;

        TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnSettled(string id, ETurnOwner _)
        {
            if (id == sessionId) settled.TrySetResult();
        }

        TurnSettled += OnSettled;
        try
        {
            Task timeout = Task.Delay(maxWait, cancellationToken);
            Task first = await Task.WhenAny(settled.Task, timeout).ConfigureAwait(false);
            if (first != settled.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            return true;
        }
        finally
        {
            TurnSettled -= OnSettled;
        }
    }

    /// <summary>计数作用域。重复 Dispose 只减一次(using 嵌 return 时容易发生)</summary>
    private sealed class Scope : IDisposable
    {
        private readonly SessionRunRegistry _owner;
        private readonly string? _sessionId;
        private readonly Dictionary<string, int> _counters;
        private bool _released;

        /// <summary>这一轮是谁发起的（ADR 0115）：收场时带出去，唤醒循环靠它认自己那一轮</summary>
        public ETurnOwner Owner { get; }

        /// <param name="owner">登记处</param>
        /// <param name="sessionId">会话标识</param>
        /// <param name="counters">计数表</param>
        /// <param name="alreadyCounted">
        /// 调用方已经在自己那把锁里加过一次了（<see cref="TryBeginRun"/>），这里只负责减回去
        /// </param>
        public Scope(SessionRunRegistry owner, string? sessionId, Dictionary<string, int> counters,
            ETurnOwner ownerKind = ETurnOwner.User, bool alreadyCounted = false)
        {
            _owner = owner;
            _sessionId = sessionId;
            _counters = counters;
            Owner = ownerKind;
            if (!alreadyCounted && !string.IsNullOrEmpty(sessionId)) owner.Increase(sessionId, counters);
        }

        public void Dispose()
        {
            if (_released || string.IsNullOrEmpty(_sessionId)) return;
            _released = true;
            _owner.Decrease(_sessionId, _counters, Owner);
        }
    }
}
