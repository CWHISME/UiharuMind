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
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Shared.Utils;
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
/// 一次会话的装载与回放：把会话本体接上界面、把历史画进条目集合、以及在会话之间清场。
///
/// 装载是分段 await 的，每个悬挂点都要问一次「这次装载还算不算数」：快速点会话列表时，
/// 被取代的那几次装载如果各自跑完，界面就会在几次回放之间打架。<b>切走即放弃</b>是这里唯一的规矩，
/// 欠下的那一次记在案上，切回来接着做。
///
/// <para>
/// <b>入口</b>：<see cref="LoadSessionAsync"/> 装载
///   · <see cref="EnsureSessionAsync"/> 空态建会话
///   · <see cref="ReplayMessages"/> 回放
///   · <see cref="ClearStreamState"/> 切换清场
///   · 开窗转发（LoadEarlierMessages / FillFirstWindow / LoadLaterMessages / ReturnToLatest）
/// </para>
/// </summary>
public partial class ConversationViewModel
{
    private ChatSessionMeta? _currentMeta;

    [ObservableProperty] private bool _isSessionLoading; //会话切换构建中(空状态覆盖层此间不显示,避免闪烁)

    /// <summary>当前会话元数据(未开始首轮前为空)</summary>
    public ChatSessionMeta? CurrentMeta
    {
        get => _currentMeta;
        private set
        {
            _currentMeta = value;
            // 「扩展不再询问」存在会话上，换会话（含回到空态）就换了那一份
            NotifyExtensionsApprovedChanged();
            OnPropertyChanged(nameof(CanOpenGoalMode));
        }
    }

    private int _loadVersion; //会话加载版本号,用于放弃已被新切换取代的旧加载

    private bool _isDisplayed = true; //本实例是否正显示在界面上

    private ChatSessionMeta? _deferredLoad; //中途被切走而欠下的那次装载,切回来时接着做

    private bool _isLoadingSession; //加载会话期间抑制设置写回(加载是读,不是用户改动)

    /// <summary>
    /// 「超过首屏量级」的门槛：后台上限的两倍。低于它不重放——缓存实例本来就该是这个量级，
    /// 重放一次等于白丢 markdown 状态与搜索高亮；远高于它才值得整窗换掉
    /// </summary>
    private const int OversizedItems = ConversationItemWindowTrimmer.DefaultBackgroundMaxItems * 2;

    /// <summary>
    /// 首轮建出会话本体后的接线：元数据就位 + 补建产物区（空态下 <see cref="Artifacts"/> 为 null，
    /// 不补则新会话的产物栏一直是空的，切走切回才靠重载出现）。
    /// 单测经此进入——<see cref="EnsureSessionAsync"/> 里挂接执行者那步太重，不进单测。
    /// </summary>
    /// <param name="created">新建的会话本体</param>
    internal void OnSessionCreated(ChatSession created)
    {
        CurrentMeta = created.ToMeta();
        Title = CurrentMeta.Title;
        Artifacts = CreateSessionArtifacts(created);
        NotifySessionIdentityChanged();
        // 首轮建出来的会话不经过装载路径，而装载是订阅唯一的入口：不在这里挂，
        // 这个视图从此收不到历史的任何变动（子代理交回的报告落在它历史里也算）。
        // 挂在这里而不是在调用方：本方法就是「空态→会话」那一步，往后再多一条创建路径也追得到
        _sessionSignals.Attach(created);
        // 走到这里就只可能是"空态→会话"这一步（调用方只有 EnsureSessionAsync 的空态分支），
        // 首轮那些字已经随这一轮建了会话，页面壳那档草稿可以清了
        EmptyDraftConsumed?.Invoke(NewSessionIsAgentForm);
    }

