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
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.History;
using UiharuMind.Core.AI.Execution.Mcp;
using UiharuMind.Core.AI.Execution.Python;
using UiharuMind.Core.AI.Execution.Skills;
using UiharuMind.Core.AI.ImageGeneration;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 一次装配所消费的<b>全部外部事实</b>，已经从单例与磁盘解析完毕。
///
/// 存在的理由是把「解析」与「装配」切成两段：<c>CreateAgent</c> 原本是 110 行的一个方法，
/// 里面混着 8 处单例读取、一次建目录、一次读盘，和十几步纯内存组装。
/// 切开之后 <see cref="AgentAssembler"/> 成为<b>不碰任何单例的纯函数</b>（因此可单测），
/// 而读外部世界只剩 <see cref="Resolve"/> 这一个入口。
///
/// 与 <see cref="AgentAssemblyFacts"/> 的分工按<b>取得代价</b>划线：facts 是能廉价取得
/// 又能按值比较的那一半，每次挂接都算一遍当作重建判据；只有它不等时才轮到这里，
/// 去建沙箱目录、造技能源、取 MCP 工具集这些贵的动作。
///
/// <b>活的钩子不在这里</b>——会话模型/知识库/shell 放行来源、过程上报口留在
/// <see cref="AgentBuildProfile"/> 上。它们每次请求现取，本就不该被固化成事实。
/// 压缩策略是个例外：它虽是闭包（阈值现读当前模型），但只在装配时挂一次，故随 plan 走。
/// </summary>
internal sealed class AgentAssemblyPlan
{
    /// <summary>调用方给的构建配置（含各路活的钩子）</summary>
    public required AgentBuildProfile Profile { get; init; }

    /// <summary>主工作目录：绑定的工作目录，或沙箱目录。普通角色为空串。提示词/工作区说明/草稿记忆根都按它算</summary>
    public string WorkingDirectory { get; init; } = string.Empty;

    /// <summary>
    /// 每次现取的有效工作目录（active worktree 或主工作区）；文件工具、shell、审批与后台任务共用这一处。
    /// 空串时回落 <see cref="WorkingDirectory"/>。不进装配快照，切 worktree 不重建、不破前缀缓存
    /// </summary>
    public Func<string> EffectiveWorkingDirectorySource { get; init; } = static () => string.Empty;

    /// <summary>派活者此刻激活的 worktree 根（子代理继承用）；空串 = 主工作区</summary>
    public Func<string?> ActiveWorktreeRootSource { get; init; } = static () => null;

    /// <summary>工作区说明文件内容（AGENTS.md / CLAUDE.md）；无则空串</summary>
    public string WorkspaceInstructions { get; init; } = string.Empty;

    /// <summary>当前模型是否自带视觉。决定识图工具挂不挂——视觉模型直接收图，那工具是绕路</summary>
    public bool ModelSupportsVision { get; init; }

    /// <summary>至少配了一个生图模型。只看配置不看连通（ADR 0052），与 <see cref="AgentAssemblyFacts.ImageModelsConfigured"/> 同一判据</summary>
    public bool ImageModelsConfigured { get; init; }

    /// <summary>挂载的子智能体（已按档位过滤并排除自己，见 <see cref="CharacterRunnerFactory.ResolveMountedAgents"/>）</summary>
    public IReadOnlyList<CharacterData> MountedAgents { get; init; } = [];

    /// <summary>
    /// MCP 侧的产物：查、调各 server 的桥接，已按角色的 <c>DisabledExtensions</c> 过滤。
    /// 主代理与子代理用<b>同一份</b>；名单不进系统提示（ADR 0096 补记），由 <c>mcp.list</c> 现查
    /// </summary>
    public McpToolSet Mcp { get; init; } = McpToolSet.Empty;

    /// <summary>技能来源（已按角色的禁用清单过滤）；普通角色为 null</summary>
    public AgentSkillsSource? SkillsSource { get; init; }

    /// <summary>此刻可用的内置技能（ADR 0061）：技能清单关着时写进 Skill 工具描述，模型才知道它们叫什么</summary>
    public IReadOnlyList<BuiltInSkill> BuiltInSkills { get; init; } = [];

