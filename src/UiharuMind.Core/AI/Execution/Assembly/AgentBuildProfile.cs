/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Memory;
using UiharuMind.Core.Configs;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.ImageGeneration;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 构建 HarnessAgent 的配置：调用方交进来的那一份。
///
/// 这里只放<b>调用方知道而装配问不出来</b>的东西——角色、工作目录、权限档，
/// 以及几个每次请求现取的活钩子（会话模型/知识库/shell 放行来源、过程上报口）。
/// 装配还需要的其余事实（沙箱目录、工作区说明、技能源、MCP 工具集…）
/// 由 <see cref="AgentAssemblyPlan"/> 自己去解析，不劳调用方填。
/// </summary>
public class AgentBuildProfile
{
    /// <summary>
    /// 驱动整个装配的角色：<see cref="CharacterData.IsAgent"/> 决定是否装配工具与工作目录，
    /// Template 与对话模板决定系统提示。装配形态由 <see cref="EffectiveIsAgentForm"/> 决定。
    /// </summary>
    public required CharacterData Character { get; init; }

    /// <summary>
    /// 会话形态：是否为 agent 形态（ADR 0050）。<c>null</c> = 未定格，跟角色身份。
    /// 从普通对话侧发起的会话可显式为 <c>false</c>——agent 卡开成普通对话 = 走 prompt-only 管线，
    /// 不装配任何工具与工作目录。
    /// </summary>
    public bool? IsAgentForm { get; init; }

    /// <summary>有效形态：未定格时跟角色身份</summary>
    public bool EffectiveIsAgentForm => IsAgentForm ?? Character.IsAgent;

    /// <summary>
    /// 这次装配服务的会话标识；无会话（能力预览）时为空串。
    /// 子代理派活时要据此把子会话认回派活者（<c>ParentSessionId</c>）。
    /// </summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>
    /// 会话亲和值：由会话一次性给出（<see cref="ChatSession.CacheAffinity"/>），这里只做搬运——
    /// 同一会话的主代理请求与旁路请求必须拿同一个值，落到不同副本上比不带亲和更糟。
    /// 无会话（能力预览）为 null。子会话用自己的，不继承父会话（工具集与角色卡都可能不同，
    /// 前缀从第一个 token 就分叉）。
    /// </summary>
    public string? CacheAffinity { get; init; }

    /// <summary>绑定的工作目录（主工作区）;为空表示通用助手模式(文件/shell 工具落到沙箱目录)</summary>
    public string? WorkspacePath { get; init; }

    /// <summary>
    /// 活的有效工作目录来源：每次现取当前生效的 worktree 或主工作区（<c>ChatSession.EffectiveWorkingDirectory</c>）。
    /// <b>不进 <see cref="AgentAssemblyFacts"/></b>——切换 worktree 不改系统提示与工具定义，前缀缓存不失效。
    /// 为 null 时退回 <see cref="WorkspacePath"/>
    /// </summary>
    public Func<string>? EffectiveWorkingDirectorySource { get; init; }

    /// <summary>派活者此刻激活的 worktree 根；子代理据此继承同一条工作目录（空串 = 主工作区）</summary>
    public Func<string?>? ActiveWorktreeRootSource { get; init; }

    /// <summary>
    /// 子会话身份。非 null 表示这次装配的是一个<b>子代理</b>，
    /// 装配走 <c>SubAgentAssembly</c> 而不是主代理那条路。
    ///
    /// 必须由会话字段推出、不能由调用方临时决定：重开一个子会话续跑时没人再传参数，
    /// 而按主代理那条路重建出来的 agent 能力更大——正是不变量禁止的那件事。
    /// </summary>
    public SubAgentIdentity? SubAgent { get; init; }

    /// <summary>权限档</summary>
    public EAgentPermissionMode PermissionMode { get; init; } = EAgentPermissionMode.AutoEdit;

    /// <summary>预授权 shell 命令模式(定时任务无人值守用)</summary>
    public IReadOnlyList<string>? PreAuthorizedShellPatterns { get; init; }

    /// <summary>是不是定时任务的无头运行（见 <see cref="ChatSession.IsScheduledRun"/>）</summary>
    public bool IsScheduledRun { get; init; }