    /// <summary>
    /// 会话身份相关派生值的统一刷新。<c>CurrentMeta</c> 只有两处会改——装载已有会话与
    /// 首轮建出新会话——两条路都必须走这里：少了创建这一条，头部按「有没有会话」显示的
    /// 按钮（会话编号、从这里建群、弹到独立窗口）就会停在空态的值上，直到切走再切回才出现。
    /// </summary>
    private void NotifySessionIdentityChanged()
    {
        OnPropertyChanged(nameof(IsSubSession));
        OnPropertyChanged(nameof(CanCreateGroupFromHere));
        OnPropertyChanged(nameof(CreateGroupFromHereToolTip));
        OnPropertyChanged(nameof(IsSenderSwitchVisible));
        OnPropertyChanged(nameof(SessionIdShort));
        OnPropertyChanged(nameof(SessionIdFull));
        OnPropertyChanged(nameof(CanOpenInWindow));
    }

    /// <summary>
    /// 把当前会话的输入草稿落盘（切走前由页面壳调用）。没改就不写——与 Dispose 同一口
    /// （<see cref="ChatSession.SaveDraft"/> 内部判），只把落盘时机从「VM 弃用」提前到「切走」，
    /// 会话列表的草稿标记才跟得上（否则要等缓存淘汰才落盘、标记滞后）
    /// </summary>
    public void SaveComposerDraft() => CurrentSession?.SaveDraft();

    /// <summary>
    /// 确保当前会话存在并已挂接其执行者，返回会话本体。
    /// 会话本体缺失（文件损坏）属于不可继续的状态，直接抛出由运行循环渲染为错误条目。
    /// </summary>
    private async Task<ChatSession> EnsureSessionAsync(string titleSeed, CancellationToken cancellationToken)
    {
        if (CurrentMeta == null)
        {
            _currentCharacter = CharacterManager.Instance.GetCharacterData(NewSessionCharacterId);
            // 空态建的会话形态随这一侧（ADR 0050）；普通对话形态不绑工作区
            ChatSession created = await _binder.CreateAsync(_currentCharacter, titleSeed,
                NewSessionIsAgentForm ? Workspace.Path : null, PermissionModeIndex, cancellationToken,
                SessionModel.TakeDraft(), NewSessionIsAgentForm);

            if (_draftExtensionsApproved) created.SetSessionApprovedExtension(ExtensionCalls.AllExtensions, true);
            _draftExtensionsApproved = false;
            OnSessionCreated(created);
            SessionModel.Refresh(); //首轮新建的会话（尤其懒建页）此前无元数据，面板据此现身
            OnPropertyChanged(nameof(SessionModelLabel));
            NotifyCharacterKindChanged();
            MemoryPanel = new ConversationMemoryViewData(created);
            OnPropertyChanged(nameof(MarkdownPaths));
            ApplyMode();
            SessionsChanged?.Invoke();
            return created;
        }

        ChatSession session = await AttachAsync(CurrentMeta, cancellationToken)
                              ?? throw new InvalidOperationException(
                                  $"Session '{CurrentMeta.SessionId}' could not be loaded.");
        // 挂接可能换了本体（盘上新读的那份顶替了旧的），订阅得跟着走
        _sessionSignals.Ensure(CurrentSession);
        ApplyMode();
        return session;
    }

    /// <summary>装载会话并挂接执行者，工作目录与权限档取界面当前值</summary>
    /// <returns>会话本体；文件缺失或损坏为 null</returns>
    private Task<ChatSession?> AttachAsync(ChatSessionMeta meta, CancellationToken cancellationToken) =>
        _binder.AttachAsync(meta, Workspace.Path, PermissionModeIndex, cancellationToken);

    /// <summary>
    /// 本实例是否正显示在界面上（由页面壳在切换当前会话时维护）。
    ///
    /// 缓存里的实例不止一个：后台还在跑的那些也留着。装载一个长会话要占掉主线程几百毫秒，
    /// 而快速点会话列表时这些装载会叠在一起，表现为<b>整个列表都点不动</b>——
    /// 所以切走的那一份中途就停，欠账留到切回来再补（见 <see cref="LoadSessionAsync"/>）。
    /// </summary>
    public bool IsDisplayed
    {
        get => _isDisplayed;
        set
        {
            if (_isDisplayed == value) return;
            _isDisplayed = value;
            if (!value)
            {
                ForgetSearchReveal();
                _stream.ScheduleBackgroundTrim();
                StopRealtimeIfHosting(); // 切会话/关窗就退出本会话的实时（回话不该还能发进已经看不见的会话）
                return;
            }

            if (_deferredLoad is { } deferred)
            {
                _deferredLoad = null;
                _ = LoadSessionAsync(deferred);
                return;
            }

            // 切回一个缓存实例不经过装载，而装载是订阅唯一的入口：不在这里确认一次，
            // 它的历史追加、原位替换与实时流观察可能一直哑着（详见 ConversationSessionSignals）
            _sessionSignals.Ensure(CurrentSession);
        }
    }

