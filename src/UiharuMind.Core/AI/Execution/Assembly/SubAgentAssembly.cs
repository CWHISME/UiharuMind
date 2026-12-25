﻿/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution.Prompts;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.Browser;
using UiharuMind.Core.AI.Execution.Tools.Desktop;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.Configs;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 子代理那一摊：输入契约、工具创建、框架选项与提示词。
///
/// 独立成文件是因为它是<b>一个完整的小装配</b>——自己的能力交集规则、自己的权限边界、
/// 自己的身份与协作口径。混在工厂里时，这 200 行是「工厂到底有多大」里最难辨认的一块。
///
/// <b>工具纪律不在这里</b>：那一张段落清单两档共用（<see cref="ToolDisciplineSections"/>）。
/// 从前这边手写一套、主代理那边手写另一套，差异不是设计而是漂移——
/// 子代理拿着 Edit/Write 却从没收到修改纪律，工作目录在一边排最前、在这边排最后。
/// </summary>
internal static class SubAgentAssembly
{
    /// <summary>
    /// 子代理装配的输入。与 <see cref="AgentBuildProfile"/> 同一风格:把装配消费的东西列全,
    /// 使 <see cref="BuildSubAgentOptions"/> 成为不碰任何单例的纯函数。
    /// </summary>
    internal sealed record SubAgentAssemblyInput
    {
        /// <summary>
        /// 生效的能力配置。通用子代理即主代理那份;点名的子智能体是"它自己那份与主代理的交集"
        /// ——委派出去的不能比派活的能力更大
        /// </summary>
        public required AgentToolConfig Config { get; init; }

        /// <summary>
        /// 人格段（角色提示词）。点名的子智能体是它自己那张卡；通用子代理在用户指定了
        /// 默认角色卡时也是那张卡。都没有时为空串——此时身份由匿名身份句承担。
        /// </summary>
        public string Persona { get; init; } = string.Empty;

        /// <summary>
        /// 子智能体名(框架侧 agent 名);空串则用通用的 "SubAgent"
        /// </summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>文件工具的主工作区根目录</summary>
        public required string WorkingDirectory { get; init; }

        /// <summary>活的有效工作目录来源（active worktree 时现取）；为 null 用 <see cref="WorkingDirectory"/></summary>
        public Func<string>? EffectiveWorkingDirectorySource { get; init; }

        /// <summary>登记带的工作区守卫（主工作区）</summary>
        public string? GrantWorkspaceRoot { get; init; }

        /// <summary>
        /// 当前模型自带视觉:Read 直接附图;看不了图时识图另挂 AnalyzeImage。
        /// 只给模型事实,开关一律看 <see cref="Config"/>——匿名子代理那张身份卡上的 Tools 不参与计算
        /// </summary>
        public bool ModelSupportsVision { get; init; }

        /// <summary>
        /// 此刻真正发这一发的模型看不看得见图（每次现问，口径同 <see cref="ServingModelFacts"/>）。
        /// 给 Read 的「这张图已经在你眼前」判据用（<see cref="TurnAttachedImages"/>）。
        /// 派活前的探活输入不用给：那只数工具、不跑工具，工具行为从假变真没意义。
        /// <b>必须用子会话自己的模型源</b>，不能用派活者的：子代理可被指定另一个模型。
        /// </summary>
        public Func<bool>? SeesImagesNow { get; init; }

        /// <summary>配了生图模型</summary>
        public bool ImageModelsConfigured { get; init; }

        /// <summary>子会话 id:浏览器一个会话一个标签页;派活前的探测里为空串</summary>
        public string SessionId { get; init; } = string.Empty;

        /// <summary>浏览器宿主;为 null 时不挂浏览器</summary>
        public IBrowserHost? Browser { get; init; }

        /// <summary>桌面宿主;为 null 时桌面扩展列出但用不了</summary>
        public DesktopHost? Desktop { get; init; }

        /// <summary>子会话的角色(配音不点名时用它的声音);为 null 时不挂配音</summary>
        public CharacterData? Character { get; init; }

        /// <summary>继承自主代理的权限档,决定可变更工具挂不挂</summary>
        public EAgentPermissionMode PermissionMode { get; init; } = EAgentPermissionMode.ReadOnly;

        /// <summary>工作区说明文件内容(与主代理同一份 AGENTS.md);装配时只取有无——有就给指针</summary>
        public string WorkspaceInstructions { get; init; } = string.Empty;

        /// <summary>
        /// shell 工具。有生命周期的资源,故由调用方创建并负责释放,不在纯函数里造。
        /// 只在完全自动档才该传进来。
        /// </summary>
        public AITool? ShellTool { get; init; }

        /// <summary>实际解析出来的 shell 可执行路径;没挂 shell 则为 null</summary>
        public string? ShellBinary { get; init; }

        /// <summary>MCP 名单与桥接(与主代理同一份);探索档不给扩展,为空</summary>
        public McpToolSet Mcp { get; init; } = McpToolSet.Empty;

