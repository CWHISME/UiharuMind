/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.CrossProcess;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Net;
using UiharuMind.Core.AI.Usage;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Core.AI.Net.Errors;

namespace UiharuMind.Core.AI.Execution;

/// <summary>
/// 驱动一轮对话：发送 → 流式装配 → 审批回环 → 取消收尾 → 交接文档 → 存档。
///
/// 它把<see cref="ICharacterRunner"/>（装配好的可运行体）跑起来，并负责这一轮的历史自洽性。
/// 界面与无头执行（定时任务）跑的是同一份编排，差异只有两处：渲染落点
/// （<see cref="ITurnSink"/>，无头传 null）与审批回应的取得方式（<see cref="ApprovalResolver"/>）。
///
/// 一个实例服务一个调用方、跨轮存活（token 账本是跨轮累计的），会话与执行者逐轮传入。
/// </summary>
public sealed partial class TurnDriver : IDisposable
{
    /// <summary>少于这个数压了也没意义</summary>
    private const int MinMessagesToCompact = 4;

    /// <summary>
    /// 本轮「还没落盘」的流式内容缓冲（可落盘文本，按到达顺序）。
    ///
    /// 取消/失败收尾用它与历史比对、削掉已落盘前缀后落盘——思考与正文一起补，
    /// 形状与正常完成时的消息逐案一致（见 <see cref="InterruptedStreamSaver"/>）。
    /// 原来从渲染落点（<c>ITurnSink.TakeStreamingText</c>）取正文：思考没有出口、
    /// 无头轮次没有落点，两条路都丢。<b>只在 <see cref="StreamRestartContent"/> 时清空</b>：
    /// 落盘信号（<see cref="MessageBoundaryContent"/>）实测迟于下一次调用首条内容，
    /// 拿它清会把下一发刚流出的首段误删；重复靠收尾时的内容级去重兜底。
    /// </summary>
    private readonly object _pendingGate = new();
    private readonly List<AIContent> _pendingSegment = new();

    /// <summary>
    /// 还活着的实例。退出收尾要给每个仍在跑的轮次补上取消结果，而调用方可能是页面、
    /// 可能是快速对话窗口、也可能是定时任务——没有一个统一的宿主可以遍历，索引记在这里。
    /// </summary>
    private static readonly List<TurnDriver> _liveDrivers = new();

    // 轮次 id：每个 RunAsync 一个，经 AsyncLocal 向下流入工具调用。工具 chatsession.compact 读它
    // 给预约打上「哪一轮」的标记，轮末只消费自己这一轮的——同一会话两轮重叠时不串台。
    // AsyncLocal 的值从父流向下可见、但不向调用方回流：这里只需工具读、轮末用局部变量比对。
    private static readonly AsyncLocal<long> _activeTurnId = new();
    private static long _nextTurnId;
    internal static long CurrentTurnId => _activeTurnId.Value;

    private static bool _usageKeysLogged; //附加计数的键名各家不同,只需认一次

    private readonly ITurnSink? _sink;
    private ITurnSink? _turnSink; //本轮的实际落点:自己的 sink 加上挂在这个会话上的观察者
    private readonly TurnUsageLedger _usage;
    private readonly Action<TurnNotice>? _notify;
    private readonly string? _unansweredResultText; //审批未决收口的结果正文,null 用默认口径

    private CancellationTokenSource? _runCancellation;
    private ChatSession? _activeSession; //本轮的会话,退出收尾要靠它
    private DateTimeOffset? _turnStartedAt; //本轮的起跑时刻,退出收尾（另一线程）用它当时间阑门
    private int _settled; //本轮是否已经收过尾:退出收尾与运行循环的取消收尾可能并发
    private bool _isRunning;
    private volatile ETurnBusy _busy;
    private volatile string? _compactingSessionId; //正在整理交接文档的会话,列表侧据此显示运行中

    /// <summary>
    /// 整理交接文档那一发自己的取消源。
    ///
    /// 必须自备：压缩跑在轮次之外（<see cref="RunAsync"/> 的 finally 里已经把
    /// <see cref="_runCancellation"/> 清掉了），共用那一个的话停止按钮在压缩期间是空按。
    /// 与它同样不显式释放——这个源既没有计时器也没有注册，交给 GC；显式 Dispose 反而会与
    /// 并发的 <see cref="Cancel"/> 抢出 ObjectDisposedException。
    /// </summary>
    private CancellationTokenSource? _compactCancellation;

    private bool _ratioLogged; //占用比值每轮至多记一条,见 LogUsageRatio

    /// <summary>
    /// 上一轮是不是被<b>取消</b>收的尾（用户点停止、外部 <see cref="CancelSession"/>、墙钟超时）。
    ///
    /// 调用方自己那个令牌回答不了这件事：<see cref="CancelSession"/> 取消的是本实例内部
    /// 那个链接源，外层令牌一动不动，于是一轮被停掉的子代理在派活者看来是「正常跑完」——
    /// 报告里不说明它被中止，主代理会把没干完的活当成干完了，然后接着往下派（实机踩到）。
    /// </summary>
    public bool WasCancelled { get; private set; }

    /// <summary>
    /// 这一轮是否撞上了退化（两道闸：跨服务调用的 <see cref="ToolCallLoopException"/> 与
    /// 单条流内字符复读的 <see cref="RepetitionLoopException"/>）并由失败路径收尾。
    /// 子代理据此换一条路继续原任务，而不是把整次委派判死。
    /// </summary>
    public bool WasLoopDetected { get; private set; }

    /// <summary>本轮是否正在跑</summary>
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 这一轮卡在什么具名的事情上（界面据此提示，避免看起来像卡住）。
    /// 驱动这一层只会是 <see cref="ETurnBusy.Compacting"/>；执行者内部的等待由 <c>ICharacterRunner.Busy</c> 说，
    /// 两者由渲染方合并成一处提示。
    /// </summary>
    public ETurnBusy Busy
    {
        get => _busy;
        private set
        {
            if (_busy == value) return;
            _busy = value;
            StateChanged?.Invoke();
        }
    }

    /// <summary><see cref="IsRunning"/> 或 <see cref="Busy"/> 变化</summary>
    public event Action? StateChanged;

    /// <param name="sink">渲染落点；无头执行传 null</param>
    /// <param name="usage">token 账本，跨轮累计。交接的水位判定读它，调用方也用它显示占用</param>
    /// <param name="notify">生命周期通知；不关心传 null</param>
    /// <param name="unansweredResultText">审批未决收口的结果正文；null 用默认「无人回应」口径</param>
    public TurnDriver(ITurnSink? sink, TurnUsageLedger usage, Action<TurnNotice>? notify = null,
        string? unansweredResultText = null)
    {
        _sink = sink;
        _usage = usage;
        _notify = notify;
        _unansweredResultText = unansweredResultText;
        lock (_liveDrivers) _liveDrivers.Add(this);
    }