    /// <summary>
    /// 装载指定会话(null = 新会话空态)。
    ///
    /// <b>不再取消正在跑的轮次</b>：现在每个会话有自己的视图模型实例，切会话是换实例，
    /// 旧实例连着它那一轮留在页面壳的缓存里继续跑。因此走到这里的只有两种情形——
    /// 新实例的首次装载（没有轮次可打断），或就地改写后的重载（页面壳已确认它没在跑）。
    /// </summary>
    /// <param name="meta">会话元数据</param>
    public async Task LoadSessionAsync(ChatSessionMeta? meta)
    {
        int loadVersion = ++_loadVersion; //期间再次切换会话时,旧加载在每个悬挂点后自行放弃
        ClearStreamState();
        // 执行者归会话本体持有,切走不需要清理什么——旧会话的执行者随它的会话留在原处
        CurrentMeta = meta;
        Title = meta?.Title ?? string.Empty;
        _currentCharacter = meta == null ? null : CharacterManager.Instance.GetCharacterData(meta.CharacterId);
        if (meta == null)
        {
            // 空态是有意收紧（主题六撤还原时重排）：新建会话实例、属性即构造初始值，
            // null 会话不需要装配 Group/Artifacts/通知批次（MarkdownPaths/IsGroupMemberSession/
            // ActiveCharacter* 等），直接清状态刷能力面板即可。并发切会话测试兜着这条
            IsSessionLoading = false;
            MemoryPanel?.Detach();
            MemoryPanel = null;
            GroupMember = null;
            Usage.Refresh();
            // 空态也要刷一次能力面板。这里曾经直接返回,于是新会话在首轮发送之前
            // 整个「能力」页签一片空白——而恰恰是这个时候用户最需要知道
            // 「这个会话会自动连上什么、要占多少」。没有执行者时由面板自己预演一次装配,
            // 五档都报得出(见 ConversationCapabilityViewData.RefreshAsync)
            await RefreshCapabilitiesAsync();
            return;
        }

        IsSessionLoading = true; //load 挪后台后 UI 先显示加载中,不卡等待

        // 每个悬挂点都要问一次:这次装载还算不算数(被更新的切换取代 / 已经不在界面上了)
        bool Abandoned()
        {
            if (loadVersion != _loadVersion) return true;
            if (IsDisplayed) return false;

            // 装载中途被切走:剩下的活没人看,而它照样跟新会话抢主线程——
            // 快速点会话列表时"整个列表都变迟钝"就有它一份。欠账记下,切回来再接着做
            _deferredLoad = meta;
            IsSessionLoading = false;
            return true;
        }

        // 本体在这里读进缓存,此后 CurrentSession 只查缓存(见 SessionManager.GetLoaded)。
        // load-session 曾尝试挪后台线程(主题六 switch 异步化),实测 Load 本身只有 ~50ms
        // (load-read 7-59ms / load-unload <5ms),511ms 的墙钟是「回 UI 排队等首帧布局」——
        // UI 单线程下无法解耦,严格可交互从 51ms 劣化到 ~500ms,验收不达,已撤(Task.Run→同步)。
        // 保留分段打点:Load 构成可诊断
        long loadSessionBegin = StartupPhaseProbe.Begin();
        ChatSession? loaded = SessionManager.Instance.Load(meta.SessionId);
        StartupPhaseProbe.End("conversation/load-session", loadSessionBegin);
        if (Abandoned()) return;

        // 群壳这一份必须在回 UI 后的第一个分帧 await 之前就位:页面先调装载、再换绑实例,
        // 绑定在这之后立刻求值,晚一步右栏就先按单聊画出群壳的占位角色,再跳成群卡
        Group = loaded is { IsGroup: true } ? new GroupShellViewData(loaded, _messages) : null;
        if (Group != null) InputPlaceholderKey = LangKey.GroupInputTips; //群里是对全群说话,不是给谁派任务
        Artifacts = CreateSessionArtifacts(loaded);
        OnPropertyChanged(nameof(MarkdownPaths));
        OnPropertyChanged(nameof(IsGroupMemberSession));
        OnPropertyChanged(nameof(IsPermissionEditable));
        OnPropertyChanged(nameof(CanApproveExtensions));
        OnPropertyChanged(nameof(PermissionTooltip));
        NotifyCharacterKindChanged();
        OnPropertyChanged(nameof(SessionModelLabel));
        SessionModel.Refresh();
        OnPropertyChanged(nameof(ActiveCharacterName));
        OnPropertyChanged(nameof(ActiveCharacterDescription));
        OnPropertyChanged(nameof(ActiveCharacterIcon));

        // 加载是读取会话状态,抑制变更处理器的写回——
        // 否则每次切入都会对刚加载的会话做一次同步全量 JSON 保存,还刷新 UpdatedAt 扰动列表排序
        _isLoadingSession = true;
        try
        {
            // 群成员显示群的那一份：他跟群走、不存副本
            Workspace.Path = GroupChatSessions.WorkspaceOf(meta);
            PermissionModeIndex = GroupChatSessions.PermissionOf(meta);
        }
        finally
        {
            _isLoadingSession = false;
        }

        NotifyExtensionsApprovedChanged();

        // 分帧:先让"清空旧会话"渲染出去,再构建新会话,把一次长冻结拆成两段短的
        await UiDispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background);
        if (Abandoned()) return;

