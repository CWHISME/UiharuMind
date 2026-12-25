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
using System.Collections.Specialized;
using System.Linq;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Generated;

namespace UiharuMind.Features.Conversation.Stream;

/// <summary>
/// 转录器：把 <see cref="AIContent"/> 流装配成可渲染的会话条目序列。实时流与历史回放是同一个类的
/// 两个实例，区别只在构造时交代的落点集合。
///
/// <para>
/// 复杂度在四件事：十种内容的分派、正文流里 &lt;think&gt; 段的分离、工具调用与结果按 CallId 配对回写、
/// 流段的开合与审批的本轮收集。段的边界<b>不由本类推演</b>——新一发开始时执行者发
/// <see cref="ServiceCallStartedContent"/>、用户消息被消费时发 <see cref="UserMessageContent"/>，
/// 本类照着收段；遇到工具调用与 think/text 切换也收段（那是同一条消息之内的形状，回放同一规则）。
/// </para>
/// <para>
/// <see cref="MessageBoundaryContent"/> 只通知「历史已落盘」，<b>不拿它收段</b>：它落的是上一发的消息、
/// 且实测会晚十几秒，照它收段会把正在流的内容劈成两份。
/// 本类是 <see cref="ITurnSink"/> 的界面侧实现，<see cref="TurnDriver"/> 不认识任何条目类型。
/// </para>
/// <para>
/// <b>入口</b>：<see cref="Apply"/> 一条内容进界面 · <see cref="CloseSegment"/> 收段 ·
/// <see cref="DiscardSegment"/> 重发时整段撤销 · <see cref="FinalizeReplay"/> 回放收尾 ·
/// <see cref="BeginMessageScope"/> 换消息开作用域 · <see cref="Reset"/> 切会话清场 ·
/// 审批五个（<see cref="TakeRoundApprovals"/> / <see cref="ResolveApprovals"/> /
/// <see cref="ResolveApprovalsElsewhere"/> / <see cref="CancelPendingApprovals"/>）。
/// 实现在 .Content.cs（内容→条目）/ .ToolCalls.cs（工具卡与收尾）/ .Approvals.cs（审批卡）
/// </para>
/// </summary>
public sealed partial class ConversationTranscript : ITurnSink
{
    private readonly IList<ConversationItemBase> _target;
    private readonly ConversationItemSink? _sink; //界面集合的写入口；回放缓冲为 null（每次都是新的一份）
    private readonly IReadOnlyList<ConversationItemBase>? _renderedBefore; //更早已渲染出去的条目(增量装配时用于跨批配对)
    private readonly Func<TextConversationItem> _createAssistantItem;
    private readonly Func<ChatMessage, IReadOnlyList<TextConversationItem>> _createUserItems;
    private readonly Action<string>? _rememberShellPattern;
    private readonly Action<string>? _approveExtension; //「本会话允许某个扩展」的落点
    private readonly Func<AgentPathResolver?>? _pathsSource; //审批卡片预演 diff 要用它解析路径
    private readonly Func<string?>? _sessionIdSource; //审批卡片说清浏览器动作、接管切窗口要认会话
    private readonly Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? _worktreeGrantsSource; //卡片据此把 worktree 里的文件页面当界内
    private readonly Func<string?>? _grantWorkspaceRootSource; //登记带的工作区守卫(主工作区)，active worktree 时与有效目录不同
    private readonly ThinkTagStreamParser _thinkParser = new();
    private readonly List<ApprovalRequestItem> _pending = new(); //待决审批(可被整体取消)
    private readonly List<ApprovalRequestItem> _round = new(); //本轮新增审批(供运行循环回应)
    private readonly bool _isUiBound; //落点是否为界面绑定集合(回放缓冲是普通 List,不是)
    private TextConversationItem? _streamingText;
    private ThinkingItem? _streamingThinking;
    private bool _segmentOpen; //本段是否已开(第一条内容到达时开),决定收段时机与身份作用域
    private bool _segmentHadThinking; //本段已经有过带正文的思考卡(含已收尾的)
    private bool _offThreadReported; //跨线程写入只报一次,否则流式期间会刷屏
    private readonly ConversationItemOrdinals _ordinals = new(); //本段内按种类计数的序号
    private string _segmentKey = string.Empty; //本段的临时身份键（一次服务调用一个）

    /// <summary>思考段收尾时是否自动折叠（流式进行中一律保持展开）</summary>
    public bool AutoCollapseThinking { get; set; }