    /// <summary>
    /// 跑一轮。
    ///
    /// 调用前会话必须已经创建并挂接好执行者——本方法不做会话装配，
    /// 因为「新建会话」牵扯标题、列表、面板一整套界面动作，那属于调用方。
    /// </summary>
    /// <param name="session">本轮的会话</param>
    /// <param name="runner">该会话的执行者（必须是已 <c>AttachAsync</c> 到 <paramref name="session"/> 的那一个）</param>
    /// <param name="userMessage">
    /// 用户消息（已装配好附件与技能正文）。
    ///
    /// <b>可以为 null</b>：那是一轮<b>唤醒轮</b>——后台子代理跑完、后续报告已经落进本会话历史，
    /// 由它驱动模型去处理那份结论。此时没有用户消息可言，<b>不伪造一条</b>：历史里
    /// 「用户说过什么」是要较真的（插话都专门做了 <c>UserMessageContent.IsInterjection</c> 去区分）。
    /// 模型这一轮看到的输入就是已经在历史里的那条报告。见 ADR 0025。
    /// </param>
    /// <param name="resolver">审批回应的取得方式；传 null 表示不进入审批轮次</param>
    /// <param name="externalCancellation">
    /// 外层的取消令牌，与本轮自己的取消源<b>串起来</b>。
    ///
    /// 子代理那一轮必须传：它跑在派活者的一次工具调用<b>里面</b>，用户在派活者窗口点停止时
    /// 取消的是派活者那一轮的令牌。不串的话子代理照跑不误，表现是"主会话的停止按钮没效果，
    /// 得去子会话窗口再点一次"。定时任务的无头轮次同理。
    /// </param>
    /// <param name="attended">
    /// 这一轮<b>有没有人能回应审批</b>。为空时回落到「有没有渲染落点」。
    ///
    /// 必须能单独指定，不能一律从 <c>sink</c> 推：<b>唤醒轮</b>刻意无头驱动（sink 为 null），
    /// 但它的审批由派活者自己的窗口接（<c>WakeApprovalHosts</c>）——按 sink 推就会把
    /// <b>共享的</b>执行者标成「没人看着」，于是这一轮里派出的子代理连审批通道都不建，
    /// 第一次要审批就当场封口结束（实机踩到）。反过来，定时任务的无头轮次给的是
    /// 「一律拒绝」那份 resolver，它非空但背后没有人，所以也不能按 resolver 推。
    /// </param>
    /// <param name="owner">
    /// 这一轮是谁发起的（ADR 0115）。登记到运行态登记处，会话转空闲时随收场事件发出去——
    /// 唤醒循环靠它认「我自己那一轮跑完了」，不再靠时序猜
    /// </param>
    public async Task RunAsync(ChatSession session, ICharacterRunner runner, ChatMessage? userMessage,
        ApprovalResolver? resolver = null, CancellationToken externalCancellation = default,
        bool? attended = null, ETurnOwner owner = ETurnOwner.User)
    {
        // 输入消息按定义就是我们的:重新生成会把跑过一轮的原消息重新当输入送进来,
        // 而它此刻带着框架就地盖的 _attribution,不摘掉的话持久化会把它当注入消息滤掉
        if (userMessage != null) ChatMessageAnnotations.ClearAttribution(userMessage);

        // 同一档案开着两个实例时(ADR 0064):这份内存已旧,或这个会话正在别的实例里跑,就不开跑。
        // 在一切写盘之前拦下——失败路径的「补齐中断」此时写盘就是拿旧内容覆盖别人的。持到交接压缩结束
        using IDisposable? turnClaim = SessionManager.Instance.TryClaimTurn(session, out ETurnBlock block);
        if (turnClaim == null)
        {
            Log.Warning($"Turn refused for session '{session.SessionId}': {SessionManager.Describe(block)}.");
            _notify?.Invoke(new TurnNotice(ETurnNotice.Refused, block.ToString()));
            _notify?.Invoke(new TurnNotice(ETurnNotice.Ended));
            return;
        }

        IsRunning = true;
        WasCancelled = false;
        WasLoopDetected = false;
        _activeSession = session;
        // 「这一轮有没有用户参与」的唯一诚实判据就是有没有用户消息——唤醒轮的自激封顶据此清零
        if (userMessage != null) SessionWakeTurn.NoteUserTurn(session.SessionId);
        _usage.BeginTurn();
        _ratioLogged = false;
        // 「跟随全局」只维持到第一次开跑：这一轮实际用谁，就把名字定格下来。
        // 否则用户之后换个全局模型，这个会话的下一发跟着换窗口，整段前缀缓存白丢
        PinFollowingGlobalModel(session);
        runner.InputEstimate?.UseModel(session.ChatModelRunningData?.ModelName);
        _notify?.Invoke(new TurnNotice(ETurnNotice.Started)); //本轮实际使用的模型此刻可解析
        _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
        CancellationToken cancellationToken = _runCancellation.Token;

        // 只在轮内订阅:MemoryContextProvider 够不着 sink,而会话是长命的——
        // 常驻订阅会让切走的会话把卡片插进当前会话的界面里
        void OnKnowledgeRetrieved(string snippets) =>
            _notify?.Invoke(new TurnNotice(ETurnNotice.KnowledgeRetrieved, snippets));

        session.KnowledgeRetrieved += OnKnowledgeRetrieved;
        // 把本轮的审批通道交给执行者:子代理会在一次工具调用内部跑自己的轮次,
        // 它产出的审批请求要冒到同一个回应口(见 ADR 0021)
        // 没有渲染落点就是没人看着(定时任务走的正是这一条)
        runner.SetTurnContext(resolver, attended ?? _sink != null);
        //本轮没等到结果的工具调用该按什么口径收:默认「用户停止」,撞失败时改成失败口径
        string interruptionNote = ToolCallCancellation.ResultText;
        // 思考统计只盖本轮新增的那一段:起点在轮首记下,计时器与内容流同寿,成功与失败两条路共用。
        // 界面侧在 Persisted 通知里还会按显示计时覆盖一次(显示值更准),这里是子代理/定时任务等
        // 无界面轮次的兜底,兼界面配对失败时的回填——只写缺统计的消息,已有值的不碰
        int historyBefore = session.History.Count;
        ThinkingStatsRecorder thinkingStats = new();
        // 本轮已盖过章的消息数（含轮内各服务调用边界上那几次）：轮末落盘看它——
        // 轮内只写内存不写文件（JSONL 追加写改不了已落盘的行，全量重写每调用一次的成本与会话长度有关），
        // 轮末统一 Save 一次；若轮末新增为 0 但轮内盖过，同样要 Save，否则文件永远拿不到那几章。
        int stampedThisTurn = 0;
        GeneratedImageTally imageTally = new(); //生图按张计,不进 token 账本
        // 岔口的释放必须晚到 finally 里:收尾的 CloseSegment/StopRunningToolCalls 与失败路径的
        // 落库都要经过它,拆早了自己的落点都收不到那几下
        LiveTurnStream.Scope? liveScope = null;
        // 登记处的那一份运行态必须<b>晚于</b> IsRunning 归零才撤(见 finally):两者反过来的话,
        // 中间那一瞬「登记处说闲着、本实例说在跑」——正等着交回报告的后台子代理会恰好在这一瞬
        // 写进历史,而界面把自己这一轮进行中的落盘当成重复渲染丢掉,那条报告就此不上屏
        IDisposable? runScope = null;
        // 本轮盖在会话上的起跑时刻。收尾只清自己盖的那个（同一会话两轮重叠时，
        // 先结束的那一轮不许抹掉后开那轮的标记）
        DateTimeOffset? turnStartedAt = null;
        // 本轮 id：向下流入工具调用,给 chatsession.compact 的预约打身份;轮末只消费自己这一轮的。
        // 子代理在自己的工具调用里跑独立轮次，会盖成它自己的 id，退出后本流仍见父轮的值（AsyncLocal 不回流）。
        long turnId = Interlocked.Increment(ref _nextTurnId);
        bool turnFailed = false; //整轮失败/取消时丢弃本轮预约：停了就不该再发一次压缩请求
        try
        {
            _activeTurnId.Value = turnId;
            // 唤醒轮没有输入消息:模型这一轮读的是已经落在历史里的那条后续报告
            List<ChatMessage>? nextMessages = userMessage == null ? new() : new() { userMessage };
            bool firstRound = true; //唤醒轮首轮输入为空,不能被 Count > 0 挡在循环外

            // 跨服务调用的退化循环看门狗,与轮次同寿（审批往返之间也不复位）：
            // 单条流内的字符级复读由 LazyChatClient 的 RepetitionLoopWatch 管,这个抓的是
            // 「思考→调工具→又是一模一样的思考→又调同一把工具」这种跨迭代重放。
            ToolCallLoopWatch toolLoopWatch = new(session.ChatModelRunningData?.ModelName);

            // 登记运行态,直到本轮彻底结束:切走这个会话之后它仍在跑,界面靠这个标记
            // 在列表与导航栏上把它显示出来,删除与清空历史也据此拦下
            runScope = SessionManager.Instance.Running.BeginRun(session.SessionId, owner);

            // 本轮的内容流从这里分岔:自己的落点之外,打开着这个会话的窗口也挂在上面。
            // 子代理那一轮的落点只攒报告(见 Tools.SubAgentTurnSink),
            // 没有这个岔口,子会话窗口就只能等落盘,工具结果要晚整整一次模型调用才出现
            liveScope = session.LiveTurn.BeginTurn(_sink);
            _turnSink = liveScope.Sink;
            // 本轮的输入是这条流的第一项:观察别人这一轮的窗口(子会话窗口)据此在正确位置
            // 画出提问,而不是等落盘后补在已经流出来的回复后面。驱动者自己那一格发送时已经
            // 画过同一个实例,由它按引用去重
            if (userMessage != null) _turnSink.Apply(new UserMessageContent(userMessage));

            // MCP 连接的租约:这一轮期间该工作区的连接不会被空闲回收。
            // 子进程是进程级共享资源,而「有没有一轮正在跑」是它是否在被占用的唯一诚实答案——
            // 按「会话切走就断」实现会掐掉正在后台跑的那一轮(定时任务的无头轮次也走这里)
            using IDisposable mcpLease = McpManager.Instance.AcquireLease(GroupChatSessions.WorkspaceOf(session));

            // 开跑就算一次活动:刷新 UpdatedAt,让会话此刻就浮到列表顶部。
            // 否则要等一轮跑完(历史落盘才更新时间戳),界面上是回复结束后突然跳位
            session.SaveMeta();
            // 给本轮的请求消息盖上时间:框架交给持久化的是丢了时间戳的副本,
            // 而落盘发生在一轮跑完之后(见 ChatSession.TurnStartedAt)
            session.TurnStartedAt = DateTimeOffset.Now;
            // 外驱观察窗的计时起点:与请求消息共用同一时刻,但轮内不清(那一个是每次落盘都要消费的一次性凭据),
            // 轮末才清,见 finally
            turnStartedAt = session.CurrentRunStartedAt = session.TurnStartedAt;
            _turnStartedAt = turnStartedAt;
            // 新的一轮：上一次的收尾标记作废（驱动者跨轮存活）
            Interlocked.Exchange(ref _settled, 0);

            while (firstRound || nextMessages is { Count: > 0 })
            {
                firstRound = false;
                List<ToolApprovalRequestContent> roundRequests = new();
                // 零字思考段（加密思考）没有第一个思考增量可依，起点只能取调用发出的时刻
                thinkingStats.NoteCallStarted();
                // 请求级记账：发出时刻与模型身份此刻定格，终态（成功收口 / 失败出口）才写一行
                UsageCallTracker usageCall = BeginUsageCall(session);
                try
                {
                    // 重发计数口随请求上下文下传（断线退避、max_tokens 自愈都算）
                    using (LlmRequestScope.Push(LlmRequestScope.Current with
                           {
                               RetryTally = usageCall.Retries,
                               ServedModel = usageCall.ServedModel,
                           }))
                    {
                        await foreach (AIContent content in runner.RunAsync(nextMessages, cancellationToken))
                        {
                            // 退化循环看门狗:跨服务调用攒思考+工具签名,认出整段重放就抛,
                            // 由本方法末尾的 catch 统一收口(与 RepetitionLoopException 同款)
                            toolLoopWatch.Observe(content);
                            // 调用边界：工具结果落进流里，下一次调用从这里起算（首帧重新等）。
                            // 不用 MessageBoundaryContent：它是落盘时补发的，实测可能晚于下一次调用的首条内容
                            // 也不能把重发标记当首帧：它在重发刚起步时就到，算出来的首字耗时是假的
                            if (content is FunctionResultContent)
                                usageCall.NoteCallBoundary();
                            else if (content is not (UsageContent or StreamRestartContent or ServiceCallStartedContent))
                                usageCall.NoteFirstToken(); //首帧（控制信令不算首帧，每次调用只认第一次）
                            if (content is ToolApprovalRequestContent request) roundRequests.Add(request);
                            // 这一发整段重来了：它带出来的审批请求跟着作废，界面那张卡也已经被摘掉，
                            // 留着等回应就是等一张点不到的卡；流式缓冲同样作废——重发的内容是
                            // 连着流进来的，不摘掉的话收尾会把作废那半截跟新发的一起落盘
                            if (content is StreamRestartContent)
                            {
                                lock (_pendingGate) _pendingSegment.Clear();
                                roundRequests.Clear();
                            }
                            else if (InterruptedStreamSaver.IsPersistableText(content))
                            {
                                // 攒「还没落盘」的文本：思考（TextReasoningContent）与正文（TextContent）
                                // 一起留，停止时才能按原样补进历史，不再只补正文
                                lock (_pendingGate) _pendingSegment.Add(content);
                            }
                            if (content is UsageContent usage)
                            {
                                // 先校准再记账:水位刻度要按下一发实际用的系数换算。旁路请求(写交接)不校准,它与常规请求不同形
                                Calibrate(session, runner, usage.Details);
                                RecordUsage(session, runner, usage.Details);
                                // 一次服务调用一行：攒到终态再落（中途断流时最后一份要并进失败行）
                                usageCall.NoteUsage(usage.Details);
                            }

                            if (imageTally.Observe(content) is > 0 and int generated)
                                RecordGeneratedImages(session, generated);
                            _turnSink?.Apply(content);
                            thinkingStats.NoteContent(content);
                            // 一次服务调用到此为止、它的请求与响应已落盘（提供器先落盘才放边界）：就地把这一段的
                            // 统计盖进内存历史——中途打开这个会话的窗口读到的就是已落盘那几段的真实耗时，
                            // 不必等到轮末。只写内存不写文件，轮末统一 Save；计时器自带分段游标，多次盖不重摊。
                            if (content is MessageBoundaryContent)
                            {
                                stampedThisTurn += StampThinkingStatsInMemory(session, thinkingStats, historyBefore);
                            }
                        }
                    }

                    // 流正常收完 = 这次服务调用成功收口
                    usageCall.Complete();
                }
                catch (OperationCanceledException e)
                {
                    // 用户点停止时本轮 token 会被取消;若不是它取消的 OCE(读超时/连接被掐),
                    // 之前会被当成用户停止静默吞掉,连一条日志都没有。这里留个痕迹便于查证。
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        Log.Warning($"Turn interrupted by unexpected cancellation: {e.GetType().Name}: {e.Message}");
                    }

                    // 用户主动停止：ok=0、error_kind='cancel'，不计错误率；已收到的量并进这一行
                    usageCall.Fail(UsageErrorKinds.Cancel, e);
                    WasCancelled = true;
                    SettleInterruptedTurn(session, interruptionNote, turnStartedAt);
                    break;
                }

                _turnSink?.CloseSegment();
                thinkingStats.NoteSegmentClosed();
                _notify?.Invoke(new TurnNotice(ETurnNotice.RoundCompleted));

                if (roundRequests.Count == 0) break;

                // 有审批请求但没有回应口(无头执行传 null):调用已经发出去,审批请求在轮次
                // 结束前始终没人回应,函数根本没执行。不补上结果,历史里就留一条孤儿 tool_call
                // (与 SubAgentTool 审批未决补写同一口径)
                if (resolver == null)
                {
                    CloseUnansweredApprovals(session);
                    break;
                }

                // 审批往返:等待回应,回应作为下一轮输入。
                // 这段等待要单独登记:会话切走后审批卡片跟着看不见了,那一轮就静静挂在这里,
                // 只有把它与「在跑」区分开,列表与导航栏才能提示用户回来处理
                using (SessionManager.Instance.Running.BeginApprovalWait(session.SessionId))
                {
                    nextMessages = (await resolver(roundRequests)).ToList();
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    // 审批等待期间被取消:resolver 拿到的不是取消异常而是「拒绝」回应,正常返回,
                    // 于是这一轮看起来是正常结束——但那次调用已经落盘、结果永远不会来。
                    // 不补上就留孤儿 tool_call(严格服务端直接 400)。停完还能接着续,
                    // 所以按「用户停止」口径补,与取消分支同款
                    WasCancelled = true;
                    SettleInterruptedTurn(session, interruptionNote, turnStartedAt);
                    break;
                }

                // 被拒的调用不用我们补结果:框架拿到拒绝回应,下一轮开头就地写一条
                // 「Tool call invocation rejected」并随本轮落盘。再补一条就是同一调用两条结果,
                // 严格服务端整条请求 400(ADR 0032 修订)。
                // 回应口一条都没给(无头审批被拒到上限就收口)时没有下一轮,那批调用只能在这里按未决收
                if (nextMessages.Count == 0)
                {
                    CloseUnansweredApprovals(session);
                }
            }

            await runner.SaveStateAsync();
            stampedThisTurn += StampThinkingStatsInMemory(session, thinkingStats, historyBefore);
            if (stampedThisTurn > 0) session.Save();
            _notify?.Invoke(new TurnNotice(ETurnNotice.Persisted));
        }
        catch (Exception e)
        {
            turnFailed = true; //整轮失败：本轮的压缩预约作废,不带着失败去发一次压缩请求
            // 服务端拒 max_tokens(400):配置已在请求层自愈并重发过一次(LazyChatClient),
            // 到这里要么是重发仍被拒、要么是本地模型无从修。属可预期故障,降为 Warning;
            // 界面失败提示照发,不静默。
            // 上游安全检查拒绝同理:请求层已原样重发过一次,到这里是重发仍被拒——
            // 它同样是上游的状态而不是我们的毛病,整段堆栈留在 Error 里只会把真问题埋掉
            ETurnNotice failureKind = ETurnNotice.Failed;
            if (MaxTokensErrorHandler.IsMaxTokensError(e))
                Log.Warning($"Agent turn failed: max_tokens rejected by the server. {e.Message}");
            else if (SafetyCheckErrorHandler.IsSafetyCheckFailure(e))
            {
                failureKind = ETurnNotice.ProviderRejected;
                Log.Warning($"Agent turn failed: upstream safety check rejected the request. {e.Message}");
            }
            else if (e is ToolCallLoopException or RepetitionLoopException)
            {
                // 两道退化闸都是可预期的模型空转,不是系统故障。子代理读到这个标记会换路继续,
                // 主线对话仍按失败收口——两种调用方共用这一个信号,行为差异留给调用方决定
                WasLoopDetected = true;
                Log.Warning($"Agent turn failed: degeneration detected ({e.GetType().Name}). {e.Message}");
            }
            else
                Log.Error($"Agent turn failed: {e}");
            // 失败与取消在历史上是同一种残局:那条工具结果永远不会来,半截回复也没人落盘。
            // 框架在失败路径上补的只有请求消息(见 SessionChatHistoryProvider.InvokedCoreAsync),
            // 响应侧它拿不到——不在这里收,重开会话就是一次没有结果的调用加一段消失的回复
            interruptionNote = ToolCallCancellation.FailureResultText;
            // 整轮级失败：在途那一次调用的量并进它自己那行；没有在途调用（两次调用之间失败）不补行
            FailUsageCall(UsageErrorKinds.Classify(e), e);
            SettleInterruptedTurn(session, interruptionNote, turnStartedAt);
            stampedThisTurn += StampThinkingStatsInMemory(session, thinkingStats, historyBefore);
            if (stampedThisTurn > 0) session.Save();
            _notify?.Invoke(new TurnNotice(failureKind, e.Message));
        }
        finally
        {
            session.KnowledgeRetrieved -= OnKnowledgeRetrieved;
            // 摘掉本轮的审批通道:执行者跨轮次复用,留着会让下一轮的子代理把请求
            // 送进一个已经没人守的回应口
            runner.SetTurnContext(null, false);
            _turnSink?.CloseSegment();
            // 中途停止(或出错)时那条工具结果永远不会来,卡片会一直转圈。放在收尾里而不是取消分支里:
            // 出错路径同样收不到结果,而正常结束时本就没有还在跑的调用,这里是空操作。
            // 不做本地化:补写进历史的是同一句英文,重开会话时卡片显示的就是它,两边措辞得一致
            _turnSink?.StopRunningToolCalls(interruptionNote);
            liveScope?.Dispose(); //岔口随本轮消失,观察者的订阅仍挂在会话上等下一轮
            _turnSink = null;
            // 流式缓冲随本轮清空:驱动者跨轮存活,不清的话下一轮的收尾会拿到上一轮的残留
            lock (_pendingGate) _pendingSegment.Clear();
            IsRunning = false;
            _runCancellation = null;
            _activeSession = null;
            _activeUsageCall = null; //在途调用的引用不跨轮留存
            // 轮次标记随轮末清除,下一轮起跑重盖。只清自己盖的那个：同一会话两轮重叠是允许的
            // （见 LiveTurnStream），先结束的那一轮不许把后开那轮刚盖的标记抹成 null——
            // 抹了之后取消收尾的 TrimPersistedPrefix 就退化成「不限轮次」扫描了
            if (session.CurrentRunStartedAt == turnStartedAt) session.CurrentRunStartedAt = null;
            _notify?.Invoke(new TurnNotice(ETurnNotice.Ended));
            runScope?.Dispose(); //收尾的最后一步,见上面声明处
        }