    /// <summary>
    /// 技能 provider 整体不挂（全局开关 <c>AgentSettingConfig.ModelSkillsEnabled</c> 关掉时）。
    /// 不能靠把 <see cref="SkillsSource"/> 置 null 表达——框架对 null 会 fallback 到扫描进程
    /// 工作目录当技能根(<c>HarnessAgent</c>)，行为错乱；必须走 <c>DisableAgentSkillsProvider</c>。
    /// 点名调用不依赖这里，关上后照常可用。
    /// </summary>
    public bool DisableSkillsProvider { get; init; }

    /// <summary>
    /// 工作区记忆目录绝对路径（ADR 0028）：模型用普通文件工具写 <c>Memory/</c>。
    /// 有文件工具时才有值；否则为空串。
    /// </summary>
    public string MemoryDirectory { get; init; } = string.Empty;

    /// <summary>
    /// 受管 Python 环境里那个解释器的绝对路径；环境未就绪或没挂 shell 时为空串。
    ///
    /// 它只影响提示词——<b>不是一个工具</b>。模型拿 <c>Shell</c> 跑它，见 ADR 0019。
    /// 空串则整段不发：说了一个不存在的解释器，模型会照着调然后失败一次。
    /// </summary>
    public string PythonInterpreterPath { get; init; } = string.Empty;

    /// <summary>
    /// 模型 shell 工具要用的 shell 可执行文件（空 = 跟随系统默认，即框架 ShellResolver
    /// 的 pwsh → powershell → cmd / /bin/bash → /bin/sh 兜底）。显式填路径即强制换壳。
    ///
    /// 随配置在 <see cref="Resolve"/> 固化：它是装配事实，不在 <c>Create</c> 里现读单例。
    /// </summary>
    public string ShellBinaryPath { get; init; } = string.Empty;

    /// <summary>
    /// 产出目录：模型跑 Python 画的图往这儿写，回复里以 <c>file://</c> 引用它，用户就看得见。
    /// 与 <see cref="PythonInterpreterPath"/> 同生同灭（那个为空时这个也为空）。
    /// </summary>
    public string PythonOutputDirectory { get; init; } = string.Empty;

    /// <summary>
    /// 草稿目录（会话自己的产出房间绝对路径，构造时建好）。与
    /// <see cref="PythonOutputDirectory"/> 不同，它<b>不随 Python 环境起落</b>：
    /// 没有 shell、Python 未就绪时房间照样是测试脚本与中间文件的去处。
    /// 无会话时为空串。
    /// </summary>
    public string OutputRoomDirectory { get; init; } = string.Empty;

    /// <summary>
    /// worktree 根（create 的默认落盘处，<c>Data/Agent/Workspaces/{工作区段}/Worktrees</c>）。
    /// 与 <see cref="AgentPathResolver.WorktreesVariable"/> 同一处：注入 shell 环境变量、文件工具同名简写都认，
    /// 模型不必抄那条带哈希的长路径。无工作区为空串
    /// </summary>
    public string WorktreesRoot { get; init; } = string.Empty;

    /// <summary>
    /// 给 shell 追加的环境变量。三件事：
    /// <list type="bullet">
    /// <item>草稿目录、记忆目录、worktree 根导出成 <c>DRAFT</c>、<c>MEMORY</c>、<c>WORKTREES</c>（<see cref="AgentPathResolver"/>），与文件工具认的简写同名</item>
    /// <item>受管 Python 环境就绪时做一次 venv 激活：<b>前置</b>进 `PATH` 并设上 `VIRTUAL_ENV`</item>
    /// </list>
    ///
    /// venv 激活是为了让模型写裸 `python` / `pip`：旧根含空格
    /// （macOS 上曾是 `Application Support`），每次调用都要模型自己记得加引号，
    /// 忘一次就是一条断命令加一轮白烧。新根 `~/.uiharu` 无空格，这条仍保留。
    ///
    /// ⚠️ 代价：agent 的 shell 里<b>系统 Python 被遮蔽</b>。工作区自身是 Python 项目、
    /// 带自己的 venv 时，裸 `python` 会落到我们这个环境里。纪律段有一句对冲，
    /// 但 PATH 是静默生效的，那句话拦不住每一次。
    ///
    /// null 表示不改环境（没挂 shell，或两件事都不成立）。
    /// </summary>
    public IReadOnlyDictionary<string, string?>? ShellEnvironment { get; init; }

    /// <summary>历史压缩策略；为 null 表示不压缩</summary>
    public CompactionStrategy? Compaction { get; init; }