    /// <summary>
    /// 此刻没人在场的来源：定时运行、被定时运行的会话派出（子代理跟着派活者），或所在的群在离席。
    /// <b>动态求值</b>：离席可能在一轮中途开始或结束，审批规则要现问。
    /// 那一刻「只认扩展不再询问」那一档一律拒（见 <see cref="ExtensionRiskContext.IsUnattended"/>）：
    /// 没人能去勾，而默认放行比停下来更糟。
    ///
    /// <b>刻意不包含唤醒轮</b>（SendMessage 投递目标会话的单聊轮）：那一轮是用户主动发起的，
    /// 且本就为无人岗干活设计——里面拒掉就什么都干不成，而不是「多问一次」。所以它按会话同意口径走：
    /// 勾过「扩展不再询问」就放行。离席不同：那是用户离开了、会话自己继续跑，勾选可能是很久以前的事
    /// </summary>
    public Func<bool>? UnattendedSource { get; init; }

    /// <summary>
    /// 离席探针：某个群壳 id 此刻是不是在群离席中（由 <c>GroupAwayController</c> 初始化时接上）。
    /// 规则在运行期现问；测试与没建离席控制器的环境为 null，按「有人在」处理。
    /// 只传群 id 是为了与 <see cref="IsAway"/> 同形——探针方不必碰会话对象
    /// </summary>
    public static Func<string, bool>? AwayProbe { get; set; }

    /// <summary>
    /// 群场景段正文（ADR 0048）；不是群成员为空串。两种形态都有：场景是「我在哪、有谁在」，
    /// 与装不装工具无关。它随群名、名单、主持人变，所以也进装配快照
    /// </summary>
    public string GroupScene { get; init; } = string.Empty;

    /// <summary>是不是群的化身会话（ADR 0055）：也有群场景段，但不往群里发言、多挂一把结束离席</summary>
    public bool IsGroupAvatar { get; init; }

    /// <summary>
    /// 化身职责的统一注入正文（ADR 0055 修订）；不是化身为空串。挂哪张角色卡只决定人格，
    /// 职责一律这一份（<see cref="Group.GroupAvatarDuties"/>），随用户名变，所以也进装配快照
    /// </summary>
    public string AvatarDuties { get; init; } = string.Empty;

    /// <summary>是不是（在场的）群成员会话：挂群发言工具。化身不算——它说完的话由离席以用户的名义发</summary>
    public bool IsGroupMember => GroupScene.Length > 0 && !IsGroupAvatar;

    /// <summary>本次装配实际生效的能力配置，见 <see cref="EffectiveTools"/></summary>
    public AgentToolConfig Tools => EffectiveTools(Character, GroupScene);

    /// <summary>额外的提示词模板参数(会话的 CustomParams)</summary>
    public IReadOnlyDictionary<string, object?>? PromptArguments { get; init; }

    /// <summary>
    /// 会话级模型来源。会话可绑定专属模型(如识图技能解析出的视觉模型),
    /// 惰性客户端每次请求时经此取值,优先于全局当前模型;为空则只用全局模型。
    /// </summary>
    public Func<ModelRunningData?>? SessionModelSource { get; init; }

    /// <summary>
    /// 会话自设的上下文上限来源（0 = 跟随模型窗口）。压缩水位每次触发时现读，
    /// 用户在会话里调完立即生效、不必重建装配。与 <see cref="SessionModelSource"/> 同一套理由：
    /// 装配只在切工作区/权限档时重建，而这些值随时会变
    /// </summary>
    public Func<int>? ContextLengthOverrideSource { get; init; }

    /// <summary>
    /// 会话级知识库来源(KnowledgeSearch 工具执行时解析,锁定当前挂接会话的单库)
    /// </summary>
    public Func<MemoryData?>? SessionKnowledgeSource { get; init; }

    /// <summary>
    /// 会话级 shell 放行模式来源(审批规则每次执行时解析,
    /// 用户点"记住同类命令"后立即生效,无需重建装配)
    /// </summary>
    public Func<IReadOnlyList<string>?>? SessionShellApprovalSource { get; init; }

    /// <summary>
    /// 本会话放行过的扩展名来源（审批规则每次执行时解析，ADR 0079）。定时运行恒为「全部」：
    /// 任务是用户自己排的，无人值守时问了也没人点；硬问的照旧拒
    /// </summary>
    public Func<IReadOnlyList<string>?>? SessionExtensionApprovalSource { get; init; }