    /// <summary>尚未回应的审批请求</summary>
    public IReadOnlyList<ApprovalRequestItem> PendingApprovals => _pending;

    /// <summary>调用了框架内务工具（todo 之类），调用方据此刷新对应面板</summary>
    public event Action? HousekeepingToolCalled;

    /// <summary>一条工具调用收尾（参数为工具名）；右栏据此在 worktree 工具完成后刷新候选</summary>
    public event Action<string>? ToolCallCompleted;

    /// <summary>一条用户消息被模型消费并画出来了（插话的待发提示据此撤掉）</summary>
    public event Action<ChatMessage>? UserMessageRendered;

    /// <summary>
    /// 画出了一张审批卡。子会话窗口靠它认领嵌套审批：卡片背后的请求与登记处的是同一对象，
    /// 命中即把卡的回应接到登记项上。父会话自己的审批卡命中不了（没登记过），原样不动。
    /// </summary>
    public event Action<ApprovalRequestItem>? ApprovalRequestCreated;

    /// <summary>
    /// 一张工具卡认到了自己的子会话（参数为子会话标识）。调用方据此补上它此刻的运行态
    /// ——中途挂上来的窗口收不到之前那几下状态变化。
    /// </summary>
    public event Action<string>? SubSessionAttached;

    /// <summary>
    /// 一次服务调用的内容到此为止（历史此刻已落盘）。
    ///
    /// 存在的理由只有一个：<b>一轮可以很长</b>。落盘通知（<c>ETurnNotice.Persisted</c>）
    /// 一整轮才来一次，而一轮 agent 回复能跑几十次工具调用、堆出几百个条目——
    /// 只在轮末回填与裁剪，等于这一整轮里条目上限根本不存在。消息边界是轮内唯一
    /// 「历史与界面都自洽」的时刻，回填与裁剪要插手就只能插在这里。
    /// </summary>
    public event Action? MessageBoundaryReached;

    /// <param name="target">条目落点：实时流直写界面集合，回放写入构建缓冲</param>
    /// <param name="createAssistantItem">助手气泡工厂（名字与头像取自当前会话角色）</param>
    /// <param name="createUserItems">
    /// 用户气泡工厂（消息 → 已接好来源的条目；返回空表示这条不画，比如框架注入的空消息；
    /// 成员会话里的群投递会拆成几个发言人的气泡）。
    /// 省略则不画用户消息——回放缓冲不需要，历史里的用户消息由调用方按种类自己画
    /// </param>
    /// <param name="rememberShellPattern">「本会话放行同类命令」的落点</param>
    /// <param name="pathsSource">当前会话工具的路径口径来源（现取现用：会话中途改工作目录也能跟上）</param>
    /// <param name="renderedBefore">
    /// 本次装配<b>之前</b>就已经渲染出去的条目。只在增量装配（外驱会话每次服务调用补渲染一段）时给：
    /// 那时工具调用与它的结果落在<b>不同批</b>里，只认本批的话结果永远配不上调用，
    /// 卡片会一直停在「历史里没有这次调用的结果」，直到整份回放才对上。
    /// </param>
    /// <param name="sessionIdSource">当前会话 id 来源：浏览器调用的审批卡按它的标签页把编号翻成元素</param>
    /// <param name="approveExtension">扩展卡上「本会话允许」的落点（参数是扩展名）</param>
    /// <param name="worktreeGrantsSource">当前会话登记的 worktree 来源：卡片据此把 worktree 里的文件页面当界内</param>
    /// <param name="grantWorkspaceRootSource">登记带的工作区守卫（主工作区）；active worktree 时与有效目录不同，卡片与规则侧必须同一份</param>
    public ConversationTranscript(
        IList<ConversationItemBase> target,
        Func<TextConversationItem> createAssistantItem,
        Action<string>? rememberShellPattern = null,
        Func<AgentPathResolver?>? pathsSource = null,
        IReadOnlyList<ConversationItemBase>? renderedBefore = null,
        Func<ChatMessage, IReadOnlyList<TextConversationItem>>? createUserItems = null,
        Func<string?>? sessionIdSource = null,
        Action<string>? approveExtension = null,
        Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? worktreeGrantsSource = null,
        ConversationItemSink? sink = null,
        Func<string?>? grantWorkspaceRootSource = null)
    {
        _target = target;
        _sink = sink;
        _renderedBefore = renderedBefore;
        _isUiBound = target is INotifyCollectionChanged;
        _createAssistantItem = createAssistantItem;
        _createUserItems = createUserItems ?? (_ => []);
        _rememberShellPattern = rememberShellPattern;
        _pathsSource = pathsSource;
        _sessionIdSource = sessionIdSource;
        _approveExtension = approveExtension;
        _worktreeGrantsSource = worktreeGrantsSource;
        _grantWorkspaceRootSource = grantWorkspaceRootSource;
    }