        /// <summary>无人值守 shell 预授权模式(与主代理同源)</summary>
        public IReadOnlyList<string>? PreAuthorizedShellPatterns { get; init; }

        /// <summary>会话级 shell 放行模式来源(与主代理同源)</summary>
        public Func<IReadOnlyList<string>?>? SessionShellApprovalSource { get; init; }

        /// <summary>会话放行过的扩展名来源(派活者那个会话的,ADR 0079)</summary>
        public Func<IReadOnlyList<string>?>? SessionExtensionApprovalSource { get; init; }

        /// <summary>会话登记的 worktree 来源(派活者那个会话的;子代理自己也能登记,合并生效)</summary>
        public Func<IReadOnlyList<ChatSession.SessionWorktreeGrant>?>? SessionWorktreeRootsSource { get; init; }

        /// <summary>无人在场的来源（定时运行、被它派出、群离席）：「只认扩展不再询问」那一档直接拒，与主会话同源</summary>
        public Func<bool>? UnattendedSource { get; init; }

        /// <summary>
        /// worktree 根（create 的默认落盘处）。审批按它与执行层同源展开 <c>$WORKTREES</c>；空串=没有
        /// </summary>
        public string WorktreesRoot { get; init; } = string.Empty;

        /// <summary>历史压缩策略(与主代理同一份);为 null 则不压缩</summary>
        public CompactionStrategy? Compaction { get; init; }

        /// <summary>子代理策略(类型、模型源、提示词侧重点);未传时用通用子代理</summary>
        public SubAgentProfile SubAgentProfile { get; init; } = SubAgentProfile.General;

        /// <summary>派活时给的一句话主题名称(可选);空串表示未设定。注入子代理的「# 主题」段</summary>
        public string Role { get; init; } = string.Empty;

        /// <summary>
        /// 采样参数(取子会话自己那张角色卡)。点名的即子智能体本人那张;匿名的即它实际沿用的那张。
        /// 为 null 时不发采样参数——测试手造输入沿用旧行为,生产路径(<see cref="BuildFromPlan"/>)
        /// 恒定赋值。从前这里根本没这一项:两处 <c>new ChatOptions</c> 裸建,
        /// 卡上的 temperature 改了也到不了子代理。
        /// </summary>
        public ChatPromptExecutionSettings? Sampling { get; init; }

        /// <summary>受管 Python 环境的产出目录(空串=环境未就绪)。子代理继承派活者会话的产出目录,产出直接落那里</summary>
        public string PythonOutputDirectory { get; init; } = string.Empty;

        /// <summary>产出房间目录名(派活者会话那一间)。审批把这一间视为界内,与 Python 环境是否就绪无关</summary>
        public string OutputFolderName { get; init; } = string.Empty;
    }

    /// <summary>
    /// 按一份<b>子会话</b>的装配计划直接造出子代理句柄。
    ///
    /// 与 <see cref="TryCreateTools"/> 的分工：那边是「主代理要委派工具」，
    /// 派活时在闭包里现装；这边是「一个子会话要跑自己的轮次」，走的是
    /// <c>AgentAssembler.Assemble</c> 的正规路径。两条路必须产出同一形状的 agent——
    /// 否则重开一个子会话续跑时，装配出来的能力会与它当初被派出去时不一致。
    ///
    /// 子会话的角色：点名的那一种就是子智能体本人（人格取它的，能力取交集）；
    /// 匿名的那一种角色沿用派活者（于是能力天然等于派活者那一份），但<b>人格必须为空</b>——
    /// 通用子代理不是派活者的分身。
    /// </summary>
    /// <param name="plan">子会话的装配计划（<c>Profile.SubAgent</c> 必须非空）</param>
    /// <returns>agent 句柄</returns>
    public static AgentHandle BuildFromPlan(AgentAssemblyPlan plan)
    {
        SubSessionAssembly assembled = BuildSubSessionAssembly(plan);
        // 模型走会话覆写(派活时已把解析结果钉在子会话上,见 SubAgentTool.ResolveSubAgentModelName)——
        // 与主代理同一条解析链,于是界面显示的模型与实际问话的那个<b>由构造保证一致</b>
        IChatClient client = new LazyChatClient(plan.Profile.SessionModelSource, plan.Profile.CacheAffinity);
        return AgentAssembler.BuildHandle(plan, client, assembled.Options, assembled.Shell);
    }

    /// <summary>子会话装配的产物：框架选项，以及要随句柄一同释放的 shell 执行器</summary>
    /// <param name="Options">框架选项</param>
    /// <param name="Shell">shell 执行器；未挂时为 null</param>
    internal readonly record struct SubSessionAssembly(HarnessAgentOptions Options, ShellExecutor? Shell);

