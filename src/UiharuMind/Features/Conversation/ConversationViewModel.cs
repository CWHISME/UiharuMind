/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Status;
using UiharuMind.Features.Audio;
using UiharuMind.Features.Models.Usage;
using UiharuMind.Shared.Utils;
using UiharuMind.Shared.Shell;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.Worktree;
using UiharuMind.Core.AI.Execution.Skills;
using UiharuMind.Core.AI.Character;
using UiharuMind.Features.Characters;
using UiharuMind.Core.AI.Models;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.CrossProcess;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Chat.Search;
using UiharuMind.Features.Conversation.Search;
using UiharuMind.Core.AI;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Runtime.Backends;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.Diagnostics;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Features.Conversation.Artifacts;
using UiharuMind.Features.Conversation.Composer;
using UiharuMind.Features.Conversation.Group;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.SidePanels;
using UiharuMind.Features.Conversation.Single;
using UiharuMind.Features.Conversation.Session;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 一次对话的视图模型，角色扮演与 agent 共用这一个实现：两者跑的是同一条路
/// （<c>session.Runner.RunAsync()</c> → AIContent 流 → 转录器），差异只剩暴露哪些操作面板，
/// 由角色的 IsAgent 控制显隐，因此不需要为此分出子类。
///
/// <para>
/// <b>一个文件一件事</b>：本类按概念拆成九个 partial 文件，这里是本体与入口表。
/// </para>
/// <list type="table">
/// <item><term>本文件</term><description>状态（条目集合、依赖、可见字段）、构造、取数、
/// Dispose、四个宿主接口的显式实现</description></item>
/// <item><term><c>.Session.cs</c></term><description>装载、装配、回放、切换清场、开窗转发</description></item>
/// <item><term><c>.Send.cs</c></term><description>输入与发送：插话、命令、群发言、停止、重试</description></item>
/// <item><term><c>.Composer.cs</c></term><description>工具行那排开关：模式 / 权限 / 扩展 / 发送身份 / 朗读</description></item>
/// <item><term><c>.RunState.cs</c></term><description>运行态投影、计时、轮次通知的落点</description></item>
/// <item><term><c>.Signals.cs</c></term><description>会话信号与外部事件（历史追加、运行态、模型与语言）</description></item>
/// <item><term><c>.Header.cs</c></term><description>会话头：标题、模型、编号、子会话动作、角色</description></item>
/// <item><term><c>.Groups.cs</c></term><description>群壳 / 群成员壳 / 产物区 / 建群</description></item>
/// <item><term><c>.Panels.cs</c></term><description>右栏面板与工作区、模型、语言刷新</description></item>
/// </list>
/// <para>
/// 会话流的窗口与对账不在本类，见 <c>Stream/</c>（含 README 的七条不变量）；
/// 条目怎么装配见 <c>ConversationTranscript*</c> 与 <c>ConversationHistoryRenderer*</c>。
/// </para>
/// </summary>
public partial class ConversationViewModel : ViewModelBase, IConversationItemActionHost, IConversationStreamHost,
    IAttachmentTrayHost, IConversationTurnHost, IDisposable
{
    /// <summary>发送身份:以用户身份发送并生成回复,或以角色身份直接写入一条回复</summary>
    public enum SendMode
    {
        User,
        Assistant
    }

    public ObservableCollection<ConversationItemBase> Items { get; } = new();

    /// <summary>
    /// 条目集合的唯一写入口。所有往 <see cref="Items"/> 加条目的地方都走它，
    /// 判重按条目的稳定身份而不是对象引用或显示文本（见 <see cref="ConversationItemSink"/>）
    /// </summary>
    public ConversationItemSink ItemSink { get; }

    [ObservableProperty] private bool _scrollToEnd;

    /// <summary>会话集合变化(新会话创建/一轮结束),页面据此刷新左侧列表</summary>
    public event Action? SessionsChanged;

    /// <summary>
    /// 空态输入草稿被消费：首轮建出会话本体的那一刻（输入框里那些字已经进了这一轮）。
    /// 空态的草稿挂在页面壳的两档槽里，由它据此清掉对应那一档；参数为新会话形态（true 为智能体档）。
    /// 挂在已有会话上的实例不会发——它的草稿走 <c>ComposerDraft</c>
    /// </summary>
    public event Action<bool>? EmptyDraftConsumed;

    private readonly IMessageService _messages; //弹提示与确认

    private readonly ConversationReadAloud? _readAloud;

    private readonly CharacterSpeechStyles? _speechStyles; //角色朗读声音；实时回复音色也取它

    private readonly WorkspaceMcpApprovalFlow _mcpApproval; //选定工作区时为项目级 MCP 要一次确认

    private readonly ConversationItemActions _itemActions; //气泡上的编辑/删除/分叉/重试

    private readonly ConversationHistoryRenderer _history; //把历史画进 Items(回放、续窗、落盘补渲染)

    private readonly RegisteredApprovalAdopter _approvalAdopter; //子会话/群成员认领登记在册的审批卡

    private readonly ConversationSessionBinder _binder; //建/装会话并挂执行者

    private readonly ConversationTranscript _transcript; //实时流装配器,落点即 Items

    private readonly TurnDriver _driver; //一轮对话的编排,与定时任务共用同一份

    private readonly ConversationTurnRunner _turns; //跑一轮:装配、过闸、交给驱动

    private readonly HandoffWritingPlaceholder _handoffWriting; //整理交接文档时的占位卡

    private readonly SessionSignalHandlers _signalHandlers; //挂会话时接的几路回调,构造时建一份

    private readonly ConversationSessionSignals _sessionSignals; //挂在本会话上的信号（先摘再挂、按本体校验、弃用后不复活）

    private readonly ConversationStreamCoordinator _stream; //会话流的门面：开窗、裁剪、对账

    /// <summary>
    /// 界面是否跟在底部，由宿主视图接上（它才持有那个滚动容器）。
    /// 视图切走时会把它<b>置回 null</b>，而那等于「没有视口」而不是「视口不在底部」——
    /// 运行期裁剪的闸门因此要连 <see cref="IsDisplayed"/> 一起看，不能把 null 折成 false
    /// （折成 false 的那版让后台会话一轮都没裁过，切回去就是几百条一次性重新布局）。
    /// </summary>
    public Func<bool>? IsStuckToBottomSource { get; set; }

    // 实时与回放共用一份路径口径:卡片里的草稿目录简写两边展开成同一个地方
    private AgentPathResolver? SessionPaths() =>
        CurrentSession is { } session ? AgentBuildProfile.PathResolverOf(session) : null;

    /// <summary>回复正文里简写与相对路径的解析口径（ADR 0080），随会话与工作区变</summary>
    public AgentPathResolver? MarkdownPaths => SessionPaths();

    /// <summary>请页面在列表里选中某个会话（建完群要切过去，而新建不经列表选中）</summary>
    public event Action<string>? OpenSessionRequested;

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="messages">弹提示与确认用的消息服务</param>
    /// <param name="readAloud">朗读；为空则气泡上没有朗读按钮</param>
    /// <param name="speechStyles">角色的朗读声音；为空一律用默认</param>
    public ConversationViewModel(IMessageService messages, IReadAloudService? readAloud = null,
        CharacterSpeechStyles? speechStyles = null, EConversationType conversationType = EConversationType.Agent)
    {
        // 探针：page.jump 的 vm/ctor 桶在此拆段（主题六 Stage 1）。Begin/End 探针关着时不落日志
        long ctorBegin = StartupPhaseProbe.Begin();
        _messages = messages;
        _speechStyles = speechStyles;
        ItemSink = new ConversationItemSink(Items);
        // 群壳里的回复是成员落盘后贴进来的，按落盘念；单聊正看着时边生成边念
        _readAloud = readAloud == null ? null
            : new ConversationReadAloud(Items, readAloud, speechStyles, () => IsDisplayed && !IsGroupSession);
        _mcpApproval = new WorkspaceMcpApprovalFlow(messages);
        // 用量排最前:后面几个子模型的构造期回调就可能刷它
        long uiModelsBegin = StartupPhaseProbe.Begin();
        Usage = new ConversationUsageViewData(ContextLength, () => SessionModelLabel,
            () => CurrentSession?.TotalGeneratedImages ?? 0);
        // 改上限就是换分母：环与面板都得跟着重刷。落盘在 Budget 自己那边（防抖），这里只管显示
        Budget = new SessionContextBudgetViewData(() => CurrentSession, ModelContextLength,
            () => Usage.Ledger.EffectiveInput, Usage.Refresh);
        Search = new ConversationSearchViewData(() => CurrentSession?.History);
        // 子模型只吃窄依赖、不反向持有本类:附件盘取会话要用委托(首轮发送时会话还不存在),
        // 命令面板要能改写输入框并读当前角色,挂接器只需报忙碌态
        Tray = new AttachmentTrayViewData(this);
        Palette = new CommandPaletteViewData((text, caret) =>
            {
                _composerCaret = caret;
                InputText = text;
            }, () => SessionCharacter,
            () => IsAgentSession, //技能只在 agent 形态会话开放（ADR 0050）
            () => Group?.MentionTargets ?? []); //@ 补全只在群里有成员可点;成员非空即群壳,/ 补全自行收起
        Interjections = new InterjectionQueueViewData(() => CurrentRunner, () => InputText, text => InputText = text,
            Tray.Attachments);
        StartupPhaseProbe.End("vm/sub:ui-models", uiModelsBegin);
        _binder = new ConversationSessionBinder(NotifyBusyChanged);
        _itemActions = new ConversationItemActions(Items, this, messages, ItemSink);
        _history = new ConversationHistoryRenderer(ItemSink, _itemActions, () => _currentCharacter,
            () => IsAutoCollapseThinking, () => GroupMember?.DeliveryRenderer, SessionPaths);
        _stream = new ConversationStreamCoordinator(ItemSink, _history, this,
            conversationType == EConversationType.Chat
                ? ConversationItemWindowTrimmer.ChatMaxItems
                : ConversationItemWindowTrimmer.AgentMaxItems);
        _stream.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName); //状态位原名转发给绑定
        _stream.ReturnedToLatest += () => ReturnedToLatest?.Invoke();
        SearchNavigator = new ConversationSearchNavigator(Items, _stream.Pager, () => CurrentSession?.History,
            () => IsSessionIdle && !IsCompacting);

        var agentSetting = AgentSettingConfig.Current;
        // 工作目录选择器要在最早构造:它持有那份状态,后面几处都从它读。
        // 新会话不再带全局默认工作目录:未选时由选择器自己决定(空态),用户在会话内指定。
        long workspaceBegin = StartupPhaseProbe.Begin();
        Workspace = new WorkspacePickerViewData(null, OnWorkspacePathChanged,
            path => Group?.ConfirmWorkspaceChangeAsync(path) ?? Task.FromResult(true));
        Worktree = new WorktreePickerViewData(
            () => CurrentSession is { } session ? GroupChatSessions.WorkspaceOf(session) : Workspace.Path,
            () => CurrentSession,
            () => IsSessionIdle);
        SessionModel = new SessionModelViewData(() => CurrentMeta, () => _isLoadingSession, OnSessionModelChanged,
            () => InlineImageDegrading.CountIn(CurrentSession?.History));
        SessionModel.Refresh();
        // 供应商额度读数。放在 SessionModel 之后建：它的目标解析要读那份面板的草稿，
        // 而订阅读数那一刻会立刻取一次（挂在公共调度器上），早建会读到还没准备好的状态
        ProviderStatus = new ProviderStatusViewData(
            () => ProviderStatusContextFactory.TryCreate(EffectiveStatusModel()), ProviderStatusService.Shared);
        // 会话换模型（钉选变了或全局换了）→ 读数当场改口径
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionModelLabel)) ProviderStatus.Pump();
        };
        StartupPhaseProbe.End("vm/sub:workspace+sessionmodel", workspaceBegin);

        _transcript = new ConversationTranscript(Items, () => ConversationItemFactory.CreateAssistant(_currentCharacter),
            pattern => CurrentSession?.AddSessionApprovedShellPattern(pattern),
            SessionPaths,
            createUserItems: _history.CreateUserItems,
            sessionIdSource: () => CurrentSession?.SessionId,
            approveExtension: extension => CurrentSession?.SetSessionApprovedExtension(extension, true),
            // 卡片与规则侧同一份界内判据：worktree 里的文件页面不该被标成「每次都问」
            worktreeGrantsSource: () => CurrentSession?.SnapshotSessionApprovedWorktreeRoots(),
            sink: ItemSink,
            // 登记守卫按主工作区，active worktree 时与有效目录不同（与规则侧 grantWorkspaceRoot 同源）
            grantWorkspaceRootSource: () => CurrentSession is { } session ? GroupChatSessions.WorkspaceOf(session) : null);
        // 用量不经转录器转发:运行侧看得见同一条内容流,由它记账并写回会话本体,
        // 这里只负责把数字刷到界面上(UsageObserved 通知)
        _transcript.HousekeepingToolCalled += () => _ = RefreshTodosAsync();
        _transcript.ToolCallCompleted += name =>
        {
            if (name is WorktreeTools.CreateToolName or WorktreeTools.SetToolName or WorktreeTools.UseToolName
                or WorktreeTools.RemoveToolName or WorktreeTools.ResetToolName)
                _ = Worktree.RefreshAsync();
        };
        _transcript.UserMessageRendered += Interjections.OnRendered;
        _approvalAdopter = new RegisteredApprovalAdopter(_transcript, () => CurrentMeta?.SessionId, () => CurrentSession);
        _transcript.SubSessionAttached += RefreshSubSessionApprovalWait;
        _transcript.MessageBoundaryReached += OnMessageBoundaryReached;
        _driver = new TurnDriver(_transcript, Usage.Ledger, OnTurnNotice);
        _turns = new ConversationTurnRunner(this, _driver, _transcript);
        _handoffWriting = new HandoffWritingPlaceholder(Items, () => ScrollToEnd = true);
        // 观察别人驱动的那一轮时用它:内核仍是 _transcript,所以自己驱动时会被去重掉(见 LiveTurnStream)
        // 登记在册的才放行审批请求——嵌套审批的卡只该在子窗口弹,普通会话的观察窗弹出来也没人听
        _signalHandlers = new SessionSignalHandlers(_turns.ResolveApprovalsAsync, OnSessionHistoryAppended,
            OnSessionHistoryReplaced, OnObservedTurnEnded,
            new LiveObserverSink(_transcript, _approvalAdopter.AllowsObservedApproval), _transcript,
            OnSpeechRequested, _turns.NotifyApprovalsSettled);
        _sessionSignals = new ConversationSessionSignals(_signalHandlers);
        _driver.StateChanged += OnDriverStateChanged;
        PendingWork.Changed += OnPendingWorkChanged;
        SessionManager.Instance.Running.StateChanged += OnSessionRunStateChanged;
        SessionManager.Instance.SessionUsageReported += OnSessionUsageReported;

        _permissionModeIndex = Math.Clamp(agentSetting.DefaultPermissionModeIndex, 0, 2);
        // 新会话一律从执行模式起步:全局默认计划模式已删除,切计划模式是会话内的手动动作
        _currentMode = EAgentMode.Execute;

        _isPlaintext = ChatSettingConfig.Current.IsChatPlainText;
        _isAutoCollapseThinking = ChatSettingConfig.Current.IsChatAutoCollapseThinking;
        _transcript.AutoCollapseThinking = _isAutoCollapseThinking;
        Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CanRegenerate));

        // 这两个全局单例的事件必须能反注销,所以走具名方法而不是 lambda:
        // 本类现在是每会话一个实例、随会话切换来去,挂了不卸就是一路泄漏
        LlmManager.Instance.OnCurrentModelChanged += OnCurrentModelChanged;
        LocalizationManager.Instance.LanguageChanged += OnLanguageChanged;
        // 工作目录卡上的项目色要跟随主题（与左侧列表条目同一套刷新手势，见 SessionListModel）
        if (Application.Current is { } app) app.ActualThemeVariantChanged += OnWorkspaceThemeVariantChanged;
        InputPlaceholder = Loc.Text(_inputPlaceholderKey);
        StartupPhaseProbe.End("vm/ctor", ctorBegin);
    }

    /// <summary>
    /// 弃用本实例：反注销全局事件、弃用运行侧（它会取消正在跑的那一轮）。
    ///
    /// 只取消、不在这里补写取消结果——运行循环还活着，它自己会在取消分支里收尾。
    /// 要在进程即将消失时同步补写的场合用 <see cref="TurnDriver.SettleAllForShutdown"/>。
    /// </summary>
    public void Dispose()
    {
        // 实时语音退出只停听与念，不取消仍在跑的 Agent 轮（让它正常落盘）
        StopRealtimeIfHosting();
        if (_realtimeVoice != null) _realtimeVoice.StateChanged -= OnRealtimeStateChanged;
        _readAloud?.Dispose();
        // 实例被弃用前把草稿落盘(静默,不动列表排序;没改就不写)。此后恢复靠会话头上的 ComposerDraft
        CurrentSession?.SaveDraft();

        LlmManager.Instance.OnCurrentModelChanged -= OnCurrentModelChanged;
        ProviderStatus.Dispose(); //从公共调度器退订：这份读数随会话视图模型一起走
        SessionModel.Dispose();
        LocalizationManager.Instance.LanguageChanged -= OnLanguageChanged;
        if (Application.Current is { } app) app.ActualThemeVariantChanged -= OnWorkspaceThemeVariantChanged;
        _transcript.SubSessionAttached -= RefreshSubSessionApprovalWait;
        _transcript.MessageBoundaryReached -= OnMessageBoundaryReached;
        _approvalAdopter.Dispose();
        Group?.Dispose();
        GroupMember?.Dispose();
        Artifacts?.Dispose();
        _driver.StateChanged -= OnDriverStateChanged;
        PendingWork.Changed -= OnPendingWorkChanged;
        SessionManager.Instance.Running.StateChanged -= OnSessionRunStateChanged;
        SessionManager.Instance.SessionUsageReported -= OnSessionUsageReported;
        _sessionSignals.Dispose();
        // 执行者归会话所有、比本视图活得久,回调不摘就是一路泄漏到已销毁的视图上
        if (CurrentRunner is { } runner) runner.BusyChanged = null;
        _turns.CancelPreparing();
        Usage.Dispose();
        Budget.Dispose();
        Search.Dispose();
        _driver.Dispose();
        MemoryPanel?.Detach();
        _runTimer?.Stop();
        _runTimer = null;
    }

    /// <summary>从旧消息那段回到了最新（视图据此把视口贴回底部）</summary>
    public event Action? ReturnedToLatest;

    // 显式实现:这五件事是给消息级操作用的,不该混进本类给界面绑定的公开面
    /// <inheritdoc />
    ChatSession? IConversationItemActionHost.Session => CurrentSession;

    /// <inheritdoc />
    bool IConversationItemActionHost.IsGenerating => IsGenerating;

    /// <inheritdoc />
    void IConversationItemActionHost.Rerun(ChatMessage? input)
    {
        ScrollToEnd = true;
        _ = _turns.RunAsync(input, input == null ? string.Empty : ChatMessageDisplay.TextOf(input));
    }

    /// <inheritdoc />
    void IConversationItemActionHost.NotifySessionsChanged() => SessionsChanged?.Invoke();

    /// <inheritdoc />
    void IConversationItemActionHost.NotifyItemsWired() => OnPropertyChanged(nameof(CanRegenerate));

    /// <inheritdoc />
    void IConversationItemActionHost.NoteHistoryRemoved(IReadOnlyCollection<int> removedIndices)
    {
        _stream.NoteRemoved(removedIndices);
        Search.NotifyHistoryChanged();
    }

    ChatSession? IAttachmentTrayHost.Session => CurrentSession;

    // 发图退路按会话形态判（ADR 0050）：普通对话形态的会话不挂识图工具，图片照样会白发
    bool IAttachmentTrayHost.HasVisionFallback => VisionFallback.HasFallback(IsAgentSession, SessionCharacter.Tools);


    /// <inheritdoc />
    string? IConversationTurnHost.CurrentSessionId => CurrentMeta?.SessionId;

    /// <inheritdoc />
    ChatSession? IConversationTurnHost.CurrentSession => CurrentSession;

    /// <inheritdoc />
    Task<ChatSession> IConversationTurnHost.EnsureSessionAsync(string titleSeed, CancellationToken cancellationToken) =>
        EnsureSessionAsync(titleSeed, cancellationToken);

    /// <inheritdoc />
    void IConversationTurnHost.OnSessionEnsured() => Tray.FlushOwnedFiles();

    /// <inheritdoc />
    void IConversationTurnHost.NotifyPreparingChanged() => NotifyRunStateChanged();

    /// <inheritdoc />
    void IConversationTurnHost.ShowError(string message) => ItemSink.Add(new ErrorItem { Message = message });

    // 显式实现:会话流要的只是这几个窄依赖,不该把整个视图模型暴露给开窗、裁剪与对账
    /// <inheritdoc />
    ChatSession? IConversationStreamHost.CurrentSession => CurrentSession;

    /// <inheritdoc />
    bool IConversationStreamHost.IsSessionIdle => IsSessionIdle;

    /// <inheritdoc />
    bool IConversationStreamHost.IsSessionLoading => IsSessionLoading;

    /// <inheritdoc />
    bool IConversationStreamHost.IsDisplayed => IsDisplayed;

    /// <inheritdoc />
    bool IConversationStreamHost.IsStuckToBottom => IsStuckToBottomSource?.Invoke() ?? true;

    /// <inheritdoc />
    bool IConversationStreamHost.IsTurnRunning => CurrentSession?.LiveTurn.IsTurnRunning == true;

    /// <inheritdoc />
    string? IConversationStreamHost.SessionId => CurrentMeta?.SessionId;

    /// <inheritdoc />
    IReadOnlyList<ChatMessage> IConversationStreamHost.History =>
        ConversationWindowHistory.Choose(CurrentRunner?.GetHistory(), CurrentSession);

    /// <inheritdoc />
    List<ConversationItemBase> IConversationStreamHost.BuildItems(IReadOnlyList<ChatMessage> history,
        int from, int to) => _history.Build(history, from, to);

    /// <inheritdoc />
    List<ConversationItemBase> IConversationStreamHost.BuildLiveTailItems(IReadOnlyList<ChatMessage> history,
        int from, int to) => _history.Build(history, from, to, liveTail: true);

    /// <inheritdoc />
    bool IConversationStreamHost.SettleStreamedItems(IReadOnlyList<ChatMessage> history)
    {
        bool settled = _itemActions.WireStreamed(history);
        // 来源配好才认得出消息;旁观别人那一轮的思考卡与工具卡此刻改读驱动方落盘的耗时
        ThinkingItem.AdoptPersistedStats(Items);
        ToolCallItem.AdoptPersistedDurations(Items);
        return settled;
    }

    /// <inheritdoc />
    void IConversationStreamHost.RefreshTokenUsage() => Usage.Refresh();

    /// <summary>
    /// 当前会话本体。只查已加载缓存而不走 <c>Load</c>：这里是高频路径（绑定 getter、事件回调），
    /// <c>Load</c> 顺带的冷历史卸载可能同步写盘。本体在装载 / 新建时已进缓存，会话被删后为 null
    /// </summary>
    private ChatSession? CurrentSession =>
        CurrentMeta == null ? null : SessionManager.Instance.GetLoaded(CurrentMeta.SessionId);

    /// <summary>当前会话的执行者(会话本体持有);无会话为 null</summary>
    private ICharacterRunner? CurrentRunner => CurrentSession?.Runner;

    /// <summary>
    /// 当前有效模型的上下文上限，用量分母与能力面板共用。每次现读：顶栏换模型不重建 agent，缓存就是过期的分母。
    ///
    /// 取的是<b>真正会发请求的那个模型</b>，而不是会话钉着的那个名字——会话钉着一个没在跑的本地模型时，
    /// 后者仍在、但它的上限会落到本地兜底 8192，进度条于是一屏之外就"满了"，
    /// 而请求实际发给的是另一个模型。判据与请求路径同一条，见 <c>LazyChatClient.ServingModel</c>。
    ///
    /// 再与<b>会话自设上限</b>取小（<see cref="SessionContextBudget"/>）：那是同一个分母的另一半，
    /// 交接与压缩读的也是它，两边各读各的就会出现「环显示 40%、交接按 128k 判」
    /// </summary>
    private int ContextLength() =>
        SessionContextBudget.Resolve(ModelContextLength(), CurrentSession?.ContextLengthOverride ?? 0);

    /// <summary>当前模型的真实窗口，不受会话自设上限影响——上限设置面板拿它当可调上界</summary>
    private int ModelContextLength() =>
        LazyChatClient.ServingModel(CurrentSession?.ChatModelRunningData, LlmManager.Instance.CurrentRunningModel)
            ?.ContextLength ?? 0;
}