    /// <summary>
    /// 本轮输入估算。压缩策略读它的固定开销、回写历史估算；装配末尾绑定到句柄。
    /// 与 <see cref="Compaction"/> 是同一次构造出来的一对，见 <see cref="TurnInputEstimate"/>
    /// </summary>
    public TurnInputEstimate InputEstimate { get; init; } = new();

    /// <summary>驱动整个装配的角色</summary>
    /// <summary>
    /// 派活给它的那个会话的能力配置（仅子会话有意义）。
    /// 子代理的能力取「自己的 ∩ 派活者的」——挂一个开着 shell 的子智能体，
    /// 不该给关掉了 shell 的派活者开后门。派活者已不存在时为 null，
    /// 那时退回只用自己的配置（子会话仍受权限档与只读裁剪约束）。
    /// </summary>
    public AgentToolConfig? SubAgentParentConfig { get; init; }

    public CharacterData Character => Profile.Character;

    /// <summary>会话形态（ADR 0050）：agent 形态才装配工具与工作目录，Chat 形态一律 prompt-only</summary>
    public bool IsAgentForm => Profile.EffectiveIsAgentForm;


    /// <summary>能力配置。没有全局总闸，运行时只有角色自带这一份在说话（ADR 0003），群成员另去掉委派</summary>
    public AgentToolConfig Config => Profile.Tools;

    /// <summary>
    /// 识图工具是否该挂：会话是 agent 形态且有退路（识图开关开着），且当前模型自己看不了图。
    /// 「有退路」走 <see cref="VisionFallback"/>——界面侧的发图警示与这里同一判据
    /// </summary>
    public bool MountVisionTool =>
        VisionFallback.HasFallback(IsAgentForm, Config) && !ModelSupportsVision;

    // 【已删】曾有一个 ReadAttachesImages（= HasFallback && ModelSupportsVision）：它是装配期的值，
    // 而「要不要把图真的发给模型」必须按<b>此刻真正发请求的模型</b>现问（否则视觉→盲切换后 400、
    // 盲→视觉切换又白丢图）。那个开关现在在 HistoryRewriteChain 里以闭包形式给出，见 ServingModelFacts。
    // 别再把它加回来：有它的时候，本类的注释就是那场 bug 的成因描述。

    /// <summary>
    /// 发送时投影看过的图：只认识图开关，<b>与模型有没有视觉无关</b>。
    /// 模型看不了图时投影成占位文本——整条不发，历史里那几轮"看图"的助手回复就成了无源之水
    /// </summary>
    public bool ReadProjectsImages => VisionFallback.HasFallback(IsAgentForm, Config);