    /// <summary>
    /// 把子会话的装配计划变成框架选项。<b>与造 agent 分开</b>是为了能不起模型地单测——
    /// 「历史持久化接没接上」这类缺陷是静默的（会话照跑、盘上什么都没有、界面一片空白），
    /// 只能靠测试在装配这一层拦住。
    /// </summary>
    /// <param name="plan">子会话的装配计划</param>
    /// <returns>选项与 shell 执行器</returns>
    internal static SubSessionAssembly BuildSubSessionAssembly(AgentAssemblyPlan plan)
    {
        AgentBuildProfile profile = plan.Profile;
        SubAgentIdentity identity = profile.SubAgent
                                    ?? throw new InvalidOperationException("BuildFromPlan 只接受子会话的装配计划");
        // 各档按自己的档案装配：委派的四档（通用 / 探索 / 评审 / 设计）只差产出纪律、身份卡与模型，
        // 边界一律由权限档定；脑同步有界只读（ADR 0082）。类型到档案只有 SubAgentProfile.Of 一个映射处。
        SubAgentProfile subProfile = SubAgentProfile.Of(identity.Type);

        EAgentPermissionMode effectivePermission = subProfile.ForceReadOnly
            ? EAgentPermissionMode.ReadOnly
            : profile.PermissionMode;
        // 挂不挂 shell/MCP 与档位无关,只看能力配置与场合表——能不能真的执行由审批规则把关
        bool canMutate = !subProfile.ForceReadOnly;

        bool named = identity.AgentName.Length > 0;
        // 点名的那一个:能力取「自己的 ∩ 派活者的」——挂一个开着 shell 的子智能体，
        // 不该给关掉了 shell 的派活者开后门。
        //
        // 匿名的那一个:<b>直接取派活者那一份，不走交集</b>。它的角色卡(内置 SubAgent)
        // 只是身份载体，那张卡上的 Tools 不参与计算——否则 AgentToolConfig 将来新增一个
        // 默认关闭的能力，匿名子代理就会悄悄少一样东西，而没有任何地方会报错。
        //
        // 派活者已被删除时退回只用自己的那一份(只会更小，见 SubAgentParentConfig)
        AgentToolConfig effectiveConfig = plan.SubAgentParentConfig is { } parentConfig
            ? (named ? plan.Config.Intersect(parentConfig) : parentConfig)
            : plan.Config;
        // 人格来源与「谁被点名」解耦：点名的子智能体取自己那张卡；匿名通用档在用户指定了
        // 默认角色卡时也取人格（那张卡已是子会话的身份卡，见 SubAgentDefaultCharacter）。
        // 内置卡（匿名基座 / 探索 / 脑）都带 IsInternal，不在此列，人格仍为空串——
        // 于是未配置默认卡时与从前逐字一致。
        bool personaBearing = named || (!plan.Character.IsInternal && !plan.Character.IsUserCard);
        string persona = personaBearing
            ? CharacterPromptBuilder.Build(plan.Character, profile.PromptArguments)
            : string.Empty;

        ShellExecutor? shellExecutor = canMutate && effectiveConfig.EnableShellExecution
            ? ShellExecutorFactory.CreateLive(plan.EffectiveWorkingDirectory, plan.ShellEnvironment,
                plan.ShellBinaryPath)
            : null;
        AITool? shellTool = shellExecutor == null ? null : ShellExecutorFactory.CreateTool(shellExecutor,
            shellExecutor is SwitchableShellExecutor live ? live.ResolvedShellBinary : string.Empty);
        McpToolSet mcp = canMutate ? plan.Mcp : McpToolSet.Empty;

        SubAgentAssemblyInput input = new()
        {
            Compaction = plan.Compaction,
            Config = effectiveConfig,
            Persona = persona,
            Name = identity.AgentName,
            WorkingDirectory = plan.WorkingDirectory,
            ModelSupportsVision = plan.ModelSupportsVision,
            // 与主代理同一口径（ServingModelFacts），但取<b>子会话自己</b>的模型源：
            // 子代理可被指定另一个模型，用派活者的会把它当成看得见/看不见的另一个
            SeesImagesNow = () => ServingModelFacts.SeesImages(profile.SessionModelSource?.Invoke()),
            ImageModelsConfigured = plan.ImageModelsConfigured,
            SessionId = profile.SessionId,
            Browser = PuppeteerBrowserHost.Shared,
            Desktop = DesktopHost.Shared,
            Character = plan.Character,
            PermissionMode = effectivePermission,
            WorkspaceInstructions = plan.WorkspaceInstructions,
            ShellTool = shellTool,
            ShellBinary = (shellExecutor as SwitchableShellExecutor)?.ResolvedShellBinary,
            EffectiveWorkingDirectorySource = plan.EffectiveWorkingDirectory,
            GrantWorkspaceRoot = plan.Profile.WorkspacePath,
            Mcp = mcp,
            PreAuthorizedShellPatterns = profile.PreAuthorizedShellPatterns,
            SessionShellApprovalSource = profile.SessionShellApprovalSource,
            SessionExtensionApprovalSource = profile.SessionExtensionApprovalSource,
            SessionWorktreeRootsSource = profile.SessionWorktreeRootsSource,
            UnattendedSource = profile.UnattendedSource,
            WorktreesRoot = plan.WorktreesRoot,
            SubAgentProfile = subProfile,
            Role = identity.Role,
            Sampling = plan.Character.Config.ExecutionSettings,
            PythonOutputDirectory = plan.PythonOutputDirectory,
            OutputFolderName = profile.OutputFolderName,
        };

        HarnessAgentOptions? options = BuildSubAgentOptions(input);
        if (options == null)
        {
            // 一个能力都没有:仍要给出一个可运行的 agent(否则这个子会话打不开),
            // 但它只剩纯对话——能力被裁到零本身就是派活者那边的配置结果
            options = AgentOptionsFactory.CreateSubAgentBaseOptions(plan.Compaction);
            options.Name = identity.AgentName.Length > 0 ? identity.AgentName : "SubAgent";
            ChatOptions fallback = input.Sampling?.ToChatOptions() ?? new ChatOptions();
            // 纯对话也走与正常装配同一份身份形状:人格(带标题) + # 主题 段;
            // 工具纪律等一律不拼——没有工具,拼了等于指挥模型调不存在的东西
            string personaSection = AgentInstructionsComposer.CharacterSection(persona);
            // 判据与正常路径同一口径：人格已提供身份时不再补匿名身份句
            string identitySection = BuildIdentitySection(persona.Length > 0, input.Role, canMutate: false,
                input.SubAgentProfile.Type);
            List<string> fallbackParts = [];
            if (personaSection.Length > 0) fallbackParts.Add(personaSection);
            // 标题→正文单换行,与正常路径 list.Section 同一口径(主题段内部刻意不空行撑开)
            if (identitySection.Length > 0)
                fallbackParts.Add($"{AgentPromptHeadings.SubAgentTopic}\n\n{identitySection}");
            fallback.Instructions = string.Join("\n\n", fallbackParts);
            options.ChatOptions = fallback;
        }

        // 历史落到子会话自己的文件里。<b>没有这一句子会话就等于没跑过</b>——
        // 框架不写、ChatSession.History 恒空、窗口一片空白、HistoryAppended 永不触发。
        // 主代理那条路在 AgentOptionsFactory.BuildAgentOptions 里设同一个东西;
        // 从前子代理是一次性的纯工具循环,不需要它,于是 CreateSubAgentBaseOptions 里没有
        options.ChatHistoryProvider = new SessionChatHistoryProvider();

        return new SubSessionAssembly(options, shellExecutor);
    }