    /// <summary>
    /// 本会话登记的 worktree 根来源（审批规则每次执行时解析；worktree 扩展写入，
    /// 变化无需重建装配、不动系统提示）。子代理与群成员经 <see cref="WithInheritedWorktreeRoots"/> 继承。
    /// 登记带工作区：换绑后旧登记自动失效
    /// </summary>
    public Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? SessionWorktreeRootsSource { get; init; }

    /// <summary>
    /// 权限档来源（审批规则每次判断时现取；中途改档下一条调用即生效）。为 null 时用 <see cref="PermissionMode"/>
    /// </summary>
    public Func<EAgentPermissionMode>? PermissionModeSource { get; init; }

    /// <summary>
    /// 一次委派开始时把子会话标识交给界面（参数为工具调用标识与子会话标识）。
    /// 为空表示没有界面在看——见 <see cref="ToolCall.SubSessionStartedContent"/>。
    /// </summary>
    public Action<string, string>? SubSessionStarted { get; init; }

    /// <summary>
    /// 生图进度交给界面（参数为工具调用标识与进度）。为空表示没有界面在看——见 <see cref="ToolCall.ImageProgressContent"/>
    /// </summary>
    public Action<string, ImageProgress>? ImageProgressReported { get; init; }

    /// <summary>
    /// 本轮有没有人看着（界面在渲染）。无人值守（定时任务）为 false。
    /// 子代理的墙钟上限据此分档——有人看着就按得动停止，没人看着才需要兜底。
    ///
    /// 是个 <c>Func</c> 而不是 <c>bool</c>：工具在装配时创建一次、跨轮次复用，
    /// 而"这一轮有没有人看着"每轮由 <c>TurnDriver</c> 交进来。
    /// </summary>
    public Func<bool>? IsAttendedSource { get; init; }

    /// <summary>
    /// 把一段话交给界面念（<c>Speak</c> 工具）；没有会话（编辑页预演）为 null，不挂这个工具
    /// </summary>
    public Func<SpeechRequest, Task<bool>>? SpeechSink { get; init; }

    /// <summary>
    /// 实际生效的能力配置。群成员不委派（ADR 0046 修订）：群里的话是说给全群的，
    /// 派出去的子代理群里看不见、群视图停不了，它的报告还会被当成用户的话。
    /// 快照与装配都经这一处，判据不会两边漂移
    /// </summary>
    /// <param name="character">角色</param>
    /// <param name="groupScene">群场景段；不是群成员为空串</param>
    /// <returns>能力配置</returns>
    public static AgentToolConfig EffectiveTools(CharacterData character, string groupScene) =>
        groupScene.Length > 0 ? character.Tools.WithoutDelegation() : character.Tools;

    /// <summary>
    /// 本次装配面对的模型：会话绑定的优先，回落全局有效模型（还没选过时就是首个请求会自动挑的那个）。
    /// 与 <c>LazyChatClient</c> 同一解析次序——识图工具挂不挂由它定，
    /// <see cref="AgentAssemblyFacts"/> 与 <see cref="AgentAssemblyPlan"/> 都读这一份。
    /// </summary>
    /// <returns>当前模型；一个都没有则为 null</returns>
    public ModelRunningData? ResolveCurrentModel()
    {
        return SessionModelSource?.Invoke() ?? LlmManager.Instance.EffectiveGlobalModel;
    }

    /// <summary>
    /// 本会话的产出目录名（相对 <c>AgentOutputLayout.RootPath</c>）；无会话时为空串。
    ///
    /// 只带名字不带完整路径，是因为<b>建目录是副作用</b>，只允许发生在
    /// <c>AgentAssemblyPlan.Resolve</c> 里。名字随<b>工作区</b>变（改名不再影响，
    /// 房间名只认 id8，见 ADR 0026），因此它也进装配快照——提示词里逐字写着这个路径，
    /// 换了工作区不重建就等于告诉模型一个已经不用的目录。
    /// </summary>
    public string OutputFolderName { get; init; } = string.Empty;