        try
        {
            long attachBegin = StartupPhaseProbe.Begin();
            // 会话正被别处驱动时<b>不能挂接</b>:执行者的闸门被那一轮整轮占着
            // (HarnessCharacterRunner.RunAsync 持有 _gate),挂接会一直等到它跑完,
            // 表现是窗口一片空白。而外驱视图要的三样都不需要挂接——
            // 历史读盘、实时靠 HistoryAppended、插话走 TryInjectAsync(不碰闸门)。
            // 也不写回工作目录与权限档:那是正在跑的那一轮的配置,不该被观察者改掉
            bool externallyDriven = SessionManager.Instance.Running.IsBusy(meta.SessionId);
            ChatSession? body = externallyDriven
                ? SessionManager.Instance.Load(meta.SessionId)
                : await AttachAsync(meta, CancellationToken.None);
            // 墙上时间:里面有真正的 await(装配),不等于 UI 线程被占这么久。
            // 与 ui-stall 的间隔对照才说明问题——两个数接近就说明它是在 UI 线程上同步跑的
            StartupPhaseProbe.End("conversation/attach-wall", attachBegin);
            if (Abandoned()) return;
            if (body == null)
            {
                ItemSink.Add(new ErrorItem { Message = $"Session '{meta.SessionId}' could not be loaded." });
                return;
            }

            MemoryPanel?.Detach();
            MemoryPanel = new ConversationMemoryViewData(body);
            // 成员这一份挂执行者的待发插话,留到挂接之后建:提前取 Runner 会把执行者的惰性创建挤进切会话的同步窗口
            GroupMember = body.IsGroupMember ? new GroupMemberSessionViewData(body, ApplyGroupPermission) : null;
            // 装载之前 CurrentMeta 还是空的,头部那些按会话有无显示的按钮得在这里统一刷一次
            NotifySessionIdentityChanged();
            // 运行态同理,而且更要紧:装载之前 CurrentMeta 还是空的,绑定算出来的是"没在跑"。
            // 而外驱那一轮多半在窗口打开<b>之前</b>就开跑了,登记处的变更信号早发完了——
            // 不在这里补一次,子会话窗口会一直是闲着的样子:没有转圈、没有停止按钮,
            // 用户打的字还会走"发下一轮"而不是"插话"
            NotifyRunStateChanged();
            NotifyBusyChanged();
            //名下子代理的处境同理:它们多半在装载之前就成立了,登记处的信号早发完了
            NotifySubAgentStatusChanged();

            // 切回会话时恢复输入框草稿
            InputText = body.ComposerDraft;

            CurrentMode = await body.Runner.GetModeAsync();
            if (Abandoned()) return;

            // 信号一律挂上,不只外驱时:「别处改了这个会话的历史」还有另一条来路——
            // 子会话窗口点「交回主代理」会往<b>派活者</b>的历史里写,而派活者此刻很可能就闲着
            // 开在界面上。不挂的话那条报告要关掉会话再打开才看得见
            _sessionSignals.Attach(body);

            // 外驱时执行者未必绑好,历史一律从会话本体读(两者本就是同一份)。
            // 取快照:回放要按下标切片,而这一轮可能已经在别处跑起来了
            ReplayMessages(externallyDriven ? body.History.Snapshot() : body.Runner.GetHistory());

            // 切走时占位卡被清掉了;若压缩还在跑,切回来得重新挂上,否则会话流里毫无动静
            if (_driver.Busy == ETurnBusy.Compacting) _handoffWriting.Show();

            // 就在这里收尾,不能拖到下面两个 await 之后:视图靠这一步同步贴到底,
            // 而 await 会让出线程——中间那一帧会把列表按 offset 0(会话顶部)画出来,
            // 于是变成"先显示开头再跳到底部"。侧栏的 todo 与能力清单不属于消息列表,
            // 晚一点填上不影响列表已经就位这个事实
            if (loadVersion == _loadVersion) IsSessionLoading = false;

            // 侧栏(todo 与能力清单)与消息列表无关,不该挡在会话加载的关键路径上:
            // 实测两者串行占掉约 550ms,而此时列表已经显示出来了。
            // 两个方法各自带 try/catch,即发即忘不会漏掉异常
            _ = RefreshTodosAsync();
            _ = RefreshCapabilitiesAsync();
        }
        catch (Exception e)
        {
            Log.Warning($"Load session failed: {e.Message}");
            if (loadVersion == _loadVersion) ItemSink.Add(new ErrorItem { Message = e.Message });
        }
        finally
        {
            // 被更新的切换取代时不动状态,由接手的那次加载收尾
            if (loadVersion == _loadVersion) IsSessionLoading = false;
        }
    }

    /// <summary>
    /// 历史消息回放:与实时流共用 ApplyContent 管道。
    /// 只渲染最近的<b>首屏</b>,凑够一窗的那几条由 <see cref="FillFirstWindow"/> 在界面可见之后补,
    /// 更早的由"加载更早"按批前插——非虚拟化列表靠数据开窗保住长会话性能
    /// </summary>
    private void ReplayMessages(IReadOnlyList<ChatMessage> messages)
    {
        long replayBegin = StartupPhaseProbe.Begin();
        // 有一轮正跑着的时候,历史末尾那次工具调用的结果多半正在路上(它是下一次服务调用的
        // 请求消息,随那次落盘,而实时流这就会把它送来)。按"历史里没有结果"收掉它就是谎报
        _stream.Replay(messages, CurrentSession?.LiveTurn.IsTurnRunning == true);

        // 会话累计用量从本体恢复(响应 usage 不随消息持久化)
        if (CurrentSession is { } session)
        {
            Usage.RestoreFrom(session);
        }

        Usage.Refresh();
        Search.NotifyHistoryChanged(); //换了会话:开着的搜索栏按原词重搜这一个
        StartupPhaseProbe.End($"conversation/replay:items={Items.Count},history={messages.Count}", replayBegin);
    }

    /// <summary>
    /// 切回缓存实例时的收口：条目超过首屏量级就按<b>冷装载那条路</b>重放末尾首屏。
    ///
    /// <para>
    /// 缓存实例的条目是运行期攒下来的（agent 档上限 120），直接贴底等于让这一次布局给每一条
    /// 建容器、挂逻辑树、套样式——实测 UI 线程栈全停在
    /// <c>AnchorToBottom → ContentPresenter.ApplyTemplate → OnAttachedToLogicalTreeCore</c>，
    /// 这就是「运行过的会话切回来卡、没跑过的很快」的全部成本。重放这一下不贵：与冷装载同一条路，
    /// 只画 <see cref="HistoryWindow.FirstScreenSize"/> 条消息，冷装载快它就不慢。
    /// </para>
    /// <para>
    /// 不用「裁到首屏」那条路：裁剪要靠条目来源在历史里认锚点（<c>IndexOfSame</c> 按稳定身份扫全历史），
    /// 运行过的会话尾部常是没回填来源的流式条目，认不出就不裁——那正是慢的由来。重放不认锚点。
    /// </para>
    /// <para>
    /// 有轮在跑不动：那条归流式管，清场重放会跟直播打架。停在搜索跳到的那段也不动。
    /// </para>
    /// </summary>
    public void ReplayTailIfOversized()
    {
        if (IsSessionLoading || !IsSessionIdle || HasLaterMessages) return;
        if (Items.Count <= OversizedItems) return;
        if (CurrentSession is not { } session) return;
        ReplayMessages(session.History.Snapshot());
    }

    /// <summary>窗口之前还有没渲染的历史（顶部「加载更早」的可见性）</summary>
    public bool HasEarlierMessages => _stream.HasEarlierMessages;

    /// <summary>本会话是否已经往前续过一窗（决定「已到会话开头」那一行显不显示）</summary>
    public bool HasLoadedEarlier => _stream.HasLoadedEarlier;

    /// <summary>
    /// 向前扩展一窗历史。由视图层调用,滚动位置的保持由调用方负责
    /// </summary>
    /// <returns>真的前插了条目返回 true(调用方据此决定要不要补偿视口)</returns>
    public bool LoadEarlierMessages() => _stream.LoadEarlier();

    /// <summary>
    /// 把首屏补齐到整窗,界面贴底可见之后由视图层在空闲时调用,见 <see cref="ConversationHistoryPager.FillFirstWindow"/>
    /// </summary>
    /// <returns>真的补了条目返回 true</returns>
    public bool FillFirstWindow() => _stream.FillFirstWindow();

    /// <summary>窗口之后还有没渲染的历史：搜索截断重载到旧消息附近之后为真（「回到最新」的可见性）</summary>
    public bool HasLaterMessages => _stream.HasLaterMessages;

    /// <summary>停在旧消息那段时往后续一批，由视图在滚到底时调用</summary>
    /// <returns>真的追加了条目返回 true</returns>
    public bool LoadLaterMessages() => _stream.LoadLater();

    [RelayCommand]
    private void ReturnToLatest() => ReturnToLatestIfDetached();

    private bool ReturnToLatestIfDetached() => _stream.ReturnToLatest();

    /// <summary>
    /// 会话此刻没人在跑：自己没跑也没在装配、登记处空闲、也没有别处的实时流。
    /// 对账与截断重载共用这一个判据——唤醒轮占位与直播置位之间有一瞬空窗，三者缺一不可
    /// </summary>
    private bool IsSessionIdle =>
        !IsGenerating && CurrentSession is { } session && !session.LiveTurn.IsTurnRunning &&
        !SessionManager.Instance.Running.IsBusy(session.SessionId);

    /// <summary>丢掉上一个会话留在界面上的一切(条目、侧栏、开窗与转录器状态)</summary>
    private void ClearStreamState()
    {
        ItemSink.DiscardAll(); //气泡里的大位图随条目走,只 Clear 会漏掉一整个会话的图
        // 整理中的占位卡随清空一起消失;若压缩还在跑,切回时由 LoadSessionAsync 重新挂上
        _handoffWriting.Forget();

        Todos.Clear();
        HasTodos = false;
        _stream.Reset();
        // 待发的插话归属于那个会话的注入队列，切走就不再显示
        Interjections.Items.Clear(); // sink-exempt: 插话队列是另一个数据集合，不是会话条目集合
        _transcript.Reset();
        Usage.Ledger.Reset();
        // 记忆库面板与 token 文本不在此清空:切会话时先空后填会让工具行闪烁,
        // 由 LoadSessionAsync 在新值就绪时一次性替换
    }
}