    /// <summary>
    /// 创建委派的两把工具（新开 / 续聊）。每次调用重新装配:装配本身是纯内存组装代价可忽略,
    /// 而 shell 执行器是有生命周期的资源,必须一次调用一个、用完即弃。
    /// </summary>
    /// <param name="plan">主代理的装配计划（工作目录、工作区规矩、权限档与名单由此继承）</param>
    /// <param name="client">模型客户端(与主代理同一惰性客户端)</param>
    /// <returns>两把工具;无任何能力可用时为 null</returns>
    public static IReadOnlyList<AITool>? TryCreateTools(AgentAssemblyPlan plan, IChatClient client)
    {
        // 委派的四档共用这一份装配（ADR 0112 修订）：档位由调用方参数 <c>mode</c> 现选，
        // 这里只给「派活者那一档」当默认。曾经按档案分派 Explore/General 两条路，随只读边界一起退场
        SubAgentProfile subProfile = SubAgentProfile.General;
        AgentBuildProfile profile = plan.Profile;
        AgentToolConfig config = plan.Config;
        string workingDirectory = plan.WorkingDirectory;

        SubAgentAssemblyInput Probe(AITool? shellTool, string? shellBinary, McpToolSet mcp,
            AgentToolConfig effectiveConfig, string persona, string name) => new()
        {
            Compaction = plan.Compaction,
            Config = effectiveConfig,
            Persona = persona,
            Name = name,
            WorkingDirectory = workingDirectory,
            EffectiveWorkingDirectorySource = profile.EffectiveWorkingDirectorySource,
            GrantWorkspaceRoot = profile.WorkspacePath,
            ModelSupportsVision = plan.ModelSupportsVision,
            ImageModelsConfigured = plan.ImageModelsConfigured,
            SessionId = profile.SessionId,
            Browser = PuppeteerBrowserHost.Shared,
            Desktop = DesktopHost.Shared,
            Character = plan.Character,
            PermissionMode = profile.PermissionMode, // 委派四档都继承派活者的权限档（档位不再是边界）
            WorkspaceInstructions = plan.WorkspaceInstructions,
            ShellTool = shellTool,
            ShellBinary = shellBinary,
            Mcp = mcp,
            PreAuthorizedShellPatterns = profile.PreAuthorizedShellPatterns,
            SessionShellApprovalSource = profile.SessionShellApprovalSource,
            SessionExtensionApprovalSource = profile.SessionExtensionApprovalSource,
            SessionWorktreeRootsSource = profile.SessionWorktreeRootsSource,
            UnattendedSource = profile.UnattendedSource,
            WorktreesRoot = plan.WorktreesRoot,
            SubAgentProfile = subProfile,
        };

        // 先探一次:能力工具全关时不挂载(shell/MCP 不参与这个判定,它们只在完全自动档才有)。
        // 不能拿 BuildSubAgentOptions 是否返回 null 当判据:SendMessage 恒挂,能力全关也非空——
        // 那会让委派被无条件挂上,派一个什么能力都没有的子代理出去
        if (!HasCapabilityTools(Probe(null, null, McpToolSet.Empty, config, string.Empty, string.Empty))) return null;

        IReadOnlyList<CharacterData> mounted = plan.MountedAgents;
        List<SubAgentChoice> roster = mounted
            .Select(x => new SubAgentChoice(
                AgentOptionsFactory.SanitizeAgentName(x.CharacterName, x.CharacterId),
                x.Description, x.CharacterId))
            .ToList();

        return SubAgentTool.Create(BuildLaunchContext(plan, subProfile, roster));
    }

