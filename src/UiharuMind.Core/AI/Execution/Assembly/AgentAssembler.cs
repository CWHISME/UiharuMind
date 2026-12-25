/****************************************************************************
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
using UiharuMind.Core.AI.Chat.Group.Away;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Harness;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.BackgroundTasks;
using UiharuMind.Core.AI.Execution.Tools.Browser;
using UiharuMind.Core.AI.Execution.Tools.Desktop;
using UiharuMind.Core.AI.Execution.Tools.Memory;
using UiharuMind.Core.AI.Execution.Tools.Skills;
using UiharuMind.Core.AI.Runtime.Backends;
using UiharuMind.Core.AI.WorldSettings;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 装配本体：把一份解析好的 <see cref="AgentAssemblyPlan"/> 组装成可运行的 agent。
///
/// <b>不碰任何单例、不读磁盘</b>——外部世界在 <see cref="AgentAssemblyPlan.Resolve"/> 里就问完了。
/// 因此这一整条路径可以单测，而它原先混在工厂的 110 行 <c>CreateAgent</c> 里，一个测试都没有。
///
/// 角色扮演与 agent 走同一个引擎，差异全部落在 <see cref="HarnessAgentOptions"/> 上：
/// 普通角色把框架的每一项能力都关掉、工具集为空、HarnessInstructions 为空串，
/// 使框架不向系统提示里添加任何内容——等价于一次纯聊天调用，外加白拿的运行中插话能力。
///
/// 装配是纯同步的内存组装：MCP 工具取 plan 里那份常驻缓存的快照，绝不等待网络。
/// 重建时机由 <see cref="AgentAssemblyFacts"/> 差异决定。
/// </summary>
internal static class AgentAssembler
{
    /// <summary>h
    /// 按计划装配一个 agent
    /// </summary>
    /// <param name="plan">已解析完外部事实的装配计划</param>
    /// <returns>agent 句柄</returns>
    public static AgentHandle Assemble(AgentAssemblyPlan plan)
    {
        AgentBuildProfile profile = plan.Profile;
        CharacterData character = plan.Character;

        // 子会话走子代理那条装配：它的能力是「自己的 ∩ 派活者的」并受只读裁剪，
        // 与主代理那条路产出的形状不同。判据取会话上持久化的身份而非调用方参数——
        // 重开一个子会话续跑时没人再传参数，走错路就是把不变量违掉（见 ADR 0021）。
        // 还要查身份：点名的子智能体可能已翻回普通角色，而 Tools 翻转时不清，
        // 不拦就会按残留配置装回 shell（ADR 0043「已定」）。那时它就是个普通角色的会话
        if (profile.SubAgent != null && character.IsAgent) return SubAgentAssembly.BuildFromPlan(plan);

        IChatClient client = new LazyChatClient(profile.SessionModelSource, profile.CacheAffinity);
        // 角色自身的提示词(人格 + 用户卡 + 对话模板)。智能体随后会在它之后接上工具纪律与
        // 工作区规矩(见 AgentOptionsFactory.BuildAgentOptions)——顺序由我们说,不交给框架的分层
        ChatOptions chatOptions = character.Config.ExecutionSettings.ToChatOptions();
        chatOptions.Instructions = CharacterPromptBuilder.Build(character, profile.PromptArguments);

        List<AIContextProvider> contextProviders = BuildContextProviders(plan);

        if (!plan.IsAgentForm || !character.IsAgent)
        {
            // 分叉看<b>会话形态</b>而非角色身份（ADR 0050）：agent 卡开成普通对话形态也走 prompt-only。
            // 再查一次身份是 ADR 0043 的防线——agent 形态会话按构造不变量必是智能体，
            // 老数据万一不一致，宁可退回纯聊也不要按残留工具配置装回 shell
            chatOptions.Instructions = AgentInstructionsComposer.AppendScene(chatOptions.Instructions,
                profile.GroupScene);
            return BuildHandle(plan, client,
                AgentOptionsFactory.BuildPromptOnlyOptions(character,
                    WrapDepthPrompt(new SessionChatHistoryProvider(promptOnly: true), character),
                    contextProviders, chatOptions,
                    plan.Compaction), null, inputEstimate: plan.InputEstimate);
        }

        // ShellEnvironment 带草稿目录简写与(受管 Python 就绪时的)venv 激活,见 AgentAssemblyPlan
        // ShellBinaryPath 是 Resolve 固化的装配事实(空=跟随系统默认),见 AgentAssemblyPlan
        ShellExecutor? shellExecutor = plan.Config.EnableShellExecution
            ? ShellExecutorFactory.CreateLive(plan.EffectiveWorkingDirectory, plan.ShellEnvironment,
                plan.ShellBinaryPath)
            : null;

        // 构造后即可读,不必等 InitializeAsync(实测)。读不到就不写那一句——
        // 宁可不说,也不能告诉模型一个错的 shell
        string shellBinary = shellExecutor is SwitchableShellExecutor live ? live.ResolvedShellBinary : string.Empty;
        List<AgentToolEntry> toolEntries = BuildTools(plan, client, shellExecutor, shellBinary);
        chatOptions.Tools = toolEntries.Select(x => x.Tool).ToList();

        // 历史落到自有会话文件,框架 blob 里只剩 todos/mode/审批与一个会话标识指针
        HarnessAgentOptions options = AgentOptionsFactory.BuildAgentOptions(plan,
            WrapDepthPrompt(new SessionChatHistoryProvider(), character), contextProviders,
            chatOptions, shellBinary, out IReadOnlyList<AgentPromptSegment> promptSegments);
        AgentHandle handle = BuildHandle(plan, client, options, shellExecutor, plan.Mcp, toolEntries,
            promptSegments, plan.InputEstimate);
        // 与系统提示的记忆段同一判据:plan 里的记忆目录只在开了文件工具时非空
        handle.MemoryDirectory = plan.MemoryDirectory;
        handle.MemoryToken = AgentPathResolver.ShorthandFor(AgentPathResolver.MemoryVariable, shellBinary);
        return handle;
    }

    /// <summary>
    /// 装配上下文 provider 链：世界设定（关键词被动注入）与知识库（RAG 被动注入），各自独立单元；
    /// 框架记忆的注入块改写器已随框架文件记忆整体移除（ADR 0028）。
    /// </summary>
    /// <param name="plan">装配计划</param>
    /// <returns>provider 链，按执行顺序</returns>
    internal static List<AIContextProvider> BuildContextProviders(AgentAssemblyPlan plan)
    {
        CharacterData character = plan.Character;
        List<AIContextProvider> providers =
        [
            // 世界设定在知识库之前：两者都以追加 User 消息注入，知识库要留在最末（最贴回答位）
            new WorldSettingContextProvider(),
            new MemoryContextProvider(hasKnowledgeTool:
                plan.IsAgentForm && plan.Config.EnableKnowledgeSearchTool),
        ];

        return providers;
    }

    /// <summary>角色卡带着 depth_prompt 才套深度注入包装器；没有就是被包装的历史本身（零行为差）。</summary>
    private static ChatHistoryProvider WrapDepthPrompt(ChatHistoryProvider history, CharacterData character) =>
        character.DepthPrompt is { Prompt.Length: > 0 } depth
            ? new DepthPromptHistoryProvider(history, depth)
            : history;

    /// <summary>
    /// 主代理这一侧的工具集：从装配计划里备好资源，挂哪些交给 <see cref="AgentToolsetBuilder"/>——
    /// 与子代理同一份装配，场合（群成员、化身、定时运行）由 <see cref="AgentToolScopes"/> 说话。
    /// </summary>
    /// <param name="plan">装配计划</param>
    /// <param name="client">模型客户端（子代理与主代理共用同一惰性客户端）</param>
    /// <param name="shellExecutor">shell 执行器；未启用为 null</param>
    /// <param name="shellBinary">实际解析出的 shell；没挂 shell 为空</param>
    /// <returns>工具集，每项带能力归属</returns>
    private static List<AgentToolEntry> BuildTools(AgentAssemblyPlan plan, IChatClient client,
        ShellExecutor? shellExecutor, string shellBinary)
    {
        AgentBuildProfile profile = plan.Profile;
        EAgentToolScope scope = AgentToolScopes.ScopeOf(profile);
        AgentToolResources resources = new()
        {
            // 文件工具与识图共用一份路径口径,草稿目录简写的写法跟 shell 走；相对路径基准现取有效目录
            Paths = plan.CreateLivePathResolver(shellBinary),
            SessionId = profile.SessionId,
            // worktree 扩展写登记用：只在会话运行中被取，取不到时工具如实报错
            Session = () => SessionManager.Instance.GetLoaded(profile.SessionId),
            OutputRoomDirectory = plan.OutputRoomDirectory,
            ModelSupportsVision = plan.ModelSupportsVision,
            // 与投影的附图开关、内联图的降级同源：发这一发的模型（钉选回落算在内）现问现得
            SeesImagesNow = () => ServingModelFacts.SeesImages(plan.Profile.SessionModelSource?.Invoke()),
            ImageModelsConfigured = plan.ImageModelsConfigured,
            ImageProgress = profile.ImageProgressReported,
            Mcp = plan.Mcp,
            // 1.16:shell 作为普通工具挂载,默认名即 run_shell、默认自包审批,预授权规则按名匹配不变
            Shell = shellExecutor == null
                ? null
                : hasBackgroundTasks => ShellExecutorFactory.CreateTool(shellExecutor, shellBinary, hasBackgroundTasks),
            // 群成员跑完由群调度叫他在群里开口,其余回到发起的会话
            BackgroundTasks = shellExecutor == null
                ? null
                : () => BackgroundTaskTool.Create(profile.SessionId, CreateBackgroundTaskLaunch(plan, shellBinary),
                    scope == EAgentToolScope.GroupMember ? GroupMemberReportSink.Instance : SessionReportSink.Instance),
            // 委派:工具集与权限档都从主代理派生,全部能力都关掉时不挂载。两把:CreateAgent 新开、SendMessage 续聊(ADR 0065)
            Delegation = () => SubAgentAssembly.TryCreateTools(plan, client),
            // 脑（ADR 0082）：与委派同源，同步只读的小模型整理助手，挂同一能力档
            Brain = () => SubAgentAssembly.TryCreateBrainTool(plan),
            Browser = PuppeteerBrowserHost.Shared,
            Desktop = DesktopHost.Shared,
            SpeechSink = profile.SpeechSink,
            Character = profile.Character,
            KnowledgeSource = profile.SessionKnowledgeSource,
            WorkspacePath = profile.WorkspacePath,
            AwayIsInfinite = () => GroupAwayController.Instance.IsInfiniteByAvatar(profile.SessionId),
            // 广告列表仍不注入——省 token 的初衷不破,模型只加载它从正文里得知的技能名
            LoadSkill = plan.DisableSkillsProvider && plan.SkillsSource is { } skillsSource
                ? () => LoadSkillTool.Create(skillsSource, hasFileTools: plan.Config.EnableFileAccess,
                    hasShell: shellExecutor != null, builtIns: plan.BuiltInSkills)
                : null,
        };
        return AgentToolsetBuilder.Build(plan.Config, scope, resources);
    }

    // 与这个会话的 Shell 同一个 shell、目录与环境;日志放在草稿目录下,模型按 $DRAFT 就找得到
    private static BackgroundTaskLaunch CreateBackgroundTaskLaunch(AgentAssemblyPlan plan, string shellBinary) =>
        new(shellBinary, plan.WorkingDirectory,
            ShellExecutorFactory.BuildEnvironment(plan.ShellEnvironment),
            Path.Combine(plan.OutputRoomDirectory.Length > 0 ? plan.OutputRoomDirectory : Path.GetTempPath(),
                BackgroundTask.LogDirectoryName))
        {
            WorkingDirectorySource = plan.EffectiveWorkingDirectory,
        };

    /// <summary>
    /// 把装配好的选项变成一个可运行的 agent 句柄
    /// </summary>
    /// <param name="plan">装配计划（逐次改写链的路径口径与附图开关由它定）</param>
    /// <param name="client">模型客户端</param>
    /// <param name="options">框架选项</param>
    /// <param name="shellExecutor">shell 执行器（有生命周期，交给句柄释放）</param>
    /// <param name="mcp">本次装配的 MCP 产物（右栏据此展示归属）；子代理与纯提示词档不传</param>
    /// <param name="toolEntries">带能力归属的工具集；子代理与纯提示词档不传</param>
    /// <param name="promptSegments">系统提示的分段清单；子代理与纯提示词档不传</param>
    /// <param name="inputEstimate">与本次压缩策略配对的输入估算；子代理不传</param>
    /// <returns>agent 句柄</returns>
    internal static AgentHandle BuildHandle(AgentAssemblyPlan plan, IChatClient client, HarnessAgentOptions options,
        ShellExecutor? shellExecutor, McpToolSet? mcp = null,
        IReadOnlyList<AgentToolEntry>? toolEntries = null,
        IReadOnlyList<AgentPromptSegment>? promptSegments = null,
        TurnInputEstimate? inputEstimate = null)
    {
        // 将插件库内部日志(含工具执行失败的真实异常)转发到 UiharuMind 日志
        MfaLoggerFactory loggerFactory = new();
        IServiceProvider services = new MfaServiceProvider(loggerFactory);
        // 逐次改写链只有这一处(记忆清单 → 降级 → 压缩 → 识图投影 → 图片预算):常规请求与旁路请求共用,旁路那份由句柄带出去。
        // 图片预算的阈值由组装端注入、每发现读:Execution 那几层不认识配置,同层其它可变项也都是这么传下去的。
        // 两条链必须共用同一个闭包——旁路那发(写交接)常常是整个会话最大的一次请求,漏了它等于没修
        Func<ImageBudgetLimits> budgetLimits = () => ImageBudgetLimits.From(
            ChatSettingConfig.Current.ImageBudgetTriggerMiB,
            ChatSettingConfig.Current.ImageBudgetTargetMiB,
            ChatSettingConfig.Current.ImageBudgetMaxCount);
        ServiceCallSignalingChatClient serviceCalls = new(HistoryRewriteChain.Build(client, plan,
            TakeCompaction(options), budgetLimits));
        AIAgent agent = serviceCalls.AsHarnessAgent(options, loggerFactory, services);

        // [MFA绕坑] 绕:工具异常只回给模型一句"Error: Function failed." 因:框架管道内部构造 FunctionInvokingChatClient,选项不外露 删除条件:HarnessAgentOptions 暴露该开关
        // 打开后回给模型的是"Error: Function failed. Exception: {e.Message}"(实测只有 Message,不含堆栈)。
        // 承重之处在于框架自带的 file_memory_* 工具:它们直接抛异常,而失败原因多半是
        // "要替换的原文没匹配上"这类模型自己能改的事——不告诉它,它只会原样重试。
        // 我们自建的工具都是自己 catch 后返回文字说明,不依赖这个开关。
        if (agent.GetService<FunctionInvokingChatClient>() is { } functionInvoker)
        {
            functionInvoker.IncludeDetailedErrors = true;
            // 同一回复内的多个工具调用并行执行(框架默认串行)。全局开、不按工具分档,
            // 依赖顺序的调用靠提示词让模型拆成多轮;子代理由此才能真的并发。见 ADR 0022 的修订段
            functionInvoker.AllowConcurrentInvocation = true;
        }

        // 选项此刻已装配完毕,记在句柄上供旁路请求(写交接文档)复用同一份
        return new AgentHandle(agent, serviceCalls, shellExecutor, options.ChatOptions, mcp, toolEntries,
            promptSegments, inputEstimate)
        {
            // 旁路请求不经上面那条链,但改写口径必须与它同一条:只换压缩实例,链还是这一条
            RewriteSideRequest = HistoryRewriteChain.ForSideRequest(plan, budgetLimits),
        };
    }

    // [MFA绕坑] 绕:压缩不交给框架的 CompactionProvider,改在最内层客户端上按 chat reducer 跑 因:Harness 恒开逐次落盘,逐次落盘层给会话写本地哨兵 ConversationId(_agent_local_chat_history),CompactionProvider 见 ConversationId 非空就当成服务端托管、整段跳过——压缩从未生效 删除条件:CompactionProvider 认得本地哨兵
    /// <summary>
    /// 把选项里的压缩策略挪到最内层客户端上，并关掉框架那一份。
    /// 落点与框架原本的位置一致：逐次落盘层之内，每次服务调用拿到的就是「历史 + 本轮」的完整请求；
    /// 只裁发出去的那份，存下的历史不动。框架那一份关掉，是防它将来修好之后压两遍
    /// </summary>
    /// <param name="client">模型客户端</param>
    /// <param name="options">框架选项（压缩项就地清掉）</param>
    /// <returns>挂好压缩的客户端；没有压缩策略时原样返回</returns>
    internal static IChatClient MoveCompactionToLeaf(IChatClient client, HarnessAgentOptions options)
    {
        return HistoryRewriteChain.ApplyCompaction(client, TakeCompaction(options));
    }

    /// <summary>
    /// 把压缩策略从选项里摘出来，并关掉框架那一份（理由见 <see cref="MoveCompactionToLeaf"/>）。
    /// 摘出来而不是就地挂到客户端上，是因为链要由 <see cref="HistoryRewriteChain"/> 一次挂全：
    /// 记忆清单在外、识图投影在内，各自往客户端上叠就没人说得清顺序
    /// </summary>
    /// <param name="options">框架选项（压缩项就地清掉）</param>
    /// <returns>压缩策略；没有或已关时为 null</returns>
    private static CompactionStrategy? TakeCompaction(HarnessAgentOptions options)
    {
        if (options.DisableCompaction || options.CompactionStrategy is not { } compaction) return null;

        options.CompactionStrategy = null;
        options.DisableCompaction = true;
        return compaction;
    }
}