    // [诊断探针] 界面绑定集合必须在 UI 线程写入:Avalonia 的弱事件簿记不是线程安全的,
    // 跨线程写会在 WeakHashList 内部抛 NullReferenceException(已实际撞到一次)。
    // 这里只观测不纠正——先确认症状是否真是线程亲和性问题,再决定把 marshal 放在哪一层。
    // 回放缓冲是普通 List,不触发通知,因此不参与判定。
    private void VerifyUiAccess()
    {
        if (!_isUiBound || _offThreadReported || Dispatcher.UIThread.CheckAccess()) return;

        _offThreadReported = true;
        Log.Warning($"ConversationTranscript applied off the UI thread (managed thread " +
                    $"{Environment.CurrentManagedThreadId}); Avalonia collection notifications are not thread-safe.");
    }

    /// <summary>
    /// 往落点加一个条目。界面集合走 <see cref="ConversationItemSink"/>（按身份判重），
    /// 回放缓冲直接加（每次都是新的一份，不存在重复）
    /// </summary>
    /// <param name="item">待加的条目</param>
    /// <returns>真的加进去了返回 true</returns>
    private bool AddItem(ConversationItemBase item)
    {
        // 段归属在入口处一次盖好：撤销时按它认，不看下标（下标会被窗口裁剪打乱）
        item.StreamSegmentKey = _segmentKey;
        return _sink?.Add(item) ?? AddToTarget(item);
    }

    private bool AddToTarget(ConversationItemBase item)
    {
        _target.Add(item); // sink-exempt: 回放缓冲是每次新建的普通 List，不是界面绑定集合
        return true;
    }

    /// <summary>
    /// 从落点摘掉一个条目（连同它的身份登记）
    /// </summary>
    /// <param name="item">要摘的条目</param>
    private void RemoveItem(ConversationItemBase item)
    {
        if (_sink != null) _sink.Remove(item);
        else _target.Remove(item); // sink-exempt: 回放缓冲没有身份表，直接摘即可
    }