    /// <summary>
    /// 创建脑工具（ADR 0082）。与委派同源：脑也是开一个真子会话，只是同步、有界、只读，
    /// 装配按 <see cref="SubAgentProfile.Brain"/>（Grep/Read 无 Glob、轮次上限 30）。
    /// 探一次装配：文件能力全关时脑挂不上（没有 Read/Grep 的脑毫无意义），返回 null。
    /// </summary>
    /// <param name="plan">主代理的装配计划（工作目录、工作区规矩与权限档由此继承）</param>
    /// <returns>脑工具；无任何能力可用时为 null</returns>
    public static AITool? TryCreateBrainTool(AgentAssemblyPlan plan)
    {
        SubAgentAssemblyInput probe = new()
        {
            Compaction = plan.Compaction,
            Config = plan.Config,
            Persona = string.Empty,
            Name = string.Empty,
            WorkingDirectory = plan.WorkingDirectory,
            ModelSupportsVision = plan.ModelSupportsVision,
            ImageModelsConfigured = plan.ImageModelsConfigured,
            SessionId = plan.Profile.SessionId,
            PermissionMode = EAgentPermissionMode.ReadOnly,
            WorkspaceInstructions = plan.WorkspaceInstructions,
            SubAgentProfile = SubAgentProfile.Brain,
        };
        if (BuildSubAgentOptions(probe) == null) return null;

        return BrainTool.Create(BuildLaunchContext(plan, SubAgentProfile.Brain, []));
    }

    /// <summary>
    /// 这份输入里有没有「能力工具」（排除恒挂的 <see cref="ParentMessageTool"/>）。
    /// 主代理侧据此决定挂不挂委派（<see cref="TryCreateTools"/> 探测）：
    /// 派一个什么能力都没有的子代理出去没有意义
    /// </summary>
    /// <param name="input">装配输入（与 <see cref="BuildSubAgentOptions"/> 同一份形状）</param>
    /// <returns>有能力工具返回 True</returns>
    internal static bool HasCapabilityTools(SubAgentAssemblyInput input) =>
        BuildSubAgentOptions(input) is { ChatOptions.Tools: { } tools }
        && tools.Any(x => x.Name != ParentMessageTool.ToolName);

    /// <summary>
    /// 组一份派活上下文。子会话的字段几乎全部从派活者继承，因此这里没有任何决策，
    /// 只有搬运——真正的装配发生在子会话自己挂接执行者的那一刻（<see cref="BuildFromPlan"/>）。
    /// </summary>
    /// <param name="plan">派活者的装配计划</param>
    /// <param name="subProfile">子代理档</param>
    /// <param name="roster">可点名的子智能体名单</param>
    /// <returns>派活上下文</returns>
    internal static SubAgentTool.LaunchContext BuildLaunchContext(AgentAssemblyPlan plan,
        SubAgentProfile subProfile, IReadOnlyList<SubAgentChoice> roster)
    {
        AgentBuildProfile profile = plan.Profile;
        return new SubAgentTool.LaunchContext
        {
            ParentSessionId = profile.SessionId,
            ParentOutputFolderName = profile.OutputFolderName,
            WorkspacePath = profile.WorkspacePath,
            InheritedActiveWorktreeRoot = plan.ActiveWorktreeRootSource(),
            PermissionModeIndex = (int)profile.PermissionMode,
            PreAuthorizedShellPatterns = profile.PreAuthorizedShellPatterns,
            Profile = subProfile,
            Roster = roster,
            IsAttendedSource = profile.IsAttendedSource,
            SubSessionStarted = profile.SubSessionStarted,
        };
    }