    /// <summary>
    /// 从会话构造。<b>「会话的哪些字段进装配」只有这一处定义</b>——
    /// 快照与装配都从产出的 profile 出发，因此这里漏一个字段，两边会一起漏，
    /// 而不会像从前那样一边读到、另一边读不到（子智能体名单就是这么漏的）。
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="sessionModelSource">会话级模型来源</param>
    /// <param name="sessionKnowledgeSource">会话级知识库来源</param>
    /// <param name="sessionShellApprovalSource">会话级 shell 放行模式来源</param>
    /// <param name="isAttendedSource">本轮有没有人看着</param>
    /// <param name="sessionExtensionApprovalSource">会话放行过的扩展名来源</param>
    /// <param name="sessionWorktreeRootsSource">会话登记的 worktree 来源</param>
    /// <returns>构建配置</returns>
    public static AgentBuildProfile FromSession(ChatSession session,
        Func<ModelRunningData?>? sessionModelSource = null,
        Func<MemoryData?>? sessionKnowledgeSource = null,
        Func<IReadOnlyList<string>?>? sessionShellApprovalSource = null,
        Func<bool>? isAttendedSource = null,
        Action<string, string>? subSessionStarted = null,
        Action<string, ImageProgress>? imageProgressReported = null,
        Func<IReadOnlyList<string>?>? sessionExtensionApprovalSource = null,
        Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? sessionWorktreeRootsSource = null)
    {
        return new AgentBuildProfile
        {
            Character = session.CharacterData,
            SessionId = session.SessionId,
            CacheAffinity = session.CacheAffinity,
            IsAgentForm = session.IsAgentForm,
            // 群成员的工作区与权限档跟群走，现取、不存副本（GroupChatSessions.WorkspaceOf / PermissionOf）
            WorkspacePath = GroupChatSessions.WorkspaceOf(session),
            EffectiveWorkingDirectorySource = () => session.EffectiveWorkingDirectory,
            ActiveWorktreeRootSource = () => session.EffectiveWorktreeRoot(),
            SubAgent = session.IsSubSession
                ? new SubAgentIdentity(session.ParentSessionId!, session.SubAgentType, session.SubAgentName, session.SubAgentRole)
                : null,
            PermissionMode = (EAgentPermissionMode)Math.Clamp(GroupChatSessions.PermissionOf(session), 0, 2),
            PermissionModeSource = () => (EAgentPermissionMode)Math.Clamp(GroupChatSessions.PermissionOf(session), 0, 2),
            PreAuthorizedShellPatterns = session.PreAuthorizedShellPatterns,
            IsScheduledRun = session.IsScheduledRun,
            UnattendedSource = () => session.IsScheduledRun || DispatchedByScheduledRun(session) ||
                                     AwayProbe?.Invoke(session.GroupId ?? session.SessionId) == true,
            PromptArguments = session.CustomParams,
            GroupScene = GroupSceneSource.For(session),
            IsGroupAvatar = session.IsGroupAvatar,
            AvatarDuties = session.IsGroupAvatar
                ? GroupAvatarDuties.Build(CharacterManager.Instance.UserCharacterName)
                : string.Empty,
            // 子会话的产出目录跟随派活者:派活时把主代理的目录名固化在子会话上,
            // 于是子代理的产出直接落主代理会话的目录(见 ChatSession.ParentOutputFolderName)。
            // 旧存档没有这个值,回退子会话自己的目录。
            // 群成员共用群壳那一间:一起干的活落在一处,产物不必从五个目录里拼;群删了房间随之删
            OutputFolderName = OutputFolderNameOf(session),
            SessionModelSource = sessionModelSource,
            ContextLengthOverrideSource = () => session.ContextLengthOverride,
            SessionKnowledgeSource = sessionKnowledgeSource,
            SessionShellApprovalSource = sessionShellApprovalSource,
            SessionExtensionApprovalSource = session.IsScheduledRun
                ? static () => [ExtensionCalls.AllExtensions]
                : WithInheritedApprovals(session, sessionExtensionApprovalSource),
            // 子代理/群成员沿用派活者/群壳登记的 worktree；登记带工作区，审批按当前工作区过滤
            SessionWorktreeRootsSource = WithInheritedWorktreeRoots(session, sessionWorktreeRootsSource),
            IsAttendedSource = isAttendedSource,
            SubSessionStarted = subSessionStarted,
            ImageProgressReported = imageProgressReported,
            SpeechSink = session.RequestSpeechAsync,
        };
    }