        // 压缩放在轮次之间,不放在请求路径上:写交接文档本身要发一次请求,
        // 塞进本轮会让用户多等一次完整往返。
        // 轮内经 chatsession.compact 预约的压缩在这里兑现——预约只能落在轮末这个安全点,
        // 当场压会与本轮正在写的历史打架(见 ChatSession.RequestCompaction)。
        // 取走时用本轮 id：同一会话两轮重叠时,先结束的一轮不会误取另一轮的预约。
        // 取消/失败的轮次把预约丢弃（取走但不兑现）：用户都按停了,不该再发一次压缩请求。
        bool hasRequest = session.TryTakeCompactionRequest(turnId, out string? compactionNote);
        bool forcedByRequest = hasRequest && !WasCancelled && !turnFailed && !externalCancellation.IsCancellationRequested;
        compactionNote = forcedByRequest ? compactionNote : null;
        try
        {
            await WriteHandoffAsync(session, runner, force: forcedByRequest, compactionNote);
        }
        catch (Exception e)
        {
            // 交接失败不能杀死整轮:本轮历史已经落盘,后继的总结与报告还在后面排着。
            // 交接只是丢了一次压缩机会,下次水位再到还会触发
            // max_tokens 被服务端拒(400)属可预期故障,降为 Warning,与主轮次同一口径
            if (MaxTokensErrorHandler.IsMaxTokensError(e))
                Log.Warning($"Context handoff (max_tokens rejected): session={session.SessionId}: {e.Message}");
            else
                Log.Error($"Context handoff failed: session={session.SessionId}: {e}");
        }
    }

    /// <summary>
    /// 手动触发交接（<c>/compact</c>）：任务的自然边界由人判断，在边界上压缩质量高得多
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="runner">该会话的执行者</param>
    /// <param name="extraInstructions">用户随命令附带的额外指示；为空表示没有</param>
    public async Task CompactAsync(ChatSession session, ICharacterRunner runner, string? extraInstructions = null)
    {
        // 交接文档要写进历史:与开跑同一道认领(ADR 0064),旧的或正在别的实例里跑的都不压
        using IDisposable? claim = SessionManager.Instance.TryClaimTurn(session, out ETurnBlock block);
        if (claim == null)
        {
            Log.Warning($"Compaction refused for session '{session.SessionId}': {SessionManager.Describe(block)}.");
            _notify?.Invoke(new TurnNotice(ETurnNotice.Refused, block.ToString()));
            return;
        }

        await WriteHandoffAsync(session, runner, force: true, extraInstructions);
    }

    /// <summary>
    /// 手动清空记忆（<c>/clear</c>）：不带总结的记忆压缩。往历史末尾追加一条「记忆已清理」提示，
    /// 供给窗口从它开始——之前的内容模型不可见，但历史文件与界面渲染原样保留（与交接同一套机制）。
    /// 清理前的历史复用转录导出（与记忆压缩同一份文件），路径写进提示卡供日后回查。
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="runner">该会话的执行者</param>
    public async Task ClearAsync(ChatSession session, ICharacterRunner runner)
    {
        // 提示要写进历史:与开跑同一道认领,旧的或正在别的实例里跑的都不清
        using IDisposable? claim = SessionManager.Instance.TryClaimTurn(session, out ETurnBlock block);
        if (claim == null)
        {
            Log.Warning($"Clear refused for session '{session.SessionId}': {SessionManager.Describe(block)}.");
            _notify?.Invoke(new TurnNotice(ETurnNotice.Refused, block.ToString()));
            return;
        }

        if (session.History.Count == 0)
        {
            // 没有可清的内容;明说而不是静默无操作
            _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffNothingToCompact));
            return;
        }

        // 与记忆压缩同一份转录:历史 jsonl 仍是唯一真源,这份是给模型回查的派生视图
        string? transcriptPath = HistoryTranscript.TrySave(session, runner.ChatOptions?.Tools);
        ChatMessage message = HistoryHandoff.CreateClearNote(HistoryHandoff.ComposeClearBody(transcriptPath));

        int before = session.History.AddReturningIndex(message);
        session.SaveAppended(before);
        ForgetSupersededEstimate(runner);
        _usage.ResetOccupancyAfterCompaction(session, EstimateOccupancyAfterCompaction(session, runner));
        session.SaveMeta(false);
        // 与压缩同一路通知:界面收占位卡(无挂时无操作)、补刷占用与卡片、滚动到底;卡片由落盘回放渲染
        _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffWritten, HistoryHandoff.NoteBody(message.Text)));
        _notify?.Invoke(new TurnNotice(ETurnNotice.ScrollToEnd));
    }

    /// <summary>
    /// 某会话此刻是否正在整理交接文档。压缩不是轮次、不进运行登记处，
    /// 但会话列表的"在跑"指示要显示它——单独挂一个查询
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>正在压缩返回 true</returns>
    public static bool IsCompacting(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;

        TurnDriver[] drivers;
        lock (_liveDrivers) drivers = _liveDrivers.ToArray();
        foreach (TurnDriver driver in drivers)
        {
            if (driver._compactingSessionId == sessionId) return true;
        }

        return false;
    }

    /// <summary>
    /// 请求停止本轮。只取消，补写取消结果由运行循环自己在取消分支里做；
    /// 进程即将消失的场合用 <see cref="SettleForShutdown"/>。
    ///
    /// 轮末的压缩也要停得下来：那时 <see cref="_runCancellation"/> 已经清空，
    /// 而用户看到的仍是"正在进行记忆压缩…"——不连带停它，停止按钮在那几秒里是骗人的。
    /// </summary>
    public void Cancel()
    {
        _runCancellation?.Cancel();
        _compactCancellation?.Cancel();
    }

    /// <summary>
    /// 退出收尾：取消本实例正在跑的那一轮并<b>当场</b>补上取消结果。
    ///
    /// 不能只取消了事——进程马上就没了，运行循环等不到观察取消的那一刻，
    /// 历史里会留下没有配对结果的 tool_call，下次打开这个会话直接 400。
    /// 重复调用安全：补写只针对没配对的调用，正文只取还在流的那一段，第二次两者都为空。
    /// </summary>
    public void SettleForShutdown()
    {
        if (!IsRunning) return;
        //请求级用量先落：退出时进程马上就没了，等 OCE 冒到 catch 里再入队就晚了
        //（那一拍在别的线程上，且可能晚于账本的关队）。终态只写一次，那边晚到的 Fail 会因为已结清而空转
        _activeUsageCall?.Fail(UsageErrorKinds.Cancel);
        _runCancellation?.Cancel();
        if (_activeSession is { } session) SettleInterruptedTurn(session, ToolCallCancellation.ResultText, _turnStartedAt);
    }

    /// <summary>
    /// 取消某个会话正在跑的那一轮，<b>不管是谁在驱动它</b>。
    ///
    /// 存在的理由是<b>外驱</b>：子会话的窗口、正在跑的定时任务会话，界面壳自己的
    /// <see cref="Cancel"/> 对它们无效（那一轮不是它开的）。而"停止"按钮既然显示出来了，
    /// 就必须真能停——否则是一个骗人的按钮。
    ///
    /// 取消之后的收尾照旧走 <c>SettleInterruptedTurn</c>：历史被补上取消结果封口，
    /// 所以停完还能接着续（见 ADR 0021）。
    ///
    /// 认两种归属：这一轮（<see cref="_activeSession"/>）与轮末的压缩（<see cref="_compactingSessionId"/>）。
    /// 后者不算轮次、<c>_activeSession</c> 已归零，只认前者的话，别的窗口/实例停不掉正在压的那份。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>真的取消了至少一轮返回 true</returns>
    public static bool CancelSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;

        TurnDriver[] drivers;
        lock (_liveDrivers) drivers = _liveDrivers.ToArray();

        bool cancelled = false;
        foreach (TurnDriver driver in drivers)
        {
            if (driver._activeSession?.SessionId != sessionId && driver._compactingSessionId != sessionId) continue;
            driver.Cancel();
            cancelled = true;
        }

        return cancelled;
    }

    /// <summary>
    /// 给所有还在跑的轮次补上取消结果（退出时调用）
    /// </summary>
    public static void SettleAllForShutdown()
    {
        TurnDriver[] drivers;
        lock (_liveDrivers) drivers = _liveDrivers.ToArray();
        foreach (TurnDriver driver in drivers)
        {
            try
            {
                driver.SettleForShutdown();
            }
            catch (Exception e)
            {
                //退出路径上一个会话收尾失败不能拖累其余会话
                Log.Warning($"Settle running turn on shutdown failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 弃用本实例：注销索引、取消正在跑的那一轮（不在这里补写，运行循环还活着）
    /// </summary>
    public void Dispose()
    {
        lock (_liveDrivers) _liveDrivers.Remove(this);
        _runCancellation?.Cancel();
    }

    /// <summary>
    /// 没钉过模型的会话，在本轮开头定格到「这一轮实际要用的那个」模型上并落盘。
    ///
    /// 必须先让全局落定，再定格。全局还没选过模型时，请求路径靠「候选为空」走进那支补选，
    /// 顺带把结果写回全局（<see cref="LazyChatClient"/> 的 <c>ResolveAsync</c>）。先定格就等于
    /// 把候选填上了，那支会整段跳过——模型照样被拉起、会话也确实在用它，可顶栏一直是空的，
    /// token 统计与水位也拿不到它的上下文上限。所以这里按请求路径同一条判据（<see cref="LazyChatClient.ServingModel"/>）
    /// 先补一枪，再把结果写进会话覆写。
    /// </summary>
    /// <param name="session">本轮要开跑的会话</param>
    private static void PinFollowingGlobalModel(ChatSession session)
    {
        if (session.HasSessionModelOverride) return;

        if (LlmManager.Instance.CurrentRunningModel == null) LlmManager.Instance.TryCheckModelRunning(false);
        session.PinModelIfFollowingGlobal(
            LazyChatClient.ServingModel(session.ChatModelRunningData, LlmManager.Instance.EffectiveGlobalModel));
    }

    /// <summary>
    /// 把本轮思考段的耗时写回历史（只写内存）。轮内每次服务调用落盘后调一次、轮末再调一次，
    /// 是否落文件由调用方按累计数决定——盖章本身永不打断一轮，异常只记日志：
    /// 统计丢了可以接受，轮次崩了不行。
    /// </summary>
    /// <param name="session">本轮的会话</param>
    /// <param name="recorder">本轮的思考计时器</param>
    /// <param name="fromIndex">本轮新增段在历史里的起始下标</param>
    /// <returns>这次写上统计的消息数（思考与工具合计）</returns>
    private static int StampThinkingStatsInMemory(ChatSession session, ThinkingStatsRecorder recorder, int fromIndex)
    {
        try
        {
            return recorder.Stamp(session.History, fromIndex);
        }
        catch (Exception e)
        {
            Log.Warning($"Stamp thinking stats failed: {e.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 账本记一次用量，并把增量写回会话本体——响应用量不随消息持久化，
    /// 累计值记在本体上，随轮末的历史保存一并落盘。
    /// </summary>
    /// <param name="session">当前会话</param>
    /// <param name="runner">本轮执行者，向它取我们自己那份估算</param>
    /// <param name="details">服务端报的这一次用量</param>
    private void RecordUsage(ChatSession session, ICharacterRunner runner, UsageDetails details)
    {
        // 前缀缓存到底有没有生效,只能看服务端报的这个数——推理不出来。
        // 键名先打出来认一次:各家不同,MEAI 映射后还会再改一次名
        if (!_usageKeysLogged && details.AdditionalCounts is { Count: > 0 } counts)
        {
            _usageKeysLogged = true;
            Log.Debug($"Usage additional counts: {string.Join(", ", counts.Select(x => $"{x.Key}={x.Value}"))}");
        }

        _usage.Record(details, session);
        Log.Debug($"Service call usage: input {_usage.LastInput}, cached {_usage.LastCachedInput}");
        SyncEstimate(runner);
        SessionManager.Instance.NotifyUsageReported(session.SessionId);
        LogUsageRatio(runner);
        _notify?.Invoke(new TurnNotice(ETurnNotice.UsageObserved));
    }

    /// <summary>
    /// 生图张数写回会话本体，与 token 累计同一条通知路：旁观的窗口与群成员面板据此刷新
    /// </summary>
    /// <param name="session">当前会话</param>
    /// <param name="count">新存下的张数</param>
    private void RecordGeneratedImages(ChatSession session, int count)
    {
        session.AccumulateGeneratedImages(count);
        SessionManager.Instance.NotifyUsageReported(session.SessionId);
        _notify?.Invoke(new TurnNotice(ETurnNotice.UsageObserved));
    }

    /// <summary>
    /// 报告占用与我们的估算之比越界时记一条。
    ///
    /// 两个方向都要能看见，而 <c>EffectiveInput</c> 取大之后差异就被吞掉了：偏低说明服务端少报
    /// （GLM 那次约 0.48），偏高说明我们的分词偏了——后者更该警惕，它会让交接文档一直提前触发、
    /// 用户白丢上下文，而屏幕上什么异常都没有。当初定位 GLM 靠的正是这个比值。
    /// 每轮至多一条：一轮十几次工具往返，每次都打就成了噪音。
    /// </summary>
    /// <param name="runner">本轮执行者</param>
    private void LogUsageRatio(ICharacterRunner runner)
    {
        if (_ratioLogged || _usage.LastInput <= 0 || _usage.EstimatedInput <= 0) return;
        // 历史估算为 0 的那一发(新会话、交接后的首发,框架跳过了压缩判定)只估了固定开销,比值必然虚高。
        // 曾因此把交接文档的体量误读成「固定开销被低估 2.7 倍」,与校准同一条规则跳过
        if (runner.InputEstimate is { LastHistory: <= 0 }) return;

        double ratio = _usage.LastInput / (double)_usage.EstimatedInput;
        if (ratio is >= 0.8 and <= 1.2) return;

        _ratioLogged = true;
        TurnInputEstimate? estimate = runner.InputEstimate;
        Log.Debug($"Usage ratio off: server {_usage.LastInput} / ours {_usage.EstimatedInput} = {ratio:0.00} " +
                  $"(fixed {estimate?.FixedOverhead ?? 0} + history {estimate?.LastHistory ?? 0}, " +
                  $"calibration {estimate?.Calibration ?? 1:0.00}); " +
                  (ratio < 1
                      ? "server under-reports (or our estimate reads high: handoff may fire early); effective usage falls back to ours"
                      : "our estimate reads low; effective usage follows the server"));
    }

    /// <summary>
    /// 收拾被打断的一轮（用户停止，或撞网络失败），让历史回到自洽状态。两件事：
    /// <list type="number">
    /// <item>给没等到结果的工具调用补上结果——否则历史里留着孤儿 tool_call，
    /// 严格的服务端（OpenAI、Anthropic）会直接 400，这个会话从此发不出话。</item>
    /// <item>把已经吐出来的半截回复写进历史——框架在失败路径上不落任何响应消息
    /// （<see cref="SessionChatHistoryProvider"/> 补回了请求消息，但响应侧它拿不到），
    /// 不补的话界面上留着半截回复、重开会话却没了，模型也不知道自己说过什么。</item>
    /// </list>
    ///
    /// <b>正文只取正在流的那一段</b>：本轮更早的段落已经由框架逐次服务调用各自落过盘，
    /// 再写一遍就会在会话里多出一句一模一样的话（切换会话回来才看得见）。
    /// </summary>
    /// <param name="session">当前会话</param>
    /// <param name="toolResultNote">补写给未完成工具调用的结果正文（停止与失败两种口径）</param>
    private void SettleInterruptedTurn(ChatSession session, string toolResultNote, DateTimeOffset? runStartedAt = null)
    {
        // 只收一次尾：退出收尾（另一线程）与运行循环的取消/失败收尾可以同时到，
        // 两边都去取正文字冲就会交出两份、还会同 callId 补两条结果
        if (Interlocked.Exchange(ref _settled, 1) == 1) return;
        // 先补工具结果再落正文:结果必须紧跟在它那条调用之后,顺序反了历史就对不上。
        // 框架已经把真正的结果落进去时这里是空操作——补写只针对没配对的调用
        ToolCallCancellation.CloseUnansweredAtTail(session, toolResultNote);

        // 取缓冲快照：退出收尾(SettleForShutdown)跑在别的线程上，消费循环可能还在往里写。
        // 原来的实现从渲染落点（<c>ITurnSink.TakeStreamingText</c>）取正文：
        // 思考没有出口、无头轮次没有落点，两条路都会丢；现在直接攒流里的原始内容
        List<AIContent> pending;
        lock (_pendingGate) pending = new List<AIContent>(_pendingSegment);
        if (pending.Count == 0) return;

        // 只写还没落盘的那截：缓冲按到达顺序攒整段内容，与历史比对削掉已落盘前缀——
        // 在这里实现不了「按服务调用边界清」（落盘信号实测迟到，清了会丢下一发的首段），
        // 所以真正把「已落盘」剥掉的是这一下，失错方向是「多写」而不是「少写」
        ChatMessage[] snapshot = session.History.Snapshot();
        // 本轮起点取自己盖的那个（退出收尾跑在别的线程上，会话字段可能已被后开的轮次重盖）
        List<AIContent>? contents = InterruptedStreamSaver.TrimContents(
            snapshot, runStartedAt ?? session.CurrentRunStartedAt, pending);
        if (contents == null || contents.Count == 0) return;

        ChatMessage assistant = session.CreateMessage(ChatRole.Assistant, contents);
        // 群成员照自己的格式给自己加 [名字]: 前缀（与正常路径 SessionChatHistoryProvider 同款）：
        // 取消补存也要剥，否则重开会话看到带前缀的发言，下一轮供给模型还会学得更起劲
        if (session.IsGroupMember)
        {
            if (GroupTranscript.StripOwnPrefix(assistant, GroupSceneSource.SpeakerNameOf(session),
                    CharacterManager.Instance.UserCharacterName))
            {
                Log.Debug($"Group member '{GroupSceneSource.SpeakerNameOf(session)}' self-added "
                          + "speaker prefix on the cancelled reply, stripped.");
            }
        }

        int before = session.History.AddReturningIndex(assistant);
        session.SaveAppended(before);
        //落库后由调用方把界面条目与消息配对(Persisted 通知),气泡因此照常拿到编辑/重试/分叉
    }

    /// <summary>
    /// 削掉这段文本里<b>本轮已经落盘</b>的那些内容，只留还没写进历史的那一截。
    /// 实现已迁到 <see cref="InterruptedStreamSaver.TrimPersistedPrefix"/>（历史链现在含思考），
    /// 这里保留同名转发以兼容既有测试与调用面。
    /// </summary>
    /// <param name="history">会话历史<b>快照</b></param>
    /// <param name="runStartedAt">本轮开始时刻</param>
    /// <param name="text">驱动侧交上来的投影文本</param>
    /// <returns>还没落盘的那截；全都落过盘则为 null</returns>
    internal static string? TrimPersistedPrefix(IReadOnlyList<ChatMessage> history, DateTimeOffset? runStartedAt,
        string text) => InterruptedStreamSaver.TrimPersistedPrefix(history, runStartedAt, text);


    /// <summary>
    /// 审批始终没人回应时按未决收口：补结果正文（无宿主的唤醒轮写专用正文，卡片据此解释原因）。
    /// 两处收尾（无回应口、回应为空）共用同一段。
    /// </summary>
    private void CloseUnansweredApprovals(ChatSession session)
    {
        ToolCallCancellation.CloseUnansweredAtTail(session,
            _unansweredResultText ?? ToolCallCancellation.ApprovalUnansweredResultText);
    }

    /// <summary>
    /// 交接文档落进历史之后，估算里记的还是被它替换掉的那段历史。下一次请求只有交接文档加一条用户消息，
    /// 框架见非 System 组不过一组就整段跳过压缩、不问触发条件，估算不会刷新——不清的话，
    /// 账本会把交接之前的大数当成那一次的占用，进度条、配色与「已折叠」一行都挂着旧值
    /// </summary>
    private void ForgetSupersededEstimate(ICharacterRunner runner)
    {
        if (runner.InputEstimate is not { } estimate) return;

        estimate.ForgetHistory();
        SyncEstimate(runner);
    }

    /// <summary>
    /// 按服务端报的输入校准，并记下这一次的实际比值。
    ///
    /// <b>每一发都记</b>：系数有死区，而且下界就是 1（只向上调，见 ADR 0009），所以「我们估高了」
    /// 永远不会体现在系数上——从前只在系数变化时打日志，估高一整段路都是无声的
    /// （图多的会话正是这样：图片按最贵口径计，服务端却按自己的单价计）。比值才是那条线索
    /// </summary>
    private static void Calibrate(ChatSession session, ICharacterRunner runner, UsageDetails details)
    {
        if (runner.InputEstimate is not { } estimate) return;

        double before = estimate.Calibration;
        long ours = estimate.Total;
        long reported = details.InputTokenCount ?? 0;
        estimate.Calibrate(session.ChatModelRunningData?.ModelName, reported);

        double ratio = ours > 0 && reported > 0 ? (double)reported / ours : 0;
        Log.Debug($"Usage calibration {before:0.00} -> {estimate.Calibration:0.00} " +
                  $"(server {reported} / ours {ours}, ratio {ratio:0.000})");

        // 估高没有哪一层会纠（系数下界是 1）：不在这里留痕，压缩提前、缓存提前断都查不出来。
        // 只在「高出一大截」时喊一声，且每个模型只喊一次——常态那点偏差（文本分词器偏低 1~3 成）
        // 由上面那行 Debug 带着比值就够了
        if (ratio is > 0 and < 0.6 && estimate.TakeHighInputWarning())
            Log.Warning($"Input estimate runs ~{1 / ratio:0.0}x high (server {reported} / ours {ours}); " +
                        "calibration cannot correct downward, so compaction may fire early.");
    }

    /// <summary>
    /// 把执行侧的估算同步进账本。估算本身照原样记（有效占用与比值日志要的是我们自己的数）；
    /// 压掉的那截与固定开销乘上校准系数——前者进原始占用、交接按它判，后者只用来画水位刻度，
    /// 都得是折叠与截断实际比对的口径，刻度才与它们动手的位置重合
    /// </summary>
    private void SyncEstimate(ICharacterRunner runner)
    {
        TurnInputEstimate? estimate = runner.InputEstimate;
        double scale = estimate?.Calibration ?? 1;
        _usage.EstimatedInput = estimate?.Total ?? 0;
        _usage.CompactedInput = (long)((estimate?.CompactedHistory ?? 0) * scale);
        _usage.FixedOverhead = (int)Math.Ceiling((estimate?.FixedOverhead ?? 0) * scale);
    }

    /// <summary>
    /// 压缩完成后的占用估算：从最后一份交接文档起的供给窗口 + 固定开销。
    ///
    /// 交接请求报的输入是压缩前的全量，不能拿它当压缩后占用；归零又会让面板显示成
    /// 「— / 上限」（像会话被清空）。这里按新的供给窗口自己估一遍——量级参考即可，
    /// 下一轮常规请求会由服务端报准数并覆写。
    /// </summary>
    private static long EstimateOccupancyAfterCompaction(ChatSession session, ICharacterRunner runner)
    {
        bool promptOnly = runner.ChatOptions?.Tools is not { Count: > 0 };
        // 盲模型那一发根本收不到图（降级层换成占位，见 InlineImageDegrading），这里跟着不算，
        // 否则交接后那一刻的占用会虚高，水位也可能跟着提前到
        bool seesImages = ServingModelFacts.SeesImages(session.ChatModelRunningData);
        // 图片按这一发模型的单价计，不套那个「最贵一家」的上界（见 ImageTokenPricing）
        ImageTokenPricing pricing = ImageTokenPricing.For(session.ChatModelRunningData?.ModelName);
        long tokens = 0;
        foreach (ChatMessage message in HistorySupply.From(session.History, promptOnly))
        {
            foreach (AIContent content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        tokens += LlmTokenizer.CountTokens(text.Text);
                        break;
                    case TextReasoningContent text:
                        tokens += LlmTokenizer.CountTokens(text.Text);
                        break;
                    case FunctionCallContent call when call.Arguments is { Count: > 0 } arguments:
                        tokens += LlmTokenizer.CountTokens(JsonSerializer.Serialize(arguments, ToolJson.Arguments));
                        break;
                    case FunctionResultContent result when result.Result is string text:
                        tokens += LlmTokenizer.CountTokens(text);
                        break;
                    case DataContent data when data.HasTopLevelMediaType("image"):
                        if (seesImages) tokens += pricing.Estimate(data.Data.Span);
                        break;
                }
            }
        }

        return tokens + (runner.InputEstimate?.FixedOverhead ?? 0);
    }

    /// <summary>
    /// 到水位就让当前模型写一份交接文档，之后的历史供给从它开始。
    ///
    /// 没写成时分两种口径：<b>手动</b>（<c>/compact</c>）必须报出来，否则用户点了没反应；
    /// <b>自动</b>则一声不吭——框架的截断仍挂着当兜底，最坏结果是回到「悄悄丢最旧的消息」，
    /// 而每轮再挂一张一模一样的错误卡只是噪音（见 <see cref="NotifyHandoffUnwritten"/>）。
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="runner">该会话的执行者</param>
    /// <param name="force">手动触发（<c>/compact</c>），跳过水位判定</param>
    /// <param name="extraInstructions">用户随命令附带的额外指示；为空表示没有</param>
    private async Task WriteHandoffAsync(ChatSession session, ICharacterRunner runner, bool force,
        string? extraInstructions = null)
    {
        // 本轮没拿到任何响应(撞限流、被停止)时不自动压缩:那一发交接请求多半也发不出去,
        // 白白再走一遍五次退避
        if (!force && _usage.TurnInput == 0) return;

        // 上限按「真正会发这一发的模型」算，而不是「会话钉着的那个名字」。两者不同时
        // （全局跑着 B、会话钉着没在跑的 A），钉着的那个 ContextLength 会落到本地兜底 8192——
        // 拿它定水位与篇幅上限，等于按一个根本不发请求的窗口在算：水位每轮都到，
        // 而请求实际发给的是 128k 的 B。判据与请求路径同一条，见 LazyChatClient.ServingModel。
        // 全局模型取 EffectiveGlobalModel：CurrentRunningModel 在「新启动还没选过模型」时为 null，
        // 而请求会拉起偏好模型并发给它——用 CurrentRunningModel 会得到 null，水位不更新、手动压缩直接报失败
        ModelRunningData? serving = LazyChatClient.ServingModel(
            session.ChatModelRunningData, LlmManager.Instance.EffectiveGlobalModel);
        // 会话自设上限压在这里而不是显示那一侧:交接判据读的就是 _usage.ContextLength,
        // 只改显示的话，用户调低上限后环会走到 90%，交接却永远不来
        if (serving != null)
            _usage.ContextLength = SessionContextBudget.Resolve(serving.ContextLength, session.ContextLengthOverride);

        // 收有效占用而不是报告占用:服务端的 usage 未必含工具定义,只信它的话
        // 在少报的服务端上这条水位永远不触发——三条里唯一能保住上下文的那条就此失效。见 ADR 0009。
        // 再加回被折叠压掉的那截:折叠把发出去的那份压回线下,只看有效占用的话交接会被它一直压住
        if (runner.InputEstimate != null) SyncEstimate(runner);
        if (!force && !HistoryHandoff.ShouldWrite(_usage.RawInput, _usage.ContextLength)) return;

        int start = HistoryHandoff.SupplyStartIndex(session.History);
        // 上一份交接之后没攒下几条,再压一次只会把已经压过的东西再压一遍
        if (session.History.Count - start < MinMessagesToCompact)
        {
            if (force) _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffNothingToCompact));
            return;
        }

        // 请求路径上 LazyChatClient 会在钉选的本地模型没在跑时回落全局，这里同一口径：
        // 有能发请求的就发，一个都指望不上才算失败。从前只看钉选模型的 ChatClient，
        // 于是「全局跑着 B、会话钉着没在跑的 A」这种再普通不过的状态下压缩永远发不出去——
        // 明明同一轮的常规请求走的就是 B。远程未启动的 ChatClient 也是 null，
        // 但请求会把它拉起来（见 ResolveAsync 的 EnsureModelStarted），所以放行
        if (serving == null || (serving.ChatClient == null && !serving.IsRemoteModel))
        {
            // 手动触发时不能静默无操作:占位卡没插入、也没失败提示,用户只会看到"点了没反应"。
            // 自动触发则连通知都不发——占位卡还没插入,没有要收掉的东西
            if (force) _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffFailed));
            return;
        }

        // 这一发自己的取消源：跑在轮次之外，_runCancellation 已在上一轮的 finally 里清掉。
        // 先挂上去再改状态：界面是看到 Busy 才知道"正在进行记忆压缩…"、才可能按下停止，
        // 那个顺序反过来就会有一段「按钮已经在、取消源还没有」的空窗
        CancellationTokenSource compactCancellation = new();
        _compactCancellation = compactCancellation;
        CancellationToken compactToken = compactCancellation.Token;
        Busy = ETurnBusy.Compacting;
        _compactingSessionId = session.SessionId;
        // 整理耗时的起点：从进入压缩状态算到写完落盘，压缩卡与占位卡据此显示时间
        System.Diagnostics.Stopwatch handoffTimer = System.Diagnostics.Stopwatch.StartNew();
        SessionManager.Instance.Running.NotifyStateChanged(session.SessionId); //会话列表据此转圈
        _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffStarted));
        UsageCallTracker? handoffCall = null; //本发在途的请求级记账器（还没发出去时为 null）
        try
        {
            // 与常规请求同一视图:同一口径供给(不带知识库片段)、同一套压缩。发原始历史的话,前缀在第一组折叠处
            // 就与已缓存的那份岔开,原始历史本身还可能比窗口还大——交接恰恰常在折叠动过手之后才写
            // 快照:供给会按下标切一段并反复枚举,而群投递/子代理可能正往同一份历史里追加
            IReadOnlyList<ChatMessage> supplied = await HistorySupply.ForSideRequestAsync(
                session.History.Snapshot(),
                runner.ChatOptions, runner.RewriteSideRequest, _usage.ContextLength,
                runner.InputEstimate?.FixedOverhead ?? 0, compactToken);
            // 选项取本会话装配好的那一份(系统提示词 + 工具定义 + 采样参数),与常规轮次逐字一致。
            // 请求级用量：发出时刻、模型身份在请求之前定格；重试计数随上下文下传
            handoffCall = UsageCallTracker.Begin(session.SessionId, ResolveUsageIdentity(session));
            HandoffReply reply;
            using (LlmRequestScope.Push(LlmRequestScope.Current with
                   {
                       RetryTally = handoffCall.Retries,
                       ServedModel = handoffCall.ServedModel,
                   }))
            {
                reply = await HistoryHandoff.WriteAsync(HistorySupply.ClientFor(session), supplied,
                    runner.ChatOptions, _usage.ContextLength, extraInstructions,
                    // 写到一半的数交给界面：整份文档要写十几秒，干转圈看不出它在动。
                    // 第一次进成 = 首 token（整份文档就是模型的输出，这里没有更细的帧可用）
                    onProgress: tokens =>
                    {
                        handoffCall.NoteFirstToken();
                        _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffProgress, Count: tokens));
                    },
                    compactToken);
            }
            // 这一发往往是整个会话最大的一次请求,照常记账:不记的话会话累计少算,它命没命中缓存也无从验证。
            // 日志带上前一次常规请求的命中与折叠量:对照着看才分得清是前缀岔开了,还是服务端本就不缓存
            long previousInput = _usage.LastInput;
            long previousCached = _usage.LastCachedInput;
            foreach (UsageDetails usage in reply.Usages)
            {
                RecordUsage(session, runner, usage);
                Log.Debug($"Context handoff request: input {_usage.LastInput}, " +
                          $"cached {_usage.LastCachedInput} ({HitRate(_usage.LastCachedInput, _usage.LastInput)}); " +
                          $"previous request: input {previousInput}, " +
                          $"cached {previousCached} ({HitRate(previousCached, previousInput)}), " +
                          $"folded {_usage.CompactedInput}");
            }

            if (reply.Text is not { } note)
            {
                // 这一发花钱了却没产出：已收到的量并进失败行，不另写第二行
                foreach (UsageDetails usage in reply.Usages) handoffCall.NoteUsage(usage);
                handoffCall.Fail(UsageErrorKinds.Stream, detail: "handoff produced no text");
                NotifyHandoffUnwritten(force);
                return;
            }

            // 成功收口：每次服务调用终态一行（禁工具重发的两发各一行，耗时只记在第一行）
            handoffCall.CompleteWith(reply.Usages);

            // 委派段确定性追加:只报数量与查询入口,状态与编号由 ChatSessionList 现查(见 BuildSubSessionRoster)
            string roster = HistoryHandoff.BuildSubSessionRoster(
                SessionManager.Instance.GetSubSessions(session.SessionId), runner.ChatOptions?.Tools);
            // 回查段同理确定性追加:最近 15 条用户原话 + 转录路径(转录只在挂了 Grep/Read 时写,见 HistoryTranscript)
            string? transcriptPath = HistoryTranscript.TrySave(session, runner.ChatOptions?.Tools);
            string recall = HistoryHandoff.BuildRecall(session.History, transcriptPath);
            // 开场句与上一轮最后一句由代码注入:正文成为新一轮的第一条消息,接续点落在末尾
            string noteBody = HistoryHandoff.ComposeBody(note, HistoryHandoff.LastAssistantText(session.History));
            ChatMessage message = HistoryHandoff.CreateNote(HistoryHandoff.WithAppendix(noteBody, roster, recall));
            ChatMessageAnnotations.WriteHandoffDuration(message, handoffTimer.ElapsedMilliseconds);
            int before = session.History.AddReturningIndex(message);
            session.SaveAppended(before);
            ForgetSupersededEstimate(runner);
            // 压缩完成:历史已被记忆压缩文档替换,占用换成压缩后的估算、进度条立即复位,等下一轮请求再被真实值覆写。
            // 交接请求刚记过账,本体上还是压缩前的大数,不清的话旁观窗口和下次切回会话会按 RestoreFrom 恢复成大数
            _usage.ResetOccupancyAfterCompaction(session, EstimateOccupancyAfterCompaction(session, runner));
            session.SaveMeta(false); //占用字段随会话头落盘;历史刚追加过,UpdatedAt 已刷新,不重排列表
            //正文从消息本体取而不是直接用 note:去标题这一步与写进历史的那份逐字对应
            _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffWritten, HistoryHandoff.NoteBody(message.Text)));
            _notify?.Invoke(new TurnNotice(ETurnNotice.ScrollToEnd));
        }
        catch (OperationCanceledException e) when (compactToken.IsCancellationRequested)
        {
            // 用户按了停止（或会话被弃用、被 CancelSession 点到）。他自己按的，不必再解释一遍——
            // 收掉占位卡就够，不留错误条目。不写文档：半截压缩比不压更糟。
            // 记账：ok=0、error_kind='cancel'，不计错误率（与主轮的用户取消同一口径）
            handoffCall?.Fail(UsageErrorKinds.Cancel, e);
            Log.Debug($"Context handoff cancelled: session={session.SessionId}.");
            _notify?.Invoke(new TurnNotice(ETurnNotice.HandoffAborted));
        }
        catch (OperationCanceledException e)
        {
            // 客户端超时可能把取消包装成 OCE 逃出来。普通异常已被 WriteAsync 吞掉并转成失败产出，
            // OCE 是原样上抛的——不在这里补发,占位卡会永远留在会话流里。
            // 这不是用户取消(取消标记没动)，记账口径是 timeout，计入错误率;
            // rethrow 会冒到手动路径的命令管线(SendCoreAsync 没有 catch)变成未处理异常
            handoffCall?.Fail(UsageErrorKinds.Timeout, e);
            NotifyHandoffUnwritten(force);
        }
        finally
        {
            Busy = ETurnBusy.None;
            _compactingSessionId = null;
            _compactCancellation = null; //先摘引用再收尾:并发的 Cancel 拿到的要么是它、要么是 null
            SessionManager.Instance.Running.NotifyStateChanged(session.SessionId); //转圈熄灭
        }
    }

    /// <summary>
    /// 命中率的日志写法。这一发常常占满整个窗口，只有绝对值时 334721 / 80896 得靠脑算，
    /// 而「有没有走缓存」正是要看的那件事
    /// </summary>
    /// <param name="cached">命中的输入 token</param>
    /// <param name="input">输入 token</param>
    /// <returns>百分比；没有输入时为 n/a</returns>
    private static string HitRate(long cached, long input) =>
        input > 0 ? $"{100.0 * cached / input:0.0}%" : "n/a";

    /// <summary>
    /// 交接文档没写成。两种口径必须分开，而且<b>两种都要发一条通知</b>——
    /// 界面靠它收掉已经挂上去的进行中占位卡，漏发那张卡会一直转圈。
    ///
    /// 手动触发（<c>/compact</c>）报 <see cref="ETurnNotice.HandoffFailed"/>，界面补一张错误条目：
    /// 用户刚点了命令，不能"点了没反应"。自动触发（水位到了自己压）报
    /// <see cref="ETurnNotice.HandoffAborted"/>，界面只收卡不留言——它每轮都会再试一次，
    /// 失败原因在日志里，而同一句「改由截断丢弃最旧的消息」刷满一屏只是噪音。
    /// （用户自己按停止的那一路也走 Aborted，见 <see cref="WriteHandoffAsync"/> 的取消分支。）
    /// </summary>
    /// <param name="force">是否手动触发</param>
    private void NotifyHandoffUnwritten(bool force)
    {
        _notify?.Invoke(new TurnNotice(force ? ETurnNotice.HandoffFailed : ETurnNotice.HandoffAborted));
    }
}