    /// <summary>
    /// 子代理装配选项(纯函数,不碰单例)。工具与主代理同一份装配(<see cref="AgentToolsetBuilder"/>),
    /// 比主代理少的那几档(委派、技能、定时任务、知识库、朗读、后台任务)只写在场合表里(<see cref="AgentToolScopes"/>);
    /// 委派的四档共用一份工具集（ADR 0112 修订）。能不能动手由 <see cref="ApprovalModeMapper"/> 定——与主代理同一口径,
    /// 因为子代理跑自己的 <c>TurnDriver</c>,审批请求冒到派活者这一轮的回应口(ADR 0021)。不变量均由测试钉住。
    /// </summary>
    /// <param name="input">装配输入</param>
    /// <returns>框架选项;无任何能力启用时为 null</returns>
    internal static HarnessAgentOptions? BuildSubAgentOptions(SubAgentAssemblyInput input)
    {
        AgentToolConfig config = input.Config;
        // 场合只有两种：委派（四档共用一份工具集，边界由权限档定）与脑（ADR 0082，恒定只读、
        // 只给 Grep/Read）。scope 说话，工具名不在此处猜测。
        EAgentToolScope scope = input.SubAgentProfile.IsBrain
            ? EAgentToolScope.Brain
            : EAgentToolScope.SubAgent;
        bool canMutate = !AgentToolScopes.Of(scope).ReadOnlyFiles;
        string outputRoom = AgentOutputLayout.GetRoomAbsolutePath(input.OutputFolderName);
        // 与主代理同一份路径口径:共用那间草稿目录,简写的写法跟子代理自己的 shell 走(子代理不带记忆);
        // worktree 根与主代理同一份——提示词教了 $WORKTREES,文件工具必须认
        AgentPathResolver paths = new(input.WorkingDirectory, outputRoom, shellBinary: input.ShellBinary,
            transcriptPath: SessionManager.TranscriptPathOf(input.SessionId),
            worktreesRoot: input.WorktreesRoot,
            workspaceRootSource: input.EffectiveWorkingDirectorySource);

        // 挂哪些与主代理同一份装配(AgentToolsetBuilder):子代理比主代理少的那几档只写在场合表里
        List<AgentToolEntry> entries = AgentToolsetBuilder.Build(config, scope, new AgentToolResources
        {
            Paths = paths,
            OutputRoomDirectory = outputRoom,
            ModelSupportsVision = input.ModelSupportsVision,
            // 与主代理同一条 builder，这里也得把「这一发看不看得见图」交下去，
            // 否则子会话里 Read 已附图时不会回提示（子会话也能被用户附图，它是可打开的会话，ADR 0021）
            SeesImagesNow = input.SeesImagesNow,
            ImageModelsConfigured = input.ImageModelsConfigured,
            Mcp = input.Mcp,
            Shell = input.ShellTool is { } shellTool ? _ => shellTool : null,
            SessionId = input.SessionId,
            // 子代理自己也能登记 worktree（与主代理可能分属不同 worktree），运行时取自己的会话
            Session = () => SessionManager.Instance.GetLoaded(input.SessionId),
            Browser = input.Browser,
            Desktop = input.Desktop,
            Character = input.Character,
        });
        // 脑不挂 Glob：脑是内容向的，Grep 定位 + Read 读内容即可，目录形状不关心（ADR 0082）
        if (!input.SubAgentProfile.MountsGlob)
        {
            entries.RemoveAll(x => x.Tool.Name == FileToolNames.Glob);
        }
        List<AITool> tools = entries.Select(x => x.Tool).ToList();
        // 纪律段里指名的工具必须真的在这份工具集里(有不变量测试钉住),所以判据取装配结果而不是配置意图
        bool hasShell = entries.Any(x => x.Capability == EAgentCapability.Shell);

        // SendMessage（给主代理）随场合恒挂、与能力开关无关：能力全关的子代理仍能联系主代理。
        // 「有没有能力」只对主代理侧挂不挂委派有意义（TryCreateTools 探测），见 HasCapabilityTools。
        // 这里 tools 恒非空（General 档必有 SendMessage），null 只对脑等不含 ParentMessage 的场合发生
        if (tools.Count == 0) return null;

        // 框架有状态能力全关,子代理是一次性的纯工具循环
        // (1.16 起框架文件工具只随 FileAccessStore 出现,不设即无,无需显式关闭)。
        // 压缩是唯一没关的:它只删不加,而 16 轮工具循环最容易把上下文塞爆,
        // 子代理反而比谁都需要工具结果折叠(ADR 0006)
        HarnessAgentOptions options =
            AgentOptionsFactory.CreateSubAgentBaseOptions(input.Compaction);
        options.Name = input.Name.Length > 0 ? input.Name : "SubAgent";
        // Description 会被框架注入系统提示,而身份段已在 BuildSubAgentInstructions 里完整写出——
        // 再给一份英文描述就是重复,还会把整段中文提示词带出英文。留空。
        options.Description = string.Empty;
        // 无人值守兜底:到顶即停止循环并把已有进展作为响应返回(框架不抛异常)。
        // 脑是有界活:内部工具轮压到 BrainTool.MaxIterations,到顶返回已得部分(ADR 0082)
        options.MaximumIterationsPerRequest = input.SubAgentProfile.MaxIterations;
        // 审批中间件照挂,规则与主代理同源——权限档语义只有一处定义(ApprovalModeMapper)。
        // 委派四档的写工具在哪个权限档下都挂着（ADR 0112 修订），所以这一层在只读/自动编辑档下
        // 真的会被用到：写调用落到审批，子会话窗口里点，无人值守则到点按拒绝收口
        options.ToolApprovalAgentOptions = new ToolApprovalAgentOptions
        {
            AutoApprovalRules = ApprovalModeMapper.BuildRules(input.PermissionMode,
                input.WorkingDirectory, input.PreAuthorizedShellPatterns, input.SessionShellApprovalSource,
                // 子会话沿用派活者的房间(见 AgentBuildProfile),豁免同一间
                outputRoom, sessionExtensionApprovalSource: input.SessionExtensionApprovalSource,
                sessionWorktreeRootsSource: input.SessionWorktreeRootsSource,
                worktreesRoot: input.WorktreesRoot,
                // 无人在场（定时运行派出的子代理、群离席）：「只认扩展不再询问」那一档直接拒，与主会话同源
                unattendedSource: input.UnattendedSource,
                effectiveWorkspaceRootSource: input.EffectiveWorkingDirectorySource,
                grantWorkspaceRoot: input.GrantWorkspaceRoot ?? input.WorkingDirectory),
            // 自动放行链与 MaximumIterationsPerRequest 同源同值:不设就落框架默认 40,
            // 长轮后半段的工具调用不再自动放行、转成审批请求弹卡(主代理同口径见 AgentOptionsFactory)
            MaxAutoApprovalIterations = input.SubAgentProfile.MaxIterations,
        };
        ChatOptions subOptions = input.Sampling?.ToChatOptions() ?? new ChatOptions();
        subOptions.Instructions = BuildSubAgentInstructions(config, hasShell,
            input.ShellBinary ?? string.Empty, canMutate, input.PythonOutputDirectory,
            input.WorkingDirectory, outputRoom, input.WorktreesRoot,
            input.WorkspaceInstructions,
        // 只读场合不发扩展名单：脑（Brain）场合本身没有扩展
        entries.Any(x => x.Capability == EAgentCapability.Extensions)
            ? ExtensionRoster.Section(config, scope) : string.Empty,
            input.Persona, input.Role, input.SubAgentProfile.Type);
        subOptions.Tools = tools;
        options.ChatOptions = subOptions;
        return options;
    }