    // 子会话沿用派活者那个会话放行过的扩展：用户在主会话里点过「本会话允许 browser」，派出去的子代理不该再问一遍。
    // 群成员沿用群壳的：与权限档同一口径跟群走，群视图里勾的「扩展不再询问」才对成员生效
    private static Func<IReadOnlyList<string>?>? WithInheritedApprovals(ChatSession session,
        Func<IReadOnlyList<string>?>? own)
    {
        string? inheritedFrom = session.IsSubSession ? session.ParentSessionId : session.GroupId;
        if (inheritedFrom == null) return own;
        return () =>
        {
            IReadOnlyList<string> inherited = InheritedApprovals(inheritedFrom);
            return [..own?.Invoke() ?? [], ..inherited];
        };
    }

    // 派活者/群壳那份放行名单：本体在内存里就读它（最新），否则读索引里那一份冗余。
    // GetLoaded 只回答已加载的，而群壳刚启动时没加载过、跑一阵也可能被冷历史卸载请出内存——
    // 那时名单就成了空的，用户勾了「扩展不再询问」的群却按「没勾」处理，每个扩展调用都弹卡。
    // 索引是纯内存读，不进审批热路径的读盘/写盘（与 GetLoaded 同一代价量级）。
    // 已知边界：索引随本进程的写同步，但不对另一实例的改动做文件戳比对——多实例共享档案时，
    // 别处去勾后这边可能还按旧名单放行到下次落盘/重载（索引本就是可重建的缓存，与其它 meta 字段同一口径）
    private static IReadOnlyList<string> InheritedApprovals(string sessionId)
    {
        if (SessionManager.Instance.GetLoaded(sessionId) is { } from)
        {
            // 定时运行的「全部」不落在名单里（见 FromSession），它派出去的子代理要单独补上
            return from.IsScheduledRun ? [ExtensionCalls.AllExtensions] : from.SnapshotSessionApprovedExtensions();
        }

        return SessionManager.Instance.GetMeta(sessionId)?.SessionApprovedExtensions ?? [];
    }

    // 子代理跟着派活者：定时任务派出去的活同样没人看着。派活者一般还在内存里（子代理就是它那一轮里派出的，
    // _loaded 不抽实例）；但它被释放后接着跑的子代理要能从索引那一份读懂——否则语义会退化成「有人在」
    private static bool DispatchedByScheduledRun(ChatSession session) =>
        session.IsSubSession && session.ParentSessionId is { Length: > 0 } parent &&
        (SessionManager.Instance.GetLoaded(parent)?.IsScheduledRun ??
         SessionManager.Instance.GetMeta(parent)?.IsScheduledRun == true);

    /// <summary>
    /// 这个会话<b>事实上</b>会放行哪些扩展：自己的加上继承来的（群成员看群壳、子代理看派活者）。
    /// 给界面侧的只读展示用——群成员自己的名单永远是空的（勾选跟群走），
    /// 状态灯假设只读自己那份就会显示成「未勾」，而实际早已放行
    /// </summary>
    /// <param name="session">会话</param>
    /// <returns>放行名单（可能含 <c>*</c>）</returns>
    public static IReadOnlyList<string> EffectiveApprovalsOf(ChatSession session)
    {
        List<string> merged = [..session.SnapshotSessionApprovedExtensions()];
        string? inheritedFrom = session.IsSubSession ? session.ParentSessionId : session.GroupId;
        if (inheritedFrom != null) merged.AddRange(InheritedApprovals(inheritedFrom));
        return merged;
    }

    // 子代理/群成员沿用派活者登记的 worktree：主代理建好 worktree 后派活，子代理不必再设置一次；
    // 子代理自己要换别的 worktree 时，它自己的登记并进来（自己的优先，按根去重）
    // 注意：定时运行不继承也不挂 worktree（WorktreeExtension.MountsIn 排除 ScheduledRun），
    // 这里对定时会话退化为只读自己的名单
    private static Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? WithInheritedWorktreeRoots(ChatSession session,
        Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? own)
    {
        string? inheritedFrom = session.IsSubSession ? session.ParentSessionId : session.GroupId;
        if (inheritedFrom == null) return own;
        return () =>
        {
            IReadOnlyList<ChatSession.SessionWorktreeGrant> inherited = SessionManager.Instance.GetLoaded(inheritedFrom)
                ?.SnapshotSessionApprovedWorktreeRoots() ?? [];
            IReadOnlyList<ChatSession.SessionWorktreeGrant> mine = own?.Invoke() ?? [];
            return [..mine, ..inherited.Where(x => !mine.Any(m => RootComparer.Equals(m.Root, x.Root)))];
        };
    }

