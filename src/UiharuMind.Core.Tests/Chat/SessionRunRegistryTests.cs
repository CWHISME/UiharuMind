using UiharuMind.Core.AI.Chat;

namespace UiharuMind.Core.Tests.Chat;

/// <summary>
/// 运行态登记处。要点全在计数上：同一会话可能有多个消费方先后发起轮次
/// （界面那一轮与定时任务的无头那一轮在执行者的闸门上排队），
/// 先结束的那一个不能把状态抹成空闲——否则指示器提前熄灭、删除提前解禁。
/// </summary>
public class SessionRunRegistryTests
{
    [Fact]
    public void Idle_WhenNothingRegistered()
    {
        SessionRunRegistry registry = new();

        Assert.Equal(ESessionRunState.Idle, registry.StateOf("a"));
        Assert.False(registry.IsBusy("a"));
    }

    [Fact]
    public void Running_WhileScopeAlive()
    {
        SessionRunRegistry registry = new();

        using (registry.BeginRun("a"))
        {
            Assert.Equal(ESessionRunState.Running, registry.StateOf("a"));
            Assert.True(registry.IsBusy("a"));
        }

        Assert.Equal(ESessionRunState.Idle, registry.StateOf("a"));
    }

    [Fact]
    public void StaysRunning_UntilLastConsumerLeaves()
    {
        SessionRunRegistry registry = new();
        IDisposable ui = registry.BeginRun("a");
        IDisposable headless = registry.BeginRun("a");

        ui.Dispose();
        Assert.Equal(ESessionRunState.Running, registry.StateOf("a"));

        headless.Dispose();
        Assert.Equal(ESessionRunState.Idle, registry.StateOf("a"));
    }

    [Fact]
    public void DoubleDispose_DoesNotUndercount()
    {
        SessionRunRegistry registry = new();
        IDisposable first = registry.BeginRun("a");
        using IDisposable second = registry.BeginRun("a");

        first.Dispose();
        first.Dispose();

        Assert.Equal(ESessionRunState.Running, registry.StateOf("a"));
    }

    [Fact]
    public void AwaitingApproval_OutranksRunning()
    {
        SessionRunRegistry registry = new();

        using IDisposable run = registry.BeginRun("a");
        using (registry.BeginApprovalWait("a"))
        {
            Assert.Equal(ESessionRunState.AwaitingApproval, registry.StateOf("a"));
        }

        //审批回应完了,那一轮还在跑
        Assert.Equal(ESessionRunState.Running, registry.StateOf("a"));
    }

    [Fact]
    public void SessionsDoNotLeakIntoEachOther()
    {
        SessionRunRegistry registry = new();

        using IDisposable run = registry.BeginRun("a");

        Assert.Equal(ESessionRunState.Idle, registry.StateOf("b"));
    }

    [Fact]
    public void EmptyId_IsAlwaysIdle()
    {
        SessionRunRegistry registry = new();

        //首轮发送前的新会话还没有标识,登记要是空操作而不是把 "" 记成在跑
        using IDisposable scope = registry.BeginRun(null);

        Assert.Equal(ESessionRunState.Idle, registry.StateOf(null));
        Assert.False(registry.IsBusy(string.Empty));
    }

    [Fact]
    public void StateChanged_FiresOnBothEdges()
    {
        SessionRunRegistry registry = new();
        List<string> notified = new();
        registry.StateChanged += notified.Add;

        registry.BeginRun("a").Dispose();

        Assert.Equal(["a", "a"], notified);
    }

    /// <summary>
    /// 一个订阅方抛异常不该挡住后面的：多播委托一次 <c>Invoke</c> 里，头一个抛出，余下就再也收不到，
    /// 而这条广播是界面追上真实状态的唯一信号；更糟的是它会顺着 <c>Dispose</c> 抛进那一轮的收尾
    /// </summary>
    [Fact]
    public void StateChanged_OneThrowingListenerDoesNotStarveTheRest()
    {
        SessionRunRegistry registry = new();
        List<string> notified = new();
        registry.StateChanged += _ => throw new InvalidOperationException("boom");
        registry.StateChanged += notified.Add;

        registry.BeginRun("a").Dispose(); //抛不出去才算通过

        Assert.Equal(["a", "a"], notified);
    }

    /// <summary>
    /// 收场事件在计数归零那一刻发一次，带着最后放开那一轮的归属（ADR 0115）：
    /// 唤醒循环靠它认「我自己那一轮跑完了」，不再靠「广播早于我的尾巴」去猜
    /// </summary>
    [Fact]
    public void TurnSettled_FiresOnceWithTheOwnerThatReleasedLast()
    {
        SessionRunRegistry registry = new();
        List<ETurnOwner> settled = [];
        registry.TurnSettled += (_, owner) => settled.Add(owner);

        IDisposable user = registry.BeginRun("a");
        IDisposable goal = registry.BeginRun("a", ETurnOwner.GoalMode);

        user.Dispose();
        Assert.Empty(settled); //另一轮还在跑：没到收场

        goal.Dispose();
        Assert.Equal([ETurnOwner.GoalMode], settled);
    }

    /// <summary>
    /// 审批放开不算收场：那一轮还在跑。算进去的话唤醒轮会在自己跑到一半时被叫醒重排
    /// </summary>
    [Fact]
    public void TurnSettled_IgnoresARelasedApprovalWait()
    {
        SessionRunRegistry registry = new();
        List<ETurnOwner> settled = [];
        registry.TurnSettled += (_, owner) => settled.Add(owner);

        using (registry.BeginRun("a", ETurnOwner.GoalMode))
        {
            registry.BeginApprovalWait("a").Dispose();
        }

        Assert.Equal([ETurnOwner.GoalMode], settled); //只有收场那一次
    }

    /// <summary>空标识不开跑也没得收场：别把「新建会话还没有标识」当成收场发出去</summary>
    [Fact]
    public void TurnSettled_NotRaisedForEmptySessionId()
    {
        SessionRunRegistry registry = new();
        List<string> settled = [];
        registry.TurnSettled += (id, _) => settled.Add(id);

        registry.BeginRun(null).Dispose();
        registry.BeginRun(string.Empty).Dispose();

        Assert.Empty(settled);
    }

    /// <summary>
    /// 等下一次收场：收场一到就返回 true，不必等满兜底时间。送信层靠它取代「按固定节拍问忙闲」，
    /// 否则收信人那一轮跑完了，报告还要干等到下一个节拍才出现
    /// </summary>
    [Fact]
    public async Task WaitForSettle_ReturnsAsSoonAsTheTurnEnds()
    {
        SessionRunRegistry registry = new();
        IDisposable run = registry.BeginRun("a");

        Task<bool> waiting = registry.WaitForSettleAsync("a", TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);

        run.Dispose();

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// 没人收场时按兜底时间返回 false，而不是永远挂着；别的会话收场也不算数。
    /// 只等「下一次」事件、不读当前状态：此刻本来就空闲时也老实等满，免得调用方热循环
    /// </summary>
    [Fact]
    public async Task WaitForSettle_TimesOut_OnAnotherSessionOrWhenNothingHappens()
    {
        SessionRunRegistry registry = new();
        using IDisposable other = registry.BeginRun("b");

        Assert.False(await registry.WaitForSettleAsync("a", TimeSpan.FromMilliseconds(80),
            TestContext.Current.CancellationToken));

        other.Dispose(); //此刻 a 早已空闲：仍然只等下一次事件
        Assert.False(await registry.WaitForSettleAsync("a", TimeSpan.FromMilliseconds(80),
            TestContext.Current.CancellationToken));
    }
}