    /// <summary>
    /// 开一个新段的身份作用域。一次服务调用恰好产出一条助手消息，所以「段」就是「消息」：
    /// 段内按种类计数的序号与历史侧消息内同类序号天然对齐（见 <see cref="ConversationItemOrdinals"/>）
    /// </summary>
    private void BeginSegmentIdentity()
    {
        _ordinals.Reset();
        _segmentKey = Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// 回放侧的消息边界：历史里没有 <see cref="MessageBoundaryContent"/>，
    /// 由调用方在每条消息之前显式开一个新作用域，否则序号会跨消息累加、与流式侧对不上
    /// </summary>
    public void BeginMessageScope()
    {
        _segmentOpen = false;
        _segmentHadThinking = false;
        BeginSegmentIdentity();
    }

    /// <summary>
    /// 收段：清掉本段游标。重发只撤销<b>本段</b>画出来的东西，所以这里不保留任何
    /// 「上一段」的位置或键——上一段属于上一发，而重发是同一发之内的重试。
    /// </summary>
    private void CloseSegmentCursor() => _segmentOpen = false;

    /// <summary>这一发是否还有内容挂在界面上没收（正文气泡或思考卡）</summary>
    private bool HasContentInFlight => _streamingText != null || _streamingThinking != null;

    /// <summary>
    /// 本段第一条条目在落点里的下标；本段还没画出条目时为落点末尾。
    ///
    /// 按<b>段键</b>现查而不是记下标：消息边界之后可能正好裁过窗口（从头部摘条目），
    /// 记下来的位置会偏大——偏到落点之外时插入直接抛异常。
    /// </summary>
    private int SegmentStartIndex()
    {
        for (int i = 0; i < _target.Count; i++)
        {
            if (string.Equals(_target[i].StreamSegmentKey, _segmentKey, StringComparison.Ordinal)) return i;
        }

        return _target.Count;
    }

    /// <summary>本段第一条条目；本段还没画出条目时为 null</summary>
    private ConversationItemBase? SegmentStartItem()
    {
        int at = SegmentStartIndex();
        return at < _target.Count ? _target[at] : null;
    }

    /// <summary>
    /// 给刚画出的条目定临时身份。流式阶段消息还没落盘、标识还不存在，
    /// 落盘配对时由 <c>Rebind</c> 换成正式身份
    /// </summary>
    /// <param name="item">刚画出的条目</param>
    /// <param name="kind">条目种类</param>
    private void AssignIdentity(ConversationItemBase item, EConversationItemKind kind)
    {
        item.SetIdentity(ConversationItemIdentity.Temporary(_segmentKey, kind, _ordinals.Next(kind)));
    }

    /// <summary>
    /// 这一发整段重来（断线重试、参数被拒后的自愈重发）：把属于它的条目全摘掉。
    ///
    /// <para>
    /// 界线是<b>段的身份键</b>（<see cref="ConversationItemBase.StreamSegmentKey"/>），不是下标。
    /// 下标在这里必然失准：断流重发常落在消息边界之后，而边界回调的末尾就会裁窗口
    /// （<c>ConversationItemWindowTrimmer</c> 从头部摘条目，后面全部左移），
    /// 记下来的位置下一拍要么指向别人、要么已经越过末尾让删除循环空转——上一发的思考卡
    /// 因此留在界面上，新发再画一张，正是「同一段思考出现两遍」。后台会话的上限只有 10 条，
    /// 几乎每个边界都会裁，那条路上按下标撤销等于完全不生效。
    /// </para>
    /// <para>
    /// 重发的内容是<b>连着流进来</b>的，不摘的话第二发会续进第一发画出的思考卡/气泡。而那一发
    /// 什么都不会执行（框架要等流走完才执行工具调用），所以半截工具卡、点不到的审批卡
    /// 留在界面上都是错的。
    /// </para>
    /// </summary>
    private void DiscardSegment()
    {
        _thinkParser.Reset();
        _streamingText = null;
        _streamingThinking?.StopTiming(); //不摘掉跑表，泵会一直攥着一张已经不在集合里的卡
        _streamingThinking = null;

        // 只撤本段：本段还没画东西就什么都不撤——那时「这一发」在界面上是空的，
        // 而上一段属于上一发（它已经结束、多半已落盘），重发无权带走它。
        string? key = _segmentOpen ? _segmentKey : null;
        if (key != null)
        {
            for (int i = _target.Count - 1; i >= 0; i--)
            {
                ConversationItemBase item = _target[i];
                if (!string.Equals(item.StreamSegmentKey, key, StringComparison.Ordinal)) continue;
                // 用户那条消息画出来的气泡不属于这一发：中途插话不能被重发带走。
                // 判据是来源消息的角色而非 IsUser——群里的投递会拆成几个成员气泡，它们 IsUser 为 false
                if (item.IsUser || item.SourceMessage?.Role == ChatRole.User) continue;
                // 正式身份 = 已落盘、属于历史；重发只撤销临时身份的半成品
                if (item.Identity is { IsFormal: true }) continue;

                switch (item)
                {
                    case ThinkingItem thinking:
                        thinking.StopTiming();
                        break;
                    case ToolCallItem call:
                        call.FinishProvisionalDuration();
                        break;
                    // 卡摘掉了就没人能回应它：先按拒绝收口，免得谁还在等一个点不到的按钮
                    case ApprovalRequestItem approval:
                        approval.CancelAsDeny();
                        _pending.Remove(approval);
                        _round.Remove(approval);
                        break;
                }

                _target.RemoveAt(i); // sink-exempt: 回放缓冲没有身份表；界面集合下面用 Reindex 销账
            }
        }

        _segmentOpen = false;
        _segmentHadThinking = false;
        // 段作废了，它的身份登记也得销掉：不销的话重发那一发的新条目会被当成重复
        _sink?.Reindex();
    }

    /// <summary>
    /// 收尾当前流段：冲刷解析器残留、标记文本气泡完成、按设置折叠思考段
    /// </summary>
    public void CloseSegment()
    {
        _thinkParser.Complete(AppendText, AppendThinking);
        // 两个条目的 Message 都是节流更新的,收尾必须显式冲刷,否则最后几个字会短暂缺失
        CloseText();
        CloseThinking();
    }

    /// <summary>
    /// 回到初始状态（切换会话）。不清空落点集合，由调用方决定其生命周期。
    /// </summary>
    public void Reset()
    {
        _pending.Clear();
        _round.Clear();
        _streamingText = null;
        _streamingThinking?.StopTiming(); //切会话时卡片跟着走人，跑表得一起停
        _streamingThinking = null;
        _segmentOpen = false;
        _segmentHadThinking = false;
        _thinkParser.Reset();
    }
}