    private static StringComparer RootComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// 界面侧解析这个会话工具调用里的路径（审批卡预演 diff）用的口径，与装配给工具的同源
    /// </summary>
    /// <param name="session">会话</param>
    /// <returns>路径解析口径</returns>
    public static AgentPathResolver PathResolverOf(ChatSession session)
    {
        string? workspace = GroupChatSessions.WorkspaceOf(session);
        string folder = OutputFolderNameOf(session);
        return new AgentPathResolver(session.EffectiveWorkingDirectory, AgentOutputLayout.GetRoomAbsolutePath(folder),
            MemoryLayout.GetMemoryDirectory(workspace, folder),
            transcriptPath: SessionManager.TranscriptPathOf(session.SessionId),
            worktreesRoot: WorktreeLayout.GetWorktreesRoot(workspace),
            workspaceRootSource: () => session.EffectiveWorkingDirectory);
    }

    /// <summary>
    /// 会话的草稿目录（产出落盘的那一间）：子代理落主会话那一间，群成员落群壳那一间
    /// </summary>
    /// <param name="session">会话</param>
    /// <returns>绝对路径</returns>
    public static string DraftRoomOf(ChatSession session) =>
        AgentOutputLayout.GetRoomAbsolutePath(OutputFolderNameOf(session));

    private static string OutputFolderNameOf(ChatSession session) =>
        session.IsSubSession && session.ParentOutputFolderName is { Length: > 0 }
            ? session.ParentOutputFolderName
            : AgentOutputLayout.GetFolderName(GroupChatSessions.WorkspaceOf(session), session.GroupId ?? session.SessionId);

    /// <summary>
    /// 从<b>尚不存在的会话</b>构造：智能体页的会话是懒建的，首轮发送前没有 <see cref="ChatSession"/>，
    /// 但界面此时就要回答「这个会话会挂上什么、占多少」。
    ///
    /// 只有角色、工作区、权限档与形态四项——它们正是<see cref="FromSession"/>里
    /// 会影响装配产物的那几项；其余（自定义模板参数、会话级模型/知识库、过程上报口）
    /// 要么此刻还不存在，要么只影响运行不影响挂了什么。
    /// </summary>
    /// <param name="character">将要使用的角色</param>
    /// <param name="workspacePath">将要绑定的工作目录</param>
    /// <param name="permissionModeIndex">权限档序号（越界自动收进合法范围，同 <see cref="FromSession"/>）</param>
    /// <param name="isAgentForm">会话形态；null = 跟角色身份</param>
    /// <param name="groupScene">群场景段正文（群成员预估占用时带上）；否则空串</param>
    /// <param name="avatarDuties">化身职责正文（化身预估占用时带上）；否则空串</param>
    /// <returns>构建配置</returns>
    public static AgentBuildProfile FromDraft(CharacterData character, string? workspacePath,
        int permissionModeIndex, bool? isAgentForm = null, string groupScene = "", string avatarDuties = "")
    {
        return new AgentBuildProfile
        {
            Character = character,
            WorkspacePath = workspacePath,
            PermissionMode = (EAgentPermissionMode)Math.Clamp(permissionModeIndex, 0, 2),
            IsAgentForm = isAgentForm,
            GroupScene = groupScene,
            AvatarDuties = avatarDuties,
        };
    }
}

/// <summary>
/// 子会话的身份：它由谁派活、装配成哪一种子代理、点名了哪个子智能体、给了什么主题。
/// 全部来自会话本体的持久化字段，重开即可原样重建。
/// </summary>
/// <param name="ParentSessionId">派活给它的那个会话</param>
/// <param name="Type">子代理档（通用 / 探索 / 评审 / 设计；脑经 BrainTool 另建）</param>
/// <param name="AgentName">被点名的子智能体名；空串为通用匿名子代理</param>
/// <param name="Role">派活时给的一句话主题名称；空串为未设定（命名保留：存档兼容）</param>
public sealed record SubAgentIdentity(string ParentSessionId, ESubAgentType Type, string AgentName, string Role = "");