    /// <summary>
    /// 从构建配置解析出装配所需的全部事实。<b>这是唯一读单例与磁盘的地方</b>。
    /// </summary>
    /// <param name="profile">构建配置</param>
    /// <returns>装配计划</returns>
    public static AgentAssemblyPlan Resolve(AgentBuildProfile profile)
    {
        // 压缩阈值按<b>真正发这一发的那个模型</b>现读（ServingModelFacts）：装配里那个
        // ResolveCurrentModel 读的是钉选名，钉着的本地模型没在跑时请求其实回落全局，
        // 而按钉选名算预算就是按一个不发请求的窗口在算：轻会话每轮被过度折叠（前缀缓存每轮断一次），
        // 工具重的会话额度算成 0 直接不压（窗口机制整个关掉）。两种都是白付钱。
        // agent 只在切工作区/权限档时重建,而模型随时可切,写死在构建期更会留下过期预算。
        // 会话自设的上限同样现读——用户随时会把它压低或恢复,而那是同一个分母的两半,
        // 各读各的就会出现「环显示 40%、交接却按 128k 判」。
        // 固定开销此刻还算不出来(它含系统提示,而提示是装配现场拼的),故经盒子迟到绑定
        TurnInputEstimate estimate = new();
        CompactionStrategy compaction = HistoryCompaction.Create(
            () => SessionContextBudget.Resolve(ServingModelFacts.ContextLength(profile.SessionModelSource?.Invoke()),
                profile.ContextLengthOverrideSource?.Invoke() ?? 0), estimate);

        // 非 agent 形态不装配任何工具:下面这些解析既用不上,又带副作用(建沙箱目录、读盘)
        // （ADR 0050：agent 卡开成普通对话形态同样走这里）
        if (!profile.EffectiveIsAgentForm)
        {
            return new AgentAssemblyPlan { Profile = profile, Compaction = compaction, InputEstimate = estimate };
        }

        AgentToolConfig config = profile.Tools;
        // 清单开着时框架每轮现取，描述里用不到，不必算
        bool disableSkillsProvider = !AgentSettingConfig.Current.ModelSkillsEnabled;
        // 草稿目录(会话自己的产出房间):既是 OutputRoomDirectory,也是按需 MCP 超限结果的落盘处,取一次
        string outputRoom = profile.OutputFolderName.Length > 0
            ? EnsureDirectory(AgentOutputLayout.GetRoomAbsolutePath(profile.OutputFolderName))
            : string.Empty;
        // 记忆改跟工作区走(ADR 0028):模型用普通文件工具自管,这里只算路径给提示词、审批与 shell 简写用
        string memoryDirectory = config.EnableFileAccess
            ? MemoryLayout.GetMemoryDirectory(profile.WorkspacePath, profile.OutputFolderName)
            : string.Empty;
        // worktree 根:create 的默认落盘处。按真实工作区算(没绑时 WorkingDirectory 是 scratch,不能拿它算),
        // 注入成一个环境变量,所有 worktree 都靠它省掉带哈希的长前缀
        string worktreesRoot = WorktreeLayout.GetWorktreesRoot(profile.WorkspacePath);
        return new AgentAssemblyPlan
        {
            Profile = profile,
            SubAgentParentConfig = ResolveParentConfig(profile.SubAgent),
            Compaction = compaction,
            InputEstimate = estimate,
            WorkingDirectory = profile.WorkspacePath ?? GetScratchDirectory(),
            EffectiveWorkingDirectorySource = profile.EffectiveWorkingDirectorySource ?? (static () => string.Empty),
            ActiveWorktreeRootSource = profile.ActiveWorktreeRootSource ?? (static () => null),
            // 只是读一个文件在不在,不起进程、不等网络——建环境是设置页的显式一步(见 PythonEnvironment)。
            // 没挂 shell 就没人跑得动它,那时说了也是纯噪声
            PythonInterpreterPath = config.EnableShellExecution && PythonEnvironment.IsReady
                ? PythonEnvironment.InterpreterPath
                : string.Empty,
            // 一个工作区一个家、家里按会话分房间(见 AgentOutputLayout):产出以绝对路径写进历史,
            // 跨会话共用目录时同名文件会静默盖掉别的会话的图。没有会话(能力预览)时退回根,那条路不跑轮次
            PythonOutputDirectory = config.EnableShellExecution && PythonEnvironment.IsReady
                ? EnsureDirectory(profile.OutputFolderName.Length > 0
                    ? AgentOutputLayout.GetRoomAbsolutePath(profile.OutputFolderName)
                    : AgentOutputLayout.RootPath)
                : string.Empty,
            // 草稿目录不随 Python 起落:文件工具独占时测试脚本照样有地方去。
            // 建好它(shell 重定向不像 Write 那样按需建父目录)
            OutputRoomDirectory = outputRoom,
            // 读宿主 PATH 属于"读外部世界",只能在这里做——AgentAssembler 是不碰单例的纯函数
            ShellEnvironment = config.EnableShellExecution
                ? BuildShellEnvironment(PythonEnvironment.BuildActivationEnvironment(), outputRoom, memoryDirectory,
                    worktreesRoot)
                : null,
            // 提前读出:子代理要继承同一份
            WorkspaceInstructions = WorkspaceInstructionsLoader.Load(profile.WorkspacePath),
            ModelSupportsVision = CurrentModel(profile)?.IsVisionModel == true,
            ImageModelsConfigured = ImageGenerationService.Shared.HasConfiguredModel,
            MountedAgents = config.EnableSubAgent
                ? CharacterRunnerFactory.ResolveMountedAgents(profile.Character)
                : [],
            Mcp = McpManager.Instance.Resolve(profile.WorkspacePath, config.DisabledExtensions, outputRoom),
            SkillsSource = SkillCatalog.Instance.BuildSkillsSource(config.DisabledSkills),
            BuiltInSkills = disableSkillsProvider
                ? SkillCatalog.Instance.AvailableBuiltIns(config.DisabledSkills)
                : [],
            // 全局开关在装配时固化:关掉后技能 provider(广告列表 + 三个工具)整体消失,
            // 由 AgentAssemblyFacts 入账触发重建
            DisableSkillsProvider = disableSkillsProvider,
            MemoryDirectory = memoryDirectory,
            WorktreesRoot = worktreesRoot,
            // 模型用哪个 shell 也是装配事实:空 = 跟随系统默认,填了强制换壳。
            // 在 Resolve 读而不是 AgentAssembler 现取,好让装配保持"不碰单例的纯函数"
            ShellBinaryPath = AgentSettingConfig.Current.ShellBinaryPath,
        };
    }

