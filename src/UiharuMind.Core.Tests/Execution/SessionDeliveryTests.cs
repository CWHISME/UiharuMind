using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Delivery;
using UiharuMind.Core.AI.Execution.Tools.BackgroundTasks;

namespace UiharuMind.Core.Tests.Agent;

/// <summary>
/// 送信（ADR 0062）：收信人醒着就插进那一轮，被取走了就不再追加、也不再叫醒；
/// 那一轮没取走就收了，撤回来落进历史再叫醒；闲着直接落再叫醒
/// </summary>
public class SessionDeliveryTests
{
    private readonly FakeHost _host = new();
    private readonly SessionDelivery _delivery;

    public SessionDeliveryTests()
    {
        _delivery = new SessionDelivery(_host);
    }

    [Fact]
    public async Task WhileTurnRunning_InjectsIntoIt_AndDoesNotWakeAgain()
    {
        _host.Busy = true;
        _host.Runner.OnInjected = message =>
        {
            // 下一次模型调用取走它、随那一轮落盘，然后这一轮收了
            _host.Session.History.Add(message);
            _host.Busy = false;
            return true;
        };

        EDeliveryOutcome outcome = await DeliverAsync(new TestLetter(_host.Session));

        Assert.Equal(EDeliveryOutcome.Consumed, outcome);
        Assert.Single(_host.Session.History);
        Assert.Empty(_host.Wakes);
    }

    /// <summary>
    /// 取走了不等于送到：它随那次调用结束才落盘，中间进程没了就丢。进了历史才算，
    /// 但那一轮还长着呢，也不陪它跑完
    /// </summary>
    [Fact]
    public async Task ConsumedMidTurn_CountsOnlyOnceInHistory_NotWhenTheTurnEnds()
    {
        _host.Busy = true;
        ChatMessage? taken = null;
        _host.Runner.OnInjected = message =>
        {
            taken = message;
            return true;
        };

        Task<EDeliveryOutcome> delivering = DeliverAsync(new TestLetter(_host.Session));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(delivering.IsCompleted);

        _host.Session.History.Add(taken!); //那次调用结束，随之落盘
        Assert.Equal(EDeliveryOutcome.Consumed, await delivering);
        Assert.True(_host.Busy);
        Assert.Empty(_host.Wakes);
    }

    /// <summary>刚取走就被停、那次调用没发出去：它不会落盘，那就自己落、再叫醒</summary>
    [Fact]
    public async Task ConsumedButNeverPersisted_WritesItselfOnceTheTurnEnds()
    {
        _host.Busy = true;
        _host.Runner.OnInjected = _ =>
        {
            _host.Busy = false;
            return true;
        };

        EDeliveryOutcome outcome = await DeliverAsync(new TestLetter(_host.Session));

        Assert.Equal(EDeliveryOutcome.Written, outcome);
        Assert.Single(_host.Session.History);
        Assert.Single(_host.Wakes);
    }

    /// <summary>
    /// 收信人忙时不是按节拍干等：那一轮一收场就立刻再看一眼。
    /// 兜底间隔拉到 60 秒——只有「等的是收场信号」才会在毫秒级完成；按固定节拍摸的话这里会挂住
    /// </summary>
    [Fact]
    public async Task WhenTheTurnSettles_RetriesImmediately_InsteadOfWaitingOutTheInterval()
    {
        _host.RetryInterval = TimeSpan.FromSeconds(60);
        _host.Busy = true;
        _host.Runner.OnInjected = _ => false; //插进那一轮、留在队列：这一轮不再调模型，没人取走

        Task<EDeliveryOutcome> delivering = DeliverAsync(new TestLetter(_host.Session));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(delivering.IsCompleted);

        // 这一轮收场：插进去的那封没被取走 → 撤回来自己落盘并叫醒
        _host.Busy = false;
        _host.RaiseSettle();

        EDeliveryOutcome outcome = await delivering.WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        Assert.Equal(EDeliveryOutcome.Written, outcome);
        Assert.Single(_host.Runner.Withdrawn);
        Assert.Single(_host.Session.History);
    }

    /// <summary>执行者已经换掉、队列跟着没了：撤不动也不能当成送到了</summary>
    [Fact]
    public async Task WithdrawImpossible_WritesInstead()
    {
        _host.Busy = true;
        _host.Runner.CannotWithdraw = true;
        _host.Runner.OnInjected = _ =>
        {
            _host.Busy = false;
            return false;
        };

        EDeliveryOutcome outcome = await DeliverAsync(new TestLetter(_host.Session));

        Assert.Equal(EDeliveryOutcome.Written, outcome);
        Assert.Single(_host.Session.History);
    }