    /// <summary>
    /// 身份段正文：匿名身份句 → 派活 role → 边界句（按开关）。两处共用同一份口径：
    /// 正常装配（<see cref="BuildSubAgentInstructions"/>）与能力全关的纯对话兜底
    /// （见 <see cref="BuildSubSessionAssembly"/>）——纯对话不能只给 persona、丢了 role，
    /// 两档同构后这个 corner 也要同一形状。
    /// </summary>
    /// <param name="hasPersona">人格段是否有内容（决定要不要再补匿名身份句）</param>
    /// <param name="role">派活时给的一句话主题；空串则不写那一句</param>
    /// <param name="canMutate">是否挂了可变更工具（决定边界句取哪一档）</param>
    /// <param name="type">子代理档：带专属产出纪律的档位各自追加（脑 / 评审 / 设计）</param>
    /// <returns># 主题 段正文（不含标题）；可能为空串</returns>
    private static string BuildIdentitySection(bool hasPersona, string role, bool canMutate,
        ESubAgentType type = ESubAgentType.General)
    {
        List<string> identity = [];
        if (!hasPersona) identity.Add(SubAgentPrompts.Role);
        if (role.Length > 0) identity.Add(SubAgentPrompts.RoleAssignment(role));

        // 边界句置空(见 SubAgentPrompts 注释):能力由工具集决定,规则由任务书指明。非空才入列。
        string? boundary = canMutate ? SubAgentPrompts.BoundaryCanMutate : SubAgentPrompts.BoundaryReadOnly;
        if (boundary.Length > 0) identity.Add(boundary);
        // 产出纪律是身份的一部分：脑 = 一段话总结 + 可被追问（ADR 0082）；
        // 评审 = 挑问题（ADR 0112）；设计 = 可落地方案与取舍（ADR 0112 补充）。
        // 通用与探索不发——它们的产出形状由任务书定
        if (type == ESubAgentType.Brain) identity.Add(SubAgentPrompts.BrainDiscipline);
        else if (type == ESubAgentType.Reviewer) identity.Add(SubAgentPrompts.ReviewDiscipline);
        else if (type == ESubAgentType.Designer) identity.Add(SubAgentPrompts.DesignDiscipline);
        return string.Join("\n", identity);
    }