    /// 派活者的能力配置:按会话找角色。派活者可能已被删除——那时返回 null 而不是抛,
    /// 子会话仍能打开与续跑(能力只会更小,不会更大)
    private static AgentToolConfig? ResolveParentConfig(SubAgentIdentity? identity)
    {
        if (identity == null) return null;
        ChatSessionMeta? parent = SessionManager.Instance.GetMeta(identity.ParentSessionId);
        if (parent == null) return null;
        return CharacterManager.Instance.GetCharacterData(parent.CharacterId).Tools;
    }

    /// 会话绑定模型优先,回落全局当前模型——与 LazyChatClient 同一解析次序
    private static ModelRunningData? CurrentModel(AgentBuildProfile profile) => profile.ResolveCurrentModel();

    /// <summary>此刻的有效工作目录：active worktree 或主工作区（未绑工作区时回落到沙箱目录）</summary>
    /// <returns>有效目录绝对路径</returns>
    public string EffectiveWorkingDirectory()
    {
        string live = EffectiveWorkingDirectorySource();
        return live.Length > 0 ? live : WorkingDirectory;
    }

    /// <summary>
    /// 本会话工具的路径口径。简写的写法随 shell 而定，所以要等 shell 解析出来再建
    /// </summary>
    /// <param name="shellBinary">实际解析出的 shell；没挂 shell 为空</param>
    /// <returns>路径解析口径（静态基准，供历史投影等不随切换改写的场合用）</returns>
    public AgentPathResolver CreatePathResolver(string? shellBinary) =>
        new(WorkingDirectory, OutputRoomDirectory, MemoryDirectory, shellBinary,
            SessionManager.TranscriptPathOf(Profile.SessionId), WorktreesRoot);

    /// <summary>
    /// 工具与审批共用的活路径口径：相对路径基准现取有效目录，草稿/记忆/worktree 根仍按主工作区固定。
    /// 历史投影刻意不用它，免得切换 worktree 改写旧消息的路径形态、断掉前缀缓存
    /// </summary>
    /// <param name="shellBinary">实际解析出的 shell；没挂 shell 为空</param>
    /// <returns>活路径口径</returns>
    public AgentPathResolver CreateLivePathResolver(string? shellBinary) =>
        new(WorkingDirectory, OutputRoomDirectory, MemoryDirectory, shellBinary,
            SessionManager.TranscriptPathOf(Profile.SessionId), WorktreesRoot,
            workspaceRootSource: EffectiveWorkingDirectory);

    /// <summary>
    /// 合出 shell 的追加环境（见 <see cref="ShellEnvironment"/>）
    /// </summary>
    /// <param name="activation">venv 激活变量；受管环境未就绪为 null</param>
    /// <param name="outputRoom">草稿目录；没有为空串</param>
    /// <param name="memoryDirectory">记忆目录；没有为空串</param>
    /// <param name="worktreesRoot">worktree 根；没有（未绑工作区）为空串</param>
    /// <returns>追加的环境变量；什么都不加为 null</returns>
    internal static IReadOnlyDictionary<string, string?>? BuildShellEnvironment(
        IReadOnlyDictionary<string, string?>? activation, string outputRoom, string memoryDirectory,
        string worktreesRoot = "")
    {
        Dictionary<string, string?> environment = activation == null ? new() : new(activation);
        if (outputRoom.Length > 0) environment[AgentPathResolver.DraftVariable] = outputRoom;
        if (memoryDirectory.Length > 0) environment[AgentPathResolver.MemoryVariable] = memoryDirectory;
        if (worktreesRoot.Length > 0) environment[AgentPathResolver.WorktreesVariable] = worktreesRoot;
        return environment.Count > 0 ? environment : null;
    }

    private static string GetScratchDirectory() => EnsureDirectory(AppPaths.Cache.Scratch);

    private static string EnsureDirectory(string path)
    {
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        return path;
    }
}