    [Fact]
    public async Task InjectedButTurnEndedUnconsumed_WithdrawsThenWritesAndWakes()
    {
        _host.Busy = true;
        _host.Runner.OnInjected = _ =>
        {
            _host.Busy = false; //这一轮没再调模型就收了，它还在队列里
            return false;
        };

        EDeliveryOutcome outcome = await DeliverAsync(new TestLetter(_host.Session));

        Assert.Equal(EDeliveryOutcome.Written, outcome);
        Assert.Single(_host.Runner.Withdrawn);
        Assert.Single(_host.Session.History);
        Assert.Single(_host.Wakes);
    }

    [Fact]
    public async Task WhenIdle_WritesAndWakes_WithoutInjecting()
    {
        EDeliveryOutcome outcome = await DeliverAsync(new TestLetter(_host.Session));

        Assert.Equal(EDeliveryOutcome.Written, outcome);
        Assert.Empty(_host.Runner.Injected);
        Assert.Single(_host.Session.History);
        Assert.Single(_host.Wakes);
    }

    /// <summary>没有可插的（如回信正文还没有）：不插，等收信人闲下来照常落</summary>
    [Fact]
    public async Task NothingToInsert_WaitsForIdleThenWrites()
    {
        _host.Busy = true;
        TestLetter letter = new(_host.Session) { Insertable = false };
        Task<EDeliveryOutcome> delivering = DeliverAsync(letter);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _host.Busy = false;

        Assert.Equal(EDeliveryOutcome.Written, await delivering);
        Assert.Empty(_host.Runner.Injected);
    }

    /// <summary>退出收尾与正常送达可能都走到：同一个后台任务只留一条</summary>
    [Fact]
    public async Task BackgroundTaskResult_IsWrittenOnceByTaskId()
    {
        BackgroundTaskOutcome outcome = await BackgroundTaskTests.RunAsync("echo done", TimeSpan.FromSeconds(10));
        SessionReportSink sink = new(_delivery);
        _host.Session.SessionId = outcome.Task.OwnerSessionId;

        await sink.DeliverAsync(outcome).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        sink.DeliverOnShutdown(outcome);

        ChatMessage report = Assert.Single(_host.Session.History);
        Assert.Equal(outcome.Task.Id, ChatMessageAnnotations.ReadBackgroundTaskReportId(report));
    }

