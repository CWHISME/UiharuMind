using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Models;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// 一轮对话的编排。这些事实过去只存在于界面的 ViewModel 里，全靠手测——
/// 「取消保留半截回复」「取消不留孤儿 tool_call」「审批多轮回环」「本轮没响应就不压缩」
/// 都是修过的 bug，这里把它们钉住。
///
/// 会话一律建成 <see cref="ChatSession.IsTransient"/>：<c>SessionManager</c> 的
/// <c>Save</c>/<c>SaveMeta</c>/<c>Append</c> 都在开头短路，因此整条持久化路径是空操作，
/// 不需要为测试开任何缝。（运行态登记仍会初始化 <c>SessionManager</c> 单例，
/// 那只是读一次索引，不写盘。）
/// </summary>
public class TurnDriverTests
{
    private const string CancelNote = ToolCallCancellation.ResultText;

    /// <summary>
    /// 会话一律带上一份现造的角色。这样 <c>ChatSession.CharacterData</c> 的缓存字段当场就位，
    /// 取用方不会去问全局角色库——那个库被另外三个测试类并行地 <c>OnInitialize()</c> 重建，
    /// 读到重建中的那一份会随机抛异常（实测偶发约六分之一）。
    /// 空的 <c>FirstGreeting</c> 意味着这个构造不会往历史里塞开场白。
    /// </summary>
    private static ChatSession NewSession()
    {
        return new ChatSession("test", new CharacterData { CharacterId = "test" }) { IsTransient = true };
    }

    private static ChatMessage Prompt(string text = "开工") => new(ChatRole.User, text);

    private static ChatMessage AssistantCall(string callId)
    {
        return new ChatMessage(ChatRole.Assistant,
            new List<AIContent> { new FunctionCallContent(callId, "Shell", null) });
    }