    /// <summary>
    /// 子代理的系统提示。段序：基座 → 身份 → 工具纪律 → 协作口径 → MCP 自述 → 工作区规矩。
    /// <b>与主代理同构</b>——中间那段工具纪律逐字取自同一张清单，只有开关不同。
    ///
    /// <b>子代理不装人格锚段</b>（<c># 记着</c>）：回锚是主代理/群成员专有的 recency 手段，
    /// 子代理拿的是一份任务书，身份由人格段与 # 主题 段承担（有不变量测试钉住）。
    /// 工作循环由基座层提供（<see cref="AgentBasePrompts.Base"/>），不再在装配层追加。
    ///
    /// 工作区规矩必须给:子代理干的正是探查工作区的活,却会是全场唯一不知道工作区规矩的人——
    /// 本仓 AGENTS.md 头一条就是"有四层同名目录,用绝对路径别数相对层数",
    /// 拿着 Glob/Read 的子代理不知道这条就会直接踩进去。
    /// 呈现与主代理同一口径:只给指针、正文由模型 Read 自读;若探索档弱模型实测出现"没读就编"
    /// 的 case,把装配点切回 AgentInstructionsComposer.WorkspaceSection 的截断版即可。
    ///
    /// 全段由我们写死,不开放给调用方 AI:实测本地模型往自定义提示词里填的是与任务书重复的
    /// 泛泛套话,而固定段里指名的工具由我们保证真实存在(有不变量测试钉住),
    /// 调用方看不见子代理挂了哪些工具。
    /// </summary>
    /// <param name="config">能力配置</param>
    /// <param name="hasShell">命令行工具是否已装配</param>
    /// <param name="shellBinary">实际解析出来的 shell 可执行路径;空串则不写那一句</param>
    /// <param name="canMutate">是否挂了可变更工具(完全自动档)</param>
    /// <param name="workingDirectory">文件与 shell 工具的根目录</param>
    /// <param name="outputRoomDirectory">草稿目录(派活者会话的房间)绝对路径；空串则不写该段</param>
    /// <param name="workspaceInstructions">工作区说明文件内容(只取有无,有则给指针,不拼正文)</param>
    /// <param name="extensionsSection">扩展名单段（挂了扩展的元工具才有）</param>
    /// <param name="type">子代理档（决定要不要追加脑 / 评审 / 设计的产出纪律）</param>
    /// <returns>提示词</returns>
    private static string BuildSubAgentInstructions(AgentToolConfig config, bool hasShell,
        string shellBinary, bool canMutate, string pythonOutputDirectory,
        string workingDirectory, string outputRoomDirectory, string worktreesRoot,
        string workspaceInstructions, string extensionsSection,
        string persona = "", string role = "", ESubAgentType type = ESubAgentType.General)
    {
        bool hasPersona = persona.Length > 0;
        // 脑的两处差异（无 Glob、协作段不主动开口，ADR 0082）仍按它取；其余档位差别走档案与纪律
        bool brain = type == ESubAgentType.Brain;

        PromptSectionList list = new();
        // 基座与主代理共用同一份(AgentBasePrompts.Base)：最底层的根本规则，恒在最前。
        // 子代理拿任务书也要守「不编/落盘/不可逆先问」，普通角色不装这一层(ADR 0066 基座共用)
        list.Raw(true, AgentBasePrompts.Base);
        // 人格段与主代理同一实现:角色卡自带一级标题则原样,裸卡补「# 角色」标题
        // (CharacterSection 与主代理同一处,「谁排标题」的口径只有一处定义;ADR 0005 人格在最前)
        list.Raw(hasPersona, AgentInstructionsComposer.CharacterSection(persona));
        // 身份段(# 主题)。有人格时人格已是身份,不再跟一句"你是 UiharuMind 的一个代理"
        // ——那是跟人格抢身份;主题段只给派活时的一句话主题
        list.Section(true, AgentPromptHeadings.SubAgentTopic, BuildIdentitySection(hasPersona, role, canMutate, type));

        // 工具纪律与主代理共用同一张清单(段序、出现条件都在那一处定义)
        list.Raw(true, ToolDisciplineSections.Build(new ToolDisciplineSections.ToolDisciplineFacts
        {
            FileRead = config.EnableFileAccess,
            // 只有脑拿的是 disableWriteTools 裁过的那份（有 Glob/Grep/Read,没有 Edit/Write）;
            // 委派四档的写工具随能力配置走（边界由审批档管）。脑再裁一刀没有 Glob(ADR 0082)——
            // 纪律段点名了它而工具集里没有,违反不变量
            FileGlob = !brain,
            FileWrite = config.EnableFileAccess && canMutate,
            Shell = hasShell,
            Python = hasShell && pythonOutputDirectory.Length > 0,
            // 子代理不挂知识库工具
            KnowledgeBase = false,
            WorkingDirectory = workingDirectory,
            OutputRoom = outputRoomDirectory,
            // 记忆是主代理专有的:子代理拿的是一份任务书,不需要自己装载跨会话笔记(ADR 0028)
            Memory = string.Empty,
            // 子代理沿用派活者的 worktree 根:在登录的副本里干活同样免审批、同样能用 $WORKTREES 简写
            Worktrees = worktreesRoot,
            ShellBinary = shellBinary,
            ForSubAgent = true,
        }));

        list.Section(true, AgentPromptHeadings.SubAgentCollaboration,
            brain ? SubAgentPrompts.BrainCollaboration : SubAgentPrompts.Collaboration);

        // 挂了扩展的元工具就得给名单:不知道有什么,子代理想不到去查
        list.Raw(extensionsSection.Length > 0, extensionsSection);
        list.Raw(workspaceInstructions.Length > 0,
            AgentInstructionsComposer.WorkspaceSection(workspaceInstructions));

        return list.ToString();
    }
}