    /// <summary>送达层去重：同键同正文的一封交回两次，历史只留一封——挡「子代理报告回两封」那条路</summary>
    [Fact]
    public async Task SameKeySameText_DeliveredTwice_StaysSingle()
    {
        TestLetter letter = new(_host.Session) { Dedupe = "sub|request" };

        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(letter));
        Assert.Equal(EDeliveryOutcome.Unchanged, await DeliverAsync(letter));
        Assert.Single(_host.Session.History);
        Assert.Single(_host.Wakes); //第二封不写也不叫醒
    }

    /// <summary>没有去重键的信照旧可以重复落：查重只在信声明了 DedupeKey 时生效</summary>
    [Fact]
    public async Task WithoutDedupeKey_DeliveredTwice_KeepsBoth()
    {
        TestLetter letter = new(_host.Session);

        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(letter));
        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(letter));
        Assert.Equal(2, _host.Session.History.Count);
    }

    /// <summary>历史里一封老格式（没记来信标注，键只有会话标识），新交回带来信标识：
    /// 按会话认、同正文就去重——否则老数据上补送的报告会「回两封」</summary>
    [Fact]
    public async Task LegacyHistoryWithoutReplyTo_StillDeduplicates()
    {
        TestLetter legacy = new(_host.Session) { Dedupe = "sub" };
        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(legacy));

        TestLetter newOne = new(_host.Session) { Dedupe = "sub|123" };
        Assert.Equal(EDeliveryOutcome.Unchanged, await DeliverAsync(newOne));
        Assert.Single(_host.Session.History);
    }

    /// <summary>同一个人回两次不同来信（键带不同来信标识）：不该被当成重复吞掉</summary>
    [Fact]
    public async Task DifferentReplyTo_IsNotDeduplicated()
    {
        TestLetter first = new(_host.Session) { Dedupe = "sub|111" };
        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(first));

        TestLetter second = new(_host.Session) { Dedupe = "sub|222" };
        Assert.Equal(EDeliveryOutcome.Written, await DeliverAsync(second));
        Assert.Equal(2, _host.Session.History.Count);
    }

    private Task<EDeliveryOutcome> DeliverAsync(SessionLetter letter) =>
        _delivery.DeliverAsync(letter).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private sealed class TestLetter(ChatSession session) : SessionLetter
    {
        private const string TestKey = "test-letter-key";
        private readonly ChatMessage _message = new(ChatRole.User, "信");

        public bool Insertable { get; init; } = true;

        public string? Dedupe { get; init; }

        public override string SessionId => session.SessionId;

        public override string Cause => "test";

        public override ChatMessage? Compose(ChatSession target)
        {
            if (!Insertable) return null;
            // 键要落在消息上、从消息读（像真实信读标记那样）：不同实例同键不同正文才能测准
            if (Dedupe != null && _message.AdditionalProperties?.ContainsKey(TestKey) != true)
            {
                _message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                _message.AdditionalProperties[TestKey] = Dedupe;
            }

            return _message;
        }

        public override ELetterWrite Write(ChatSession target)
        {
            target.History.Add(_message);
            return ELetterWrite.Written;
        }

        public override string? DedupeKey => Dedupe;

        public override string? KeyOf(ChatMessage message) =>
            message.AdditionalProperties?.TryGetValue(TestKey, out object? raw) == true ? raw?.ToString() : null;
    }

    private sealed class FakeHost : ISessionDeliveryHost
    {
        public ChatSession Session { get; } = new() { IsTransient = true };

        public FakeRunner Runner { get; } = new();

        public volatile bool Busy;

        public List<string> Wakes { get; } = [];

        // 兜底间隔默认取小，测试不用等；要证明「等的是信号不是节拍」的那条会把它拉长
        public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMilliseconds(10);

        public TimeSpan BusyRetryInterval => RetryInterval;

        // 送信层的兜底等法：默认真等到超时（与真实宿主在没人收场时一样）；
        // 测试可 RaiseSettle() 立刻放它过去，用来验「收场信号一到就重试」
        public TaskCompletionSource Settle { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> WaitForSettleAsync(string sessionId, TimeSpan maxWait)
        {
            Task first = await Task.WhenAny(Settle.Task, Task.Delay(maxWait));
            return first == Settle.Task;
        }

        /// <summary>模拟「收信人这一轮收场了」</summary>
        public void RaiseSettle()
        {
            TaskCompletionSource previous = Settle;
            Settle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }

        public ChatSession? Load(string sessionId) => Session;

        public bool IsBusy(string sessionId) => Busy;

        public ICharacterRunner RunnerOf(ChatSession session) => Runner;

        public Task WakeAsync(string sessionId, string cause)
        {
            Wakes.Add(cause);
            return Task.CompletedTask;
        }
    }

    /// <summary>注入队列的替身：插进来的交给 <see cref="OnInjected"/> 决定当场取走（true）还是留在队列里</summary>
    private sealed class FakeRunner : ICharacterRunner
    {
        private readonly List<ChatMessage> _queue = [];

        public Func<ChatMessage, bool> OnInjected { get; set; } = _ => false;

        public bool CannotWithdraw { get; set; }

        public List<ChatMessage> Injected { get; } = [];

        public List<ChatMessage> Withdrawn { get; } = [];

        public IReadOnlyList<ChatMessage> PendingInjections => _queue.ToList();

        public bool HasSession => true;

        public ETurnBusy Busy => ETurnBusy.None;

        public Action? BusyChanged { get; set; }

        public ChatOptions? ChatOptions => null;

        public Task<bool> TryInjectAsync(IEnumerable<ChatMessage> messages)
        {
            foreach (ChatMessage message in messages)
            {
                Injected.Add(message);
                if (!OnInjected(message)) _queue.Add(message);
            }

            return Task.FromResult(true);
        }

        public Task<IReadOnlyCollection<ChatMessage>> CancelInjectionsAsync(IReadOnlyCollection<ChatMessage> messages)
        {
            List<ChatMessage> withdrawn = CannotWithdraw ? [] : messages.Where(_queue.Remove).ToList();
            Withdrawn.AddRange(withdrawn);
            return Task.FromResult<IReadOnlyCollection<ChatMessage>>(withdrawn);
        }

        public async IAsyncEnumerable<AIContent> RunAsync(IEnumerable<ChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task AttachAsync(ChatSession session, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveStateAsync() => Task.CompletedTask;

        public IReadOnlyList<ChatMessage> GetHistory() => [];

        public Task<EAgentMode> GetModeAsync() => Task.FromResult(EAgentMode.Execute);

        public Task SetModeAsync(EAgentMode mode) => Task.CompletedTask;

        public Task<IReadOnlyList<TodoSnapshot>> GetTodosAsync() =>
            Task.FromResult<IReadOnlyList<TodoSnapshot>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