    private static UsageContent Usage(long input, long output)
    {
        return new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = output });
    }

    /// <summary>一段内容流：吐完给定内容后当场被掐断（等价于取消标记在枚举中途生效）</summary>
    private static Func<IEnumerable<AIContent>> Interrupted(params AIContent[] before)
    {
        return () => InterruptedCore(before);
    }

    private static IEnumerable<AIContent> InterruptedCore(AIContent[] before)
    {
        foreach (AIContent content in before) yield return content;
        throw new OperationCanceledException();
    }

    private static Func<IEnumerable<AIContent>> Round(params AIContent[] contents) => () => contents;

    private static Func<IEnumerable<AIContent>> Failing(string message)
    {
        return () => throw new InvalidOperationException(message);
    }

    /// <summary>一段内容流：吐完给定内容后撞上网络/服务端故障（等价于失败发生在流式途中）</summary>
    private static Func<IEnumerable<AIContent>> FailingAfter(string message, params AIContent[] before)
    {
        return () => FailingAfterCore(message, before);
    }

    private static IEnumerable<AIContent> FailingAfterCore(string message, AIContent[] before)
    {
        foreach (AIContent content in before) yield return content;
        throw new InvalidOperationException(message);
    }

    //================= 内容流与收尾 =================

    /// <summary>
    /// 外层取消要串进这一轮。子代理跑在派活者的一次工具调用<b>里面</b>，
    /// 用户在派活者窗口点的停止取消的是派活者那一轮的令牌——不串的话子代理照跑不误，
    /// 表现是"主会话的停止按钮没效果，得去子会话窗口再点一次"（超时同理掐不动它）。
    /// </summary>
    [Fact]
    public async Task ExternalCancellation_ReachesTheRun()
    {
        using CancellationTokenSource external = new();
        StubRunner runner = new(Round(new TextContent("你好")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());
        await external.CancelAsync();

        await driver.RunAsync(NewSession(), runner, Prompt(), null, external.Token);

        Assert.True(runner.LastToken.IsCancellationRequested);
    }


    /// <summary>
    /// 本轮的输入是内容流的第一项。观察这一轮的窗口（子会话窗口）据此在正确位置画出提问，
    /// 而不是等落盘后补在已经流出来的回复后面；发送方那一格按同一个实例去重。
    /// </summary>
    [Fact]
    public async Task TurnInput_IsTheFirstContentOfTheStream()
    {
        FakeSink sink = new();
        StubRunner runner = new(Round(new TextContent("你好")));
        TurnDriver driver = new(sink, new TurnUsageLedger());
        ChatMessage prompt = Prompt();

        await driver.RunAsync(NewSession(), runner, prompt, externalCancellation: TestContext.Current.CancellationToken);

        UserMessageContent first = Assert.IsType<UserMessageContent>(sink.Applied[0]);
        Assert.Same(prompt, first.Message);
        Assert.False(first.IsInterjection);
    }

    [Fact]
    public async Task EveryContent_ReachesTheSink()
    {
        FakeSink sink = new();
        StubRunner runner = new(Round(new TextContent("你"), new TextContent("好")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(["你", "好"], sink.Applied.OfType<TextContent>().Select(x => x.Text));
    }

    [Fact]
    public async Task Turn_ReportsStartedRoundPersistedThenEnded()
    {
        List<TurnNotice> notices = new();
        StubRunner runner = new(Round(new TextContent("嗯")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(
        [
            ETurnNotice.Started, ETurnNotice.RoundCompleted, ETurnNotice.Persisted, ETurnNotice.Ended,
        ], notices.Select(x => x.Kind));
    }

    [Fact]
    public async Task Turn_SavesRunnerState()
    {
        StubRunner runner = new(Round(new TextContent("嗯")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(1, runner.SaveStateCalls);
    }

    [Fact]
    public async Task Finally_StopsRunningToolCallsWithTheCancellationNote()
    {
        //中途停止或出错时那条工具结果永远不会来,卡片会一直转圈——收尾必须无条件收掉它
        FakeSink sink = new();
        StubRunner runner = new(Interrupted(new TextContent("跑到一半")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal([CancelNote], sink.StopNotes);
    }

    [Fact]
    public async Task NormalTurn_AlsoRunsTheSameFinally()
    {
        //正常结束时本就没有还在跑的调用,这里是空操作——但它必须照样被调,否则出错路径就漏了
        FakeSink sink = new();
        StubRunner runner = new(Round(new TextContent("说完了")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal([CancelNote], sink.StopNotes);
    }

    //================= 审批回环 =================

    [Fact]
    public async Task Approval_ResponsesBecomeTheNextRoundInput()
    {
        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        StubRunner runner = new(Round(request), Round(new TextContent("跑完了")));
        ChatMessage response = new(ChatRole.User, "approved");
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), requests =>
        {
            Assert.Equal([request], requests);
            return Task.FromResult<IReadOnlyList<ChatMessage>>([response]);
        }, externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(2, runner.ReceivedRounds.Count);
        Assert.Equal([response], runner.ReceivedRounds[1]);
    }

    [Fact]
    public async Task Approval_WithoutResolver_EndsTheTurn()
    {
        //无人可回应时不能静默挂起等待
        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        StubRunner runner = new(Round(request), Round(new TextContent("不该跑到这里")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), resolver: null, externalCancellation: TestContext.Current.CancellationToken);

        Assert.Single(runner.ReceivedRounds);
    }

    [Fact]
    public async Task Approval_ResolverReturningNothing_EndsTheTurn()
    {
        //无头执行的轮次上限就靠这个收工:回应给空,循环结束
        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        StubRunner runner = new(Round(request), Round(new TextContent("不该跑到这里")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(),
            _ => Task.FromResult<IReadOnlyList<ChatMessage>>([]), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Single(runner.ReceivedRounds);
    }

    [Fact]
    public async Task Approval_CancelledWhileWaiting_ClosesUnansweredToolCalls()
    {
        //审批等待期间用户点停止:CancelPendingApprovals 把审批按拒绝处理,resolver 正常返回
        //而不是抛取消异常,这轮看起来像正常结束——但那次调用已经落盘、结果永远不会来。
        //不收的话历史里留孤儿 tool_call(界面显示"历史里没有这次调用的结果",严格服务端直接 400)
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        session.History.Add(AssistantCall("c1"));

        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        using CancellationTokenSource cts = new();
        StubRunner runner = new(Round(request));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(),
            _ =>
            {
                cts.Cancel(); //审批等待期间用户点停止
                return Task.FromResult<IReadOnlyList<ChatMessage>>([new ChatMessage(ChatRole.User, "denied")]);
            },
            cts.Token);

        FunctionResultContent result = Assert.IsType<FunctionResultContent>(
            Assert.Single(session.History[2].Contents));
        Assert.Equal(ChatRole.Tool, session.History[2].Role);
        Assert.Equal("c1", result.CallId);
        Assert.Equal(ToolCallCancellation.ResultText, result.Result);
    }

    [Fact]
    public async Task Approval_WithoutResolver_ClosesUnansweredToolCalls()
    {
        //无头执行没有回应口:调用发出去了,审批请求没人答,函数根本没执行。
        //不补上就留孤儿 tool_call,与子代理审批未决补写同一口径
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        session.History.Add(AssistantCall("c1"));

        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        StubRunner runner = new(Round(request), Round(new TextContent("不该跑到这里")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), resolver: null, externalCancellation: TestContext.Current.CancellationToken);

        FunctionResultContent result = Assert.IsType<FunctionResultContent>(
            Assert.Single(session.History[2].Contents));
        Assert.Equal(ChatRole.Tool, session.History[2].Role);
        Assert.Equal("c1", result.CallId);
        Assert.Equal(ToolCallCancellation.ApprovalUnansweredResultText, result.Result);
        Assert.Single(runner.ReceivedRounds);
    }

    [Fact]
    public async Task Approval_WithoutResolver_UsesCustomUnansweredText()
    {
        // 唤醒轮无宿主时传专用正文,卡片据此解释「为什么没弹审批」而不是笼统的「无人回应」
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        session.History.Add(AssistantCall("c1"));

        ToolApprovalRequestContent request = new("req-1", new FunctionCallContent("c1", "Shell", null));
        StubRunner runner = new(Round(request), Round(new TextContent("不该跑到这里")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(),
            unansweredResultText: ToolCallCancellation.WakeUnansweredResultText);

        await driver.RunAsync(session, runner, Prompt(), resolver: null, externalCancellation: TestContext.Current.CancellationToken);

        FunctionResultContent result = Assert.IsType<FunctionResultContent>(
            Assert.Single(session.History[2].Contents));
        Assert.Equal(ToolCallCancellation.WakeUnansweredResultText, result.Result);
    }

    [Fact]
    public async Task NoApproval_EndsAfterOneRound()
    {
        StubRunner runner = new(Round(new TextContent("说完了")), Round(new TextContent("不该跑到这里")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(),
            _ => Task.FromResult<IReadOnlyList<ChatMessage>>([new ChatMessage(ChatRole.User, "x")]), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Single(runner.ReceivedRounds);
    }

    /// <summary>
    /// 跨服务调用的退化循环被认出后要留下信号，供子代理换路继续（主线对话仍按失败收口）。
    /// 三轮完全相同的「思考 + 调用 + 结果」，callId 各不同——签名刻意不含 callId。
    /// </summary>
    [Fact]
    public async Task ToolLoop_SetsWasLoopDetected_ButNotWasCancelled()
    {
        Func<IEnumerable<AIContent>> LoopRound(int index)
        {
            FunctionCallContent call = new($"call-{index}", "Shell", null);
            return Round(
                ServiceCallStartedContent.Instance,
                new TextReasoningContent("同样的思考"),
                call,
                new FunctionResultContent($"call-{index}", "同样的结果"),
                new ToolApprovalRequestContent($"approval-{index}", call));
        }

        StubRunner runner = new(LoopRound(0), LoopRound(1), LoopRound(2), LoopRound(3));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());
        int approvals = 0;

        await driver.RunAsync(NewSession(), runner, Prompt(),
            _ =>
            {
                approvals++;
                return Task.FromResult<IReadOnlyList<ChatMessage>>([Prompt("批准")]);
            }, externalCancellation: TestContext.Current.CancellationToken);

        Assert.True(driver.WasLoopDetected);
        Assert.False(driver.WasCancelled);
        Assert.Equal(3, approvals); //首轮 SCS 结算时思考还是空的,第四发开头才认出;前三发各批一次
    }

    /// <summary>
    /// 单条流内字符复读也要置位同一个信号——子代理两道退化闸都走换路，别只接工具循环那道。
    /// 复读异常由 LazyChatClient 抛出，StubRunner 直接模拟它冒到 TurnDriver 的 catch。
    /// </summary>
    [Fact]
    public async Task RepetitionLoop_SetsWasLoopDetected_ButNotWasCancelled()
    {
        StubRunner runner = new(FailingAfterTest("输出陷入复读", new TextReasoningContent("：**")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(),
            externalCancellation: TestContext.Current.CancellationToken);

        Assert.True(driver.WasLoopDetected);
        Assert.False(driver.WasCancelled);
    }

    /// <summary>一段内容流：吐完给定内容后撞上字符复读（复读异常由请求层抛出）</summary>
    private static Func<IEnumerable<AIContent>> FailingAfterTest(string message, params AIContent[] before)
    {
        return () => FailingAfterTestCore(message, before);
    }

    private static IEnumerable<AIContent> FailingAfterTestCore(string message, AIContent[] before)
    {
        foreach (AIContent content in before) yield return content;
        throw new RepetitionLoopException("思考", message);
    }

    //================= 取消收尾 =================

    [Fact]
    public async Task Cancelled_ClosesUnansweredToolCallsBeforeAppendingText()
    {
        //结果必须紧跟在它那条调用之后,顺序反了历史就对不上
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        session.History.Add(AssistantCall("c1"));

        FakeSink sink = new();
        StubRunner runner = new(Interrupted(new TextContent("半截回复")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        FunctionResultContent result = Assert.IsType<FunctionResultContent>(
            Assert.Single(session.History[2].Contents));
        Assert.Equal(ChatRole.Tool, session.History[2].Role);
        Assert.Equal("c1", result.CallId);
        Assert.True(ToolCallCancellation.IsCancelled(result));

        Assert.Equal(ChatRole.Assistant, session.History[3].Role);
        Assert.Equal("半截回复", session.History[3].Text);
    }

    [Fact]
    public async Task Cancelled_WithNothingStreaming_AppendsNoAssistantMessage()
    {
        //卡在工具调用上被停掉:没有正文可留,不能凭空写一条空消息
        ChatSession session = NewSession();
        session.History.Add(Prompt());

        StubRunner runner = new(Interrupted());
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger()); //没有正文可取

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Single(session.History);
    }

    /// <summary>
    /// 落点交上来的正文里<b>已经落过盘</b>的那截要削掉。子代理落点曾把整轮正文
    /// 当成「正在流的那一段」交上来，历史末尾于是多出一条把前面几十条正文拼在一起的假回复
    /// （实机 5075 字、68 段），重开会话与真回复无从分辨，还会被当成真回复回填给模型。
    /// </summary>
    [Fact]
    public async Task Cancelled_WritesOnlyThePartThatIsNotPersistedYet()
    {
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        string persisted = new('已', 60);
        session.History.Add(new ChatMessage(ChatRole.Assistant, persisted));

        const string fresh = "这一截还没落盘";
        StubRunner runner = new(Interrupted(new TextContent(fresh)));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(3, session.History.Count);
        Assert.Equal(fresh, session.History[2].Text);
    }

    /// <summary>
    /// 本轮只落过一句短正文时，<b>绝不能</b>因为它出现在新内容末尾就判「全落盘」：
    /// 那会把整段新内容静默丢掉（判等才能避免这个方向）。
    /// </summary>
    [Fact]
    public void TrimShortPersistedBody_DoesNotSwallowNewContentEndingWithIt()
    {
        const string persisted = "好的。";
        List<ChatMessage> history = [new ChatMessage(ChatRole.Assistant, persisted)];
        const string fresh = "这一段是新写的，最后一句是：好的。";

        Assert.Equal(fresh, TurnDriver.TrimPersistedPrefix(history, null, fresh));
    }

    /// <summary>
    /// 新内容里引了一段旧正文、末尾又逐字复述一遍：切点要落在<b>第一次</b>出现处，
    /// 那才能保住中间的真实新内容（剩下的重复算「多写」，可发现、可删）。
    /// </summary>
    [Fact]
    public void TrimRepeatedPersistedBody_CutsAtTheFirstOccurrence()
    {
        string persisted = new('已', 60);
        List<ChatMessage> history = [new ChatMessage(ChatRole.Assistant, persisted)];
        string fresh = new('新', 40);

        Assert.Equal(fresh + persisted, TurnDriver.TrimPersistedPrefix(history, null, persisted + fresh + persisted));
    }

    /// <summary>
    /// 末尾那条正文很短时，切点要按<b>链</b>算：只拿「够长的单条」去切会切在它前面，
    /// 把已经落盘的那一句又写一遍（事故档案上实测最坏多写 82 字）。
    /// </summary>
    [Fact]
    public void TrimShortTrailingBody_SlicesAtTheChain()
    {
        string first = new('甲', 60);
        string second = new('乙', 20); // 自己不到门槛
        List<ChatMessage> history =
            [new ChatMessage(ChatRole.Assistant, first), new ChatMessage(ChatRole.Assistant, second)];

        const string fresh = "还没落盘的这一截";

        Assert.Equal(fresh, TurnDriver.TrimPersistedPrefix(history, null, first + second + fresh));
    }

    /// <summary>
    /// 整轮正文都很碎（每条都不到门槛）：链拼起来够长就照样能切——
    /// 否则整轮会被原样写进去，那就是假回复回来了。
    /// </summary>
    [Fact]
    public void TrimFragmentedBodies_StillSlicesByChain()
    {
        string a = new('甲', 20);
        string b = new('乙', 20);
        string c = new('丙', 20);
        List<ChatMessage> history =
        [
            new ChatMessage(ChatRole.Assistant, a), new ChatMessage(ChatRole.Assistant, b),
            new ChatMessage(ChatRole.Assistant, c),
        ];

        Assert.Equal("尾巴", TurnDriver.TrimPersistedPrefix(history, null, a + b + c + "尾巴"));
    }

    /// <summary>
    /// <b>已知边界</b>：模型把上一段正文逐字重复到这次末尾时，判据会认为「整段都已落盘」，
    /// 连前面新写的内容一起丢掉。缓冲里只有文本，两种情形（攒了整轮 vs 新内容 + 逐字重复）
    /// 无从区分；反过来「不切」就会回到「整轮假回复」那个更常见的毛病。
    /// 行为若变了，这里是第一个变红的地方。
    /// </summary>
    [Fact]
    public void TrimVerbatimRepeatAtTheEnd_IsTreatedAsAllPersisted()
    {
        string persisted = new('已', 60);
        List<ChatMessage> history = [new ChatMessage(ChatRole.Assistant, persisted)];

        Assert.Null(TurnDriver.TrimPersistedPrefix(history, null, new string('新', 30) + persisted));
    }

    /// <summary>
    /// 整段都已经在历史里：一个字都不写。不然每按一次停止就在会话末尾多一条重复的“回复”
    /// </summary>
    [Fact]
    public async Task Cancelled_WithFullyPersistedText_AppendsNothing()
    {
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        string persisted = new('已', 60);
        session.History.Add(new ChatMessage(ChatRole.Assistant, persisted));

        // 流里又吐出了已经落盘的那句（停在说完之后）：去重判等，一个字都不该写
        StubRunner runner = new(Interrupted(new TextContent(persisted)));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(2, session.History.Count);
    }

    /// <summary>
    /// 事故的组合形状：真落点 + 真取消收尾。驱动侧缓冲攒着整轮内容（它不能靠服务调用
    /// 边界清——那里清会丢掉下一发已流出的首段），落盘只该多出 0 条。
    /// 两层各自有测试，“合起来不漏”就靠这一条钉住。
    /// </summary>
    [Fact]
    public async Task Cancelled_WithTheRealSubAgentSink_AppendsNothingAfterPersistedText()
    {
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        string first = new('甲', 60);
        string second = new('乙', 60);
        session.History.Add(new ChatMessage(ChatRole.Assistant, first));
        session.History.Add(new ChatMessage(ChatRole.Assistant, second));

        SubAgentTurnSink sink = new();
        StubRunner runner = new(Interrupted(
            new TextContent(first), MessageBoundaryContent.Instance,
            new TextContent(second), MessageBoundaryContent.Instance));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(3, session.History.Count);
    }

    /// <summary>
    /// 末尾那条只有 20 字：按长度切的闸门（48 字）够不着它，后缀链要能认出来——
    /// 事故那条 5075 字正是靠这个形状被整条拦下的（最后一条正文只有 49 字）。
    /// </summary>
    [Fact]
    public async Task Cancelled_ShortTrailingBody_StillRecognizedAsPersisted()
    {
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        string longBody = new('丙', 200);
        string shortTail = new('丁', 20);
        session.History.Add(new ChatMessage(ChatRole.Assistant, longBody));
        session.History.Add(new ChatMessage(ChatRole.Assistant, shortTail));

        // 流里又吐出整条已落盘链（含末尾短句）：链判据认出来，一个字都不该写
        StubRunner runner = new(Interrupted(new TextContent(longBody + shortTail)));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(3, session.History.Count);
    }

    /// <summary>
    /// 只认本轮的消息：上一轮那条正文与缓冲里的文字恰好一样时，不许拿它来切。
    /// 时间闸门就是为这个存在的（老存档里框架产出的副本没有时间戳，那时候宁可多扫描几条）。
    /// 缓冲只攒本轮流式产出，所以这里让流里再次出现与上一轮相同的文本。
    /// </summary>
    [Fact]
    public async Task Cancelled_TextMatchingAnEarlierTurn_IsWrittenInFull()
    {
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        string shared = new('旧', 60);
        session.History.Add(new ChatMessage(ChatRole.Assistant, shared)
        {
            CreatedAt = DateTimeOffset.Now.AddHours(-1),
        });

        StubRunner runner = new(Interrupted(new TextContent(shared)));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(3, session.History.Count);
        Assert.Equal(shared, session.History[2].Text);
    }

    [Fact]
    public async Task Cancelled_DoesNotReportFailure()
    {
        //用户主动停止不是错误,界面上不该冒出一条错误条目
        List<TurnNotice> notices = new();
        StubRunner runner = new(Interrupted(new TextContent("半截")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        string? failure = notices.Where(x => x.Kind == ETurnNotice.Failed)
            .Select(x => x.Payload ?? "(无正文)")
            .FirstOrDefault();
        Assert.True(failure == null, $"用户主动停止不该报失败,却报了:{failure}");
    }

    [Fact]
    public async Task Failure_ReportsFailedNoticeCarryingTheMessage()
    {
        List<TurnNotice> notices = new();
        StubRunner runner = new(Failing("连接断了"));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        TurnNotice failed = Assert.Single(notices, x => x.Kind == ETurnNotice.Failed);
        Assert.Equal("连接断了", failed.Payload);
    }

    /// <summary>
    /// 上游安全检查拒绝走单独的通知种类：界面据此说人话（重试/换模型），
    /// 而不是把 SDK 的英文原文糊上去。走 UiharuMind.Core.AI.Net.Errors.SafetyCheckErrorHandler 的判据
    /// </summary>
    [Fact]
    public async Task Failure_UpstreamSafetyCheck_ReportsProviderRejectedNotice()
    {
        List<TurnNotice> notices = new();
        StubRunner runner = new(() => throw new System.Net.Http.HttpRequestException(
            "HTTP 400 (failed_precondition_error: 9)\n\nsafety check failed",
            null, System.Net.HttpStatusCode.BadRequest));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        TurnNotice rejected = Assert.Single(notices, x => x.Kind == ETurnNotice.ProviderRejected);
        Assert.Contains("safety check failed", rejected.Payload);
        Assert.DoesNotContain(notices, x => x.Kind == ETurnNotice.Failed);
    }

    [Fact]
    public async Task Failure_ClosesUnansweredToolCallsAndKeepsTheHalfReply()
    {
        //撞网络失败与用户停止在历史上是同一种残局:不收的话重开会话是一条没有结果的
        //孤儿 tool_call(界面显示"历史里没有这次调用的结果",严格的服务端直接 400)
        ChatSession session = NewSession();
        session.History.Add(Prompt());
        session.History.Add(AssistantCall("c1"));

        FakeSink sink = new();
        StubRunner runner = new(FailingAfter("连接断了", new TextContent("半截回复")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        FunctionResultContent result = Assert.IsType<FunctionResultContent>(
            Assert.Single(session.History[2].Contents));
        Assert.Equal(ChatRole.Tool, session.History[2].Role);
        Assert.Equal("c1", result.CallId);
        Assert.Equal(ToolCallCancellation.FailureResultText, result.Result);

        Assert.Equal(ChatRole.Assistant, session.History[3].Role);
        Assert.Equal("半截回复", session.History[3].Text);
    }

    [Fact]
    public async Task Failure_StopsRunningToolCardsWithTheFailureNote()
    {
        //卡片上写的与补进历史的必须是同一句:重开会话时显示的是历史里那份
        FakeSink sink = new();
        StubRunner runner = new(Failing("连接断了"));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal([ToolCallCancellation.FailureResultText], sink.StopNotes);
    }

    //================= 退出收尾 =================

    [Fact]
    public async Task SettleForShutdown_MidTurn_WritesResultsAndHalfReplyExactlyOnce()
    {
        //进程马上就没了,运行循环等不到观察取消的那一刻,所以要当场补写;
        //而随后取消分支还会再走一次收尾,两次加起来只能落一份
        ChatSession session = NewSession();
        session.History.Add(AssistantCall("c1"));

        FakeSink sink = new();
        StubRunner runner = new(Interrupted(new TextContent("半截回复"), new TextContent("再一段")));
        TurnDriver driver = new(sink, new TurnUsageLedger());
        sink.OnApplied = _ => driver.SettleForShutdown(); //流到一半时进程要退出

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(3, session.History.Count); //调用 + 取消结果 + 半截回复
        Assert.Equal(ChatRole.Tool, session.History[1].Role);
        Assert.Equal("半截回复", session.History[2].Text);
    }

    [Fact]
    public void SettleForShutdown_WhenIdle_DoesNothing()
    {
        FakeSink sink = new();
        TurnDriver driver = new(sink, new TurnUsageLedger());

        driver.SettleForShutdown();

        Assert.Empty(sink.Applied);
        Assert.Empty(sink.StopNotes);
    }

    //================= 运行态与用量 =================

    [Fact]
    public async Task Registry_MarksTheSessionBusyDuringTheTurnAndIdleAfter()
    {
        ChatSession session = NewSession();
        FakeSink sink = new();
        bool busyDuringRun = false;
        sink.OnApplied = _ => busyDuringRun = SessionManager.Instance.Running.IsBusy(session.SessionId);

        StubRunner runner = new(Round(new TextContent("嗯")));
        TurnDriver driver = new(sink, new TurnUsageLedger());

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.True(busyDuringRun);
        Assert.False(SessionManager.Instance.Running.IsBusy(session.SessionId));
    }

    [Fact]
    public async Task Usage_GoesToTheLedgerAndBackIntoTheSession()
    {
        //响应用量不随消息持久化,累计值记在本体上
        ChatSession session = NewSession();
        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        StubRunner runner = new(Round(Usage(1200, 340)));
        TurnDriver driver = new(new FakeSink(), ledger);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(1200, ledger.TurnInput);
        Assert.Equal(1200, ledger.LastInput);
        Assert.Equal(1200, session.TotalInputTokens);
        Assert.Equal(340, session.TotalOutputTokens);
        Assert.Equal(1200, session.LastInputTokens);
        Assert.Equal(1200, session.LastTurnInputTokens);
        Assert.Equal(340, session.LastTurnOutputTokens);
    }

    [Fact]
    public async Task Usage_ReportsObservedNotice()
    {
        List<TurnNotice> notices = new();
        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        StubRunner runner = new(Round(Usage(10, 5)));
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.RunAsync(NewSession(), runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Contains(ETurnNotice.UsageObserved, notices.Select(x => x.Kind));
    }

    //================= 交接文档 =================

    [Fact]
    public async Task Handoff_NotAttempted_WhenTurnProducedNoUsage()
    {
        //撞限流或被停止的那一轮拿不到任何响应,那一发交接请求多半也发不出去,
        //白白再走一遍五次退避
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        StubRunner runner = new(Round(new TextContent("没有 usage")));
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(ETurnNotice.HandoffWritten, notices.Select(x => x.Kind));
        Assert.DoesNotContain(ETurnNotice.HandoffFailed, notices.Select(x => x.Kind));
        Assert.Equal(10, session.History.Count);
    }

    [Fact]
    public async Task Handoff_BelowWatermark_IsNotAttempted()
    {
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        StubRunner runner = new(Round(Usage(500, 20))); //占用远在水位之下
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(ETurnNotice.HandoffWritten, notices.Select(x => x.Kind));
        Assert.Equal(10, session.History.Count);
    }

    [Fact]
    public async Task Handoff_RequestedInTurn_CompressesBelowWatermark_AndConsumesRequest()
    {
        //chatsession.compact 在轮内只能预约:轮末压缩点取走它,即使水位没到也强制压一次(与 /compact 同口径)。
        //预约带当前轮 id(TurnDriver 经 AsyncLocal 下发,工具在轮内读它登记),一次消费。
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        //在轮次流内登记预约——模拟工具在 runner 的迭代里读 CurrentTurnId 调 RequestCompaction
        StubRunner runner = new(() =>
        {
            session.RequestCompaction(TurnDriver.CurrentTurnId, "留住上一个决定");
            return [Usage(500, 20)]; //占用远在水位之下
        });
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Contains(ETurnNotice.HandoffWritten, notices.Select(x => x.Kind));
        Assert.Contains("留住上一个决定", string.Join(" ", client.Seen.Select(m => m.Text)));
        Assert.False(session.TryTakeCompactionRequest(TurnDriver.CurrentTurnId, out _)); //预约已消费
    }

    [Fact]
    public async Task Handoff_RequestedInCancelledTurn_DiscardsRequest()
    {
        //用户按停之后不该再发一次压缩请求:取消的轮次把预约取走但丢弃,force 不生效
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        FakeSink sink = new();
        TurnDriver driver = new(sink, ledger, notices.Add);
        StubRunner runner = new(() =>
        {
            //轮内登记预约后用户按停：本轮 token 取消，迭代抛 OCE 走取消分支（WasCancelled=true）
            session.RequestCompaction(TurnDriver.CurrentTurnId, null);
            driver.Cancel();
            throw new OperationCanceledException();
        });

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(ETurnNotice.HandoffWritten, notices.Select(x => x.Kind)); //没发压缩请求
        Assert.False(session.TryTakeCompactionRequest(TurnDriver.CurrentTurnId, out _)); //预约已丢弃,不残留
    }

    [Fact]
    public async Task Handoff_Forced_WithTooFewMessages_ReportsNothingToCompact()
    {
        //上一份交接之后没攒下几条,再压一次只会把已经压过的东西再压一遍
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        session.History.Add(Prompt("就一条"));

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.CompactAsync(session, new StubRunner());

        Assert.Equal([ETurnNotice.HandoffNothingToCompact], notices.Select(x => x.Kind));
        Assert.Single(session.History);
    }

    [Fact]
    public async Task Handoff_Forced_Succeeds_ReportsStartedBeforeWritten_AndPassesExtraInstructions()
    {
        //手动压缩要能在会话流里先给出进行中提示(HandoffStarted),再以写完成收尾;
        //命令后跟的文字要随写文档的请求交给模型
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.CompactAsync(session, new StubRunner(), "别忘了临时结论");

        int started = notices.FindIndex(x => x.Kind == ETurnNotice.HandoffStarted);
        int written = notices.FindIndex(x => x.Kind == ETurnNotice.HandoffWritten);
        Assert.True(started >= 0 && written > started,
            $"expected HandoffStarted before HandoffWritten; got {string.Join(",", notices.Select(x => x.Kind))}");
        Assert.Equal(6, session.History.Count); //5 条历史 + 交接文档
        string body = HistoryHandoff.NoteBody(session.History[^1].Text);
        // 开场句与附录分隔格式随 551a2099 变化，不再断言具体文案（以当前代码为准）
        Assert.Contains("- #5: 第 4 条", body); //用户原话由代码追加在模型正文之后
        Assert.DoesNotContain("transcript", body); //临时会话不写转录,也就不给路径
        Assert.True(ChatMessageAnnotations.TryReadHandoffDuration(session.History[^1], out _), "压缩卡要记整理耗时");
        Assert.Contains("别忘了临时结论", client.Seen[^1].Text);
    }

    /// <summary>
    /// 写交接那一发照常记账（会话累计、缓存命中），写完把估算里那段被替换的历史忘掉、占用换成压缩后的估算：
    /// 交接后第一次请求框架不问触发条件，不清的话账本会把交接之前的大数当成那一次的占用；
    /// 压缩已完成，进度条与面板显示的是压缩后供给窗口的实际大小，也不再顶着压缩前的大数
    /// </summary>
    [Fact]
    public async Task Handoff_RecordsItsOwnUsage_AndForgetsTheSupersededEstimate()
    {
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));
        UsageDetails usage = new() { InputTokenCount = 90_000, OutputTokenCount = 800, CachedInputTokenCount = 85_000 };
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(new CapturingChatClient("交接正文", usage), runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnInputEstimate estimate = new() { LastHistory = 70_000, LastRawHistory = 95_000 }; //上一次请求折过
        TurnUsageLedger ledger = new() { ContextLength = 128_000, CompactedInput = 25_000 };
        TurnDriver driver = new(new FakeSink(), ledger);

        await driver.CompactAsync(session, new StubRunner { InputEstimate = estimate });

        Assert.Equal(90_000, session.TotalInputTokens); //累计照记,重置不动它
        Assert.Equal(800, session.TotalOutputTokens);
        // 压缩后占用 = 压缩后供给窗口(交接文档 + 保留消息 + 固定开销)的估算:不是压缩前的大数,也不归零
        Assert.InRange(session.LastInputTokens, 1, 90_000);
        Assert.Equal(session.LastInputTokens, ledger.LastInput); //本体与账本同源,旁观窗口/重开会话按 RestoreFrom 也能还原
        Assert.Equal(0, session.LastCachedInputTokens); //交接那一发的命中不该在重开/旁观窗口里冒充当前缓存命中
        Assert.Equal(0, ledger.EstimatedInput); //估算段清掉,面板不再显示「未计入」
        Assert.Equal(0, ledger.LastCachedInput); //「最近一次命中」那行也随占用一起清
        Assert.Equal(0, ledger.CompactedInput); //「已折叠」那一行随之消失
        Assert.Equal(0, estimate.LastHistory);
        Assert.Equal(0, estimate.CompactedHistory);
    }

    /// <summary>挂了 Grep/Read 的正式会话：交接时写出转录，交接文档末尾给出它的路径</summary>
    [Fact]
    public async Task Handoff_WithFileTools_WritesTranscript_AndPointsToIt()
    {
        ChatSession session = new("test", new CharacterData { CharacterId = "test" });
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;
        StubRunner runner = new()
        {
            ChatOptions = new ChatOptions
            {
                Tools = [Named(FileToolNames.Grep), Named(FileToolNames.Read)],
            },
        };

        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger { ContextLength = 128_000 }, _ => { });
        try
        {
            await driver.CompactAsync(session, runner);

            string body = HistoryHandoff.NoteBody(session.History[^1].Text);
            string reference = System.Text.RegularExpressions.Regex.Match(body, "\\$TRANSCRIPT/[^\\s\"]+").Value;
            Assert.False(string.IsNullOrEmpty(reference), body); //正文带文件名,不是裸 token
            string path = AgentBuildProfile.PathResolverOf(session).Resolve(reference);
            Assert.True(File.Exists(path), body);
            Assert.Contains("## #5 user", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            SessionManager.Instance.Delete(session.SessionId);
        }

        static AITool Named(string name) => AIFunctionFactory.Create(() => string.Empty, name);
    }

    /// <summary>
    /// /clear = 不带总结的记忆压缩:不调模型,历史末尾追加一条清空提示,供给起点移到它——
    /// 之前的内容模型不可见但历史原样保留;占用换成清空后窗口的估算,与压缩同一路通知
    /// </summary>
    [Fact]
    public async Task Clear_AppendsClearNote_AndMovesSupplyStart()
    {
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));
        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        List<TurnNotice> notices = new();
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.ClearAsync(session, new StubRunner());

        Assert.Equal(6, session.History.Count);
        ChatMessage clear = session.History[^1];
        Assert.True(HistoryHandoff.IsClear(clear));
        Assert.Equal(5, HistoryHandoff.SupplyStartIndex(session.History)); //供给从清空提示开始,旧消息留在它前面
        Assert.True(ledger.LastInput > 0); //占用换成清空后窗口(提示 + 固定开销)的估算
        Assert.Equal(ledger.LastInput, session.LastInputTokens); //本体与账本同源
        Assert.Equal(0, session.LastCachedInputTokens);
        Assert.Contains(notices, n => n.Kind == ETurnNotice.HandoffWritten); //与压缩同一路通知:刷新占用与滚动
    }

    [Fact]
    public async Task Clear_EmptyHistory_ReportsNothingToClear()
    {
        ChatSession session = NewSession();
        List<TurnNotice> notices = new();
        TurnDriver driver = new(new FakeSink(), new TurnUsageLedger(), notices.Add);

        await driver.ClearAsync(session, new StubRunner());

        Assert.Empty(session.History);
        Assert.Contains(notices, n => n.Kind == ETurnNotice.HandoffNothingToCompact);
    }

    [Fact]
    public async Task Handoff_Auto_Succeeds_WhenWatermarkCrossed_AndReportsStarted()
    {
        //自动压缩(水位触发)走同一份 WriteHandoffAsync,同样发 HandoffStarted/HandoffWritten——
        //占位卡逻辑覆盖它,别让自动路径悄悄退化成"无提示直接出卡"的旧行为
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        StubRunner runner = new(Round(Usage(100_000, 20))); //占用过水位(128k 预算的 0.8)
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        int started = notices.FindIndex(x => x.Kind == ETurnNotice.HandoffStarted);
        int written = notices.FindIndex(x => x.Kind == ETurnNotice.HandoffWritten);
        Assert.True(started >= 0 && written > started,
            $"expected HandoffStarted before HandoffWritten; got {string.Join(",", notices.Select(x => x.Kind))}");
        Assert.Equal(11, session.History.Count); //10 条历史 + 交接文档
    }

    [Fact]
    public async Task Handoff_Auto_FailureStaysQuiet_ButStillClosesThePlaceholder()
    {
        //自动压缩失败不给用户留错误条目:它会随下一轮水位再试一次,同一句
        //「改由截断丢弃最旧的消息」刷满一屏只是噪音——框架的截断仍挂着当兜底。
        //但通知必须照发:界面靠它收掉已经挂上去的进行中占位卡,漏发那张卡会一直转圈
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(new CapturingChatClient(" \n "), runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        StubRunner runner = new(Round(Usage(100_000, 20))); //占用过水位
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        List<ETurnNotice> kinds = notices.Select(x => x.Kind).ToList();
        Assert.Contains(ETurnNotice.HandoffStarted, kinds);
        Assert.Contains(ETurnNotice.HandoffAborted, kinds);
        Assert.DoesNotContain(ETurnNotice.HandoffFailed, kinds);
        Assert.Equal(10, session.History.Count); //失败不写文档
    }

    [Fact]
    public async Task Handoff_SizesByTheModelThatActuallyServes_NotThePinnedName()
    {
        //会话钉着 A、实际发请求的是全局的 B 时,上限要按 B 算。按 A 算的话 A 没在跑、
        //上限落到本地兜底 8192,水位与篇幅上限全按一个根本不发请求的窗口在算
        ChatSession session = NewSession();
        for (int i = 0; i < 10; i++) session.History.Add(Prompt($"第 {i} 条"));

        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(new CapturingChatClient("交接正文"), runtimeContextSize: 65536,
            CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 }; //界面按另一个模型填的旧值
        TurnDriver driver = new(new FakeSink(), ledger);

        await driver.RunAsync(session, new StubRunner(Round(Usage(1_000, 20))), Prompt(),
            externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(65_536, ledger.ContextLength); //换成真正发请求那个模型的上限
    }

    [Fact]
    public async Task Handoff_Forced_FailureReportsFailedAfterStarted()
    {
        //client 返回空产出 → WriteAsync 返回 null → HandoffFailed;占位卡要靠它收掉。
        //手动触发必须报出来:用户刚敲了 /compact,不能"点了没反应"
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        CapturingChatClient client = new(" \n "); //空产出
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.CompactAsync(session, new StubRunner());

        // 进度通知是流式过程中的旁支，这条测的是「Started 之后以 Failed 收尾」，把它滤掉
        Assert.Equal(
            [ETurnNotice.HandoffStarted, ETurnNotice.HandoffFailed],
            notices.Select(x => x.Kind).Where(x => x != ETurnNotice.HandoffProgress));
        Assert.Equal(5, session.History.Count); //失败不写文档
    }

    [Fact]
    public async Task Handoff_WhileInProgress_MarksSessionCompacting()
    {
        //压缩不是轮次、不进运行登记处,但会话列表的"在跑"指示要显示它(TurnDriver.IsCompacting)
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        GatedChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        // async 方法同步执行到第一个 await(写文档的请求),压缩态此刻已登记
        Task compact = driver.CompactAsync(session, new StubRunner());
        Assert.True(TurnDriver.IsCompacting(session.SessionId));

        client.Release();
        await compact;

        Assert.False(TurnDriver.IsCompacting(session.SessionId)); //收尾必须熄灭,不能永久停在"在跑"
        Assert.Contains(ETurnNotice.HandoffWritten, notices.Select(x => x.Kind));
    }

    [Fact]
    public async Task Handoff_Forced_OceReportsFailedAndDoesNotEscape()
    {
        //客户端内部超时可能把 OCE 包装着抛出来。压缩用的是 CancellationToken.None,
        //它不是用户取消——rethrow 会让手动路径的命令管线(SendCoreAsync 无 catch)拿到未处理异常
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(new OceChatClient(), runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.CompactAsync(session, new StubRunner()); //不抛异常

        Assert.Equal(
            [ETurnNotice.HandoffStarted, ETurnNotice.HandoffFailed],
            notices.Select(x => x.Kind));
        Assert.Equal(5, session.History.Count); //失败不写文档
    }

    [Fact]
    public async Task Handoff_Forced_NoClientReportsFailed()
    {
        //会话没有可用的模型客户端时,手动压缩不能静默无操作:占位卡没插、也没失败提示,
        //用户只会看到"点了没反应"
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));
        //刻意不装 ChatModelRunningData

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        await driver.CompactAsync(session, new StubRunner());

        Assert.Equal([ETurnNotice.HandoffFailed], notices.Select(x => x.Kind));
        Assert.Equal(5, session.History.Count);
    }

    [Fact]
    public async Task Handoff_CanBeStoppedLikeATurn_AndWritesNoNote()
    {
        //压缩也是一次模型请求,与普通对话一样要停得下来。它跑在轮次之外(IsRunning 已归零、
        //_runCancellation 已清空),所以自备一个取消源——共用轮次那个的话,停止按钮在压缩期间是空按。
        //用户自己按的停止不必再解释一遍:收掉占位卡就够,不留错误条目
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        GatedChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        Task compact = driver.CompactAsync(session, new StubRunner());
        Assert.True(TurnDriver.IsCompacting(session.SessionId)); //请求还没回来

        driver.Cancel(); //用户点了停止
        await compact; //不抛异常

        Assert.False(TurnDriver.IsCompacting(session.SessionId));
        Assert.Equal([ETurnNotice.HandoffStarted, ETurnNotice.HandoffAborted],
            notices.Select(x => x.Kind));
        Assert.Equal(5, session.History.Count); //半截压缩比不压更糟:一个字都不写
    }

    [Fact]
    public async Task CancelSession_ReachesTheCompactionToo()
    {
        //外驱那一半:别的窗口/实例看到"正在进行记忆压缩…"时,它的 _activeSession 已经归零,
        //只认轮次的话这个静态取消点够不着正在压的那份
        List<TurnNotice> notices = new();
        ChatSession session = NewSession();
        for (int i = 0; i < 5; i++) session.History.Add(Prompt($"第 {i} 条"));

        GatedChatClient client = new("交接正文");
        ModelRunningData running = new(new GGufModelInfo { ModelName = "m1" });
        running.CompleteLoading(client, runtimeContextSize: 65536, CancellationToken.None);
        session.ChatModelRunningData = running;

        TurnUsageLedger ledger = new() { ContextLength = 128_000 };
        TurnDriver driver = new(new FakeSink(), ledger, notices.Add);

        Task compact = driver.CompactAsync(session, new StubRunner());
        Assert.True(TurnDriver.CancelSession(session.SessionId));
        await compact;

        Assert.Contains(ETurnNotice.HandoffAborted, notices.Select(x => x.Kind));
        Assert.Equal(5, session.History.Count);
    }

    //================= 替身 =================

    private sealed class FakeSink : ITurnSink
    {
        public List<AIContent> Applied { get; } = new();

        public List<string> StopNotes { get; } = new();

        public int CloseSegmentCalls { get; private set; }

        /// <summary>流到某一段时插进来做点别的（模拟用户点停止、进程退出）</summary>
        public Action<AIContent>? OnApplied { get; set; }

        public void Apply(AIContent content)
        {
            Applied.Add(content);
            OnApplied?.Invoke(content);
        }

        public void CloseSegment() => CloseSegmentCalls++;

        public void StopRunningToolCalls(string note) => StopNotes.Add(note);
    }

    /// <summary>生图按张计、不进 token 账本：张数单独累计在会话本体上</summary>
    [Fact]
    public async Task GeneratedImages_AccumulateOnTheSessionNotTheLedger()
    {
        ChatSession session = NewSession();
        TurnUsageLedger ledger = new();
        StubRunner runner = new(Round(
            new FunctionCallContent("c1", ImageGenerationTool.ToolName),
            new FunctionResultContent("c1", "Generated by m.\nSaved: $DRAFT/images/a.png\nSaved: $DRAFT/images/b.png")));
        TurnDriver driver = new(new FakeSink(), ledger);

        await driver.RunAsync(session, runner, Prompt(), externalCancellation: TestContext.Current.CancellationToken);

        Assert.Equal(2, session.TotalGeneratedImages);
        Assert.Equal(0, ledger.SessionInput + ledger.SessionOutput);
    }

    private sealed class StubRunner : ICharacterRunner
    {
        private readonly Queue<Func<IEnumerable<AIContent>>> _rounds;

        public StubRunner(params Func<IEnumerable<AIContent>>[] rounds) =>
            _rounds = new Queue<Func<IEnumerable<AIContent>>>(rounds);

        /// <summary>每一轮收到的输入消息</summary>
        public List<List<ChatMessage>> ReceivedRounds { get; } = new();

        public int SaveStateCalls { get; private set; }

        public bool HasSession => true;

        public ETurnBusy Busy => ETurnBusy.None;

        public Action? BusyChanged { get; set; }

        public ChatOptions? ChatOptions { get; init; }

        public TurnInputEstimate? InputEstimate { get; init; }

        /// <summary>最近一轮拿到的取消令牌（外层取消有没有串进来，看它）</summary>
        public CancellationToken LastToken { get; private set; }

        public async IAsyncEnumerable<AIContent> RunAsync(IEnumerable<ChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            ReceivedRounds.Add(messages.ToList());
            IEnumerable<AIContent> contents = _rounds.Count > 0 ? _rounds.Dequeue()() : [];
            foreach (AIContent content in contents)
            {
                yield return content;
                await Task.Yield();
            }
        }

        public Task AttachAsync(ChatSession session, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveStateAsync()
        {
            SaveStateCalls++;
            return Task.CompletedTask;
        }

        public IReadOnlyList<ChatMessage> GetHistory() => [];

        public Task<EAgentMode> GetModeAsync() => Task.FromResult(EAgentMode.Execute);

        public Task SetModeAsync(EAgentMode mode) => Task.CompletedTask;

        public Task<IReadOnlyList<TodoSnapshot>> GetTodosAsync() =>
            Task.FromResult<IReadOnlyList<TodoSnapshot>>([]);

        public Task<bool> TryInjectAsync(IEnumerable<ChatMessage> messages) => Task.FromResult(false);

        public Task<IReadOnlyCollection<ChatMessage>> CancelInjectionsAsync(IReadOnlyCollection<ChatMessage> messages) =>
            Task.FromResult<IReadOnlyCollection<ChatMessage>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// 把假响应按流式喂出去：写记忆压缩走的是流式（请求体的 stream / stream_options 也在缓存键里，
    /// 非流式那一发网关认不出是同一段前缀，见 <c>HistoryHandoff.SendAsync</c>）
    /// </summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> AsUpdates(Task<ChatResponse> response)
    {
        foreach (ChatResponseUpdate update in (await response.ConfigureAwait(false)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    /// <summary>捕获它收到的全部消息,回一条固定回复(交接文档那一发用)</summary>
    private sealed class CapturingChatClient(string reply, UsageDetails? usage = null) : IChatClient
    {
        public List<ChatMessage> Seen { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Seen.AddRange(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { Usage = usage });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            AsUpdates(GetResponseAsync(messages, options, cancellationToken));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>请求挂起直到 <see cref="Release"/>:用来把压缩钉在"进行中"状态</summary>
    private sealed class GatedChatClient(string reply) : IChatClient
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            // 与真客户端一样认取消：压缩要停得下来，靠的就是这个令牌真的传到了请求上
            await _gate.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            AsUpdates(GetResponseAsync(messages, options, cancellationToken));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>客户端内部超时包装的 OCE:压缩不该把它冒到命令管线</summary>
    private sealed class OceChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new OperationCanceledException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            AsUpdates(GetResponseAsync(messages, options, cancellationToken));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
