/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution.Prompts;
using UiharuMind.Core.Configs;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools.Browser;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Core.AI.Execution.Tools;

/// <summary>
/// 子代理工具:主代理把大范围的探查/调研任务委派出去,结论以报告回到工具返回值,
/// 过程不吃主上下文。
///
/// <b>一次委派 = 一个真会话</b>(子会话):建 <see cref="ChatSession"/>、进索引、正常落盘,
/// 然后跑<b>它自己的</b> <see cref="TurnDriver"/>——与定时任务的无头轮次同一套编排。
/// 于是落盘、续跑、再对话三件事全部沿用会话的既有能力,不另立实体(见 ADR 0021)。
///
/// <b>一律后台执行</b>(见 ADR 0025):工具当场返回一句「已派出、尚无结果」——那是一条合法且
/// 已配对的工具结果,派活者那一轮照常自洽地封存。子代理跑完之后,回信经
/// <see cref="Delivery.SessionDelivery"/> 送回:派活者醒着就插进那一轮,闲着才落进历史、
/// 再起一轮<b>没有用户消息</b>的唤醒轮(ADR 0062)。编排归 <see cref="BackgroundSubAgentDispatcher"/>,本类只管跑那一轮。
///
/// <b>审批通道</b>:请求登记到 <see cref="ToolCall.SessionApprovalRegistry"/>,由子会话窗口
/// 画出卡片。<b>不再先问派活者那一轮</b>——它在子代理开跑前就结束了,恒定接不住。
/// 于是那条「有审批在等你」的提示是承重的:<see cref="NestedApprovalTimeout"/> 到期按拒绝收口。
///
/// 不变量:子代理工具集<b>绝不含往下委派的两把</b>(无限递归),也不含主代理特有的那批
/// (技能/定时任务/记忆检索);能力取「自己的 ∩ 派活者的」。
/// 它可以有一把自己的 <c>SendMessage</c>(<see cref="ParentMessageTool"/>,收件人固定是派活者)——连 <c>to</c> 都没有,
/// 只发往唯一的父会话,递归无从发生。均由测试钉住。
/// </summary>
public static class SubAgentTool
{
    /// <summary>
    /// 新开一位子代理的工具名。提示词里提到本工具时一律引用这个常量,写死字面量迟早对不上。
    ///
    /// <b>拆法对齐 Claude Code</b>(ADR 0065):新开、续聊各一把。名字取动宾式(与 <c>SendMessage</c>、
    /// <c>StartBackgroundTask</c> 同一套),「这一下是新开」写在名字上。
    /// ADR 0044 曾把两者归一成一把 <c>SendMessage</c>,实测弱模型因此想不到要委派
    /// (用户说「找个人审」,0/3 委派),而 <c>to</c> 一个参数兼三义(留空新开 / 人名 / 编号)
    /// 又招来编名字、该续不续。0044 的对话语义保留:对方能反问,回信以来信交回。
    /// </summary>
    public const string ToolName = "CreateAgent";

    /// <summary>
    /// 给聊过的子代理续发消息的工具名(含对方还在干活时的插话)。与群发言工具同名不冲突:
    /// 群成员装配时去掉了委派(<see cref="AgentToolConfig.WithoutDelegation"/>),两者从不同场
    /// </summary>
    public const string MessageToolName = "SendMessage";

    private const int MaxLabelLength = 40; //身份与标题的长度上限：署名、窗口标题、身份句都用它

    /// <summary>
    /// 派活会话的无人值守审批通道（按派活者的会话标识）：派活者的审批一条都不问时（目标模式勾了
    /// 「自动同意审批」），它派出的子代理也一条都不问。没有为 null。
    ///
    /// 每批现问（目标模式中途结束或取消勾选，下一批就回落），通道按一次委派冻结。
    /// 由装配入口注入：Core 的执行层不该知道目标模式
    /// </summary>
    public static Func<string, ApprovalResolver?>? InheritedUnattendedApprovals { get; set; }

    /// <summary>
    /// 派活会话是否在目标模式里（按派活者的会话标识）。在则它派出的子代理按交互档墙钟
    /// （<see cref="Timeout"/>）跑，不落无人值守档的 30 分钟——目标模式就是让模型自己
    /// 推进的，夜里派出去的实现活常超 30 分钟（实机 1800s 整被掐、报告只有几十字符）。
    /// 没有为 null（不豁免）。
    ///
    /// 只抬墙钟，不碰审批：attended 仍按原值算，目标模式无人值守的审批走
    /// <see cref="InheritedUnattendedApprovals"/>（勾了自动同意才放行），两边语义不混。
    /// 由装配入口注入：Core 的执行层不该知道目标模式
    /// </summary>
    public static Func<string, bool>? InGoalModeSource { get; set; }

    /// <summary>
    /// 子代理的工具循环轮次上限(传给框架的 <c>MaximumIterationsPerRequest</c>,
    /// 到顶即停止循环并把已有进展作为响应返回,不抛异常)。
    ///
    /// 存在的理由是<b>无人值守</b>:定时任务到点后没人看着,一个跑偏的子代理会一直烧下去。
    /// 交互场景下用户看得见嵌套过程、也按得动停止,不靠这条兜底。
    /// </summary>
    public const int MaxIterations = 32768;

    /// <summary>
    /// 同一个子会话连续几轮一个字都没产出就刹住重发。
    ///
    /// <para>
    /// 派活方拿到空白回执时无法分辨「它没话说」和「这一轮废了」，于是立刻再发一遍——
    /// 上游真出问题时这就是一条几十秒一轮的失败循环（实机连着三轮 <c>elapsed=45s report=10 chars</c>）。
    /// 两次是刻意的：一次空白可能是抖动，两次连着空白基本就是链路/请求的问题，原地重发只会继续付费。
    /// </para>
    /// <para>
    /// 过 <see cref="BlankTurnWindow"/> 之后自动失效：那是隔了很久的重新尝试，不该被旧账挡住。
    /// </para>
    /// </summary>
    internal const int MaxBlankTurnStreak = 2;

    /// <summary>
    /// 退化循环后换路继续原任务的最大次数。检测本身要连续 3 轮完全相同才触发，
    /// 两次换路等于最多再给 6 轮；还走不出来就是这条路真不通，停手让主代理接。
    /// </summary>
    private const int MaxLoopRecoveries = 2;

    /// <summary>空转计数的有效期，超过它重新计数（见 <see cref="MaxBlankTurnStreak"/>）</summary>
    internal static readonly TimeSpan BlankTurnWindow = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, (int Count, DateTimeOffset At)> _blankTurns = new(); //子会话 → (连续空转轮次, 这一串的第一次)

    /// <summary>
    /// 交互场景的墙钟上限。宽松是因为用户看得见、也按得动停止。
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromHours(24);

    /// <summary>
    /// 无人值守(定时任务)的墙钟上限。<b>与交互档分开定价</b>:那一档没人看着,
    /// 而主力模型已转为远程——本地跑偏烧的是电,远程跑偏是账单事件(见 ADR 0022)。
    /// </summary>
    public static readonly TimeSpan UnattendedTimeout = TimeSpan.FromMinutes(30);

    /// <summary>嵌套审批连续被拒造成的追加轮次上限,学无头路径的 <c>MaxApprovalRounds</c>——
    /// 模型若执意重试同一动作,无限拒绝等于无限烧轮次。用户批准一次即清零(见
    /// <see cref="ToolCall.NestedApprovalResolver"/>),掐的只是空转</summary>
    private const int MaxDeniedApprovalRounds = 4;

    private const int MaxListedConversations = 8; //报错里列几位聊过的人:按最近排,够认出想找的那位即可

    /// <summary>
    /// 嵌套审批等用户点选的上限。只发生在有人看着时：无人值守上游当场拒绝，轮不到等待。
    /// 到期/取消按拒绝收口、轮次继续，报告里点名哪些活没干成。
    ///
    /// ⚠️ 后台化之后<b>没人陪着等</b>了（派活者那一轮早已结束）。这个值刻意维持 5 分钟，
    /// 代价是那条通知变成承重的——弹不出来，这次委派基本等于白跑。见 ADR 0025。
    /// </summary>
    public static readonly TimeSpan NestedApprovalTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 完全自动档下嵌套审批自动放行的理由(送给模型,也进日志)。措辞三件事:谁决定的、
    /// 凭什么、用户去哪看——放行即落子,不说清等于偷偷改盘。
    /// </summary>
    private const string FullAutoApprovalReason =
        "未询问即自动放行：派活会话运行在 FullAuto 模式。"
        + "这一决定会在运行报告里向用户说明。";

    /// <summary>
    /// 回执末行 <c>[sub-session: xxx]</c> 的宽容认法：<c>to</c> 里整行原样粘回来也认。
    /// 模型看到的标识是真实 ID 的前 8 位短号（<see cref="SubSessionIdAlias.Short"/>），
    /// 这里多放行 <c>-</c> 与 <c>_</c> 只是防复制时带上的变体，不代表系统会发出这种标识。
    /// </summary>
    private static readonly Regex SubSessionRef = new(@"\[sub-session:\s*([A-Za-z0-9\-_]+)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 嵌套审批是否该自动放行：有人守着 + 完全自动档。无人值守不放（没人看着时静默改盘比停下更糟），
    /// 低档位照旧问人（越界写入的例外登记见 ADR 0032）。
    /// </summary>
    internal static bool ShouldAutoApproveNestedApprovals(bool attended, int permissionModeIndex) =>
        attended && permissionModeIndex == (int)EAgentPermissionMode.FullAuto;

    /// <summary>
    /// 完全自动档下这条嵌套审批放不放行。扩展调用例外（ADR 0079）：完全自动档本就不放行它，
    /// 走到这里的是没被会话放行的一般命令或硬问的（接管等的是用户的手，自动批了等于替用户谎称「做完了」）——
    /// 照常登记，等用户去点
    /// </summary>
    /// <param name="request">嵌套审批请求</param>
    /// <returns>放行的理由；不放行为 null</returns>
    internal static string? FullAutoApprovalFor(ToolApprovalRequestContent request) =>
        ExtensionCalls.IsCall(request.ToolCall as FunctionCallContent) ? null : FullAutoApprovalReason;

    /// <summary>
    /// 一次委派要用到的全部上下文。子会话的字段几乎全部从派活者继承——
    /// 工作目录、权限档、shell 预授权,以及"谁派的"。
    /// </summary>
    public sealed record LaunchContext
    {
        /// <summary>派活者的会话标识(落成子会话的 <c>ParentSessionId</c>)</summary>
        public required string ParentSessionId { get; init; }

        /// <summary>继承的工作目录</summary>
        public string? WorkspacePath { get; init; }

        /// <summary>派活者此刻激活的 worktree 根（子会话继承；空 = 主工作区）</summary>
        public string? InheritedActiveWorktreeRoot { get; init; }

        /// <summary>继承的权限档序号</summary>
        public int PermissionModeIndex { get; init; }

        /// <summary>继承的 shell 预授权模式</summary>
        public IReadOnlyList<string>? PreAuthorizedShellPatterns { get; init; }

        /// <summary>派活者会话的产出目录名(相对 AgentOutputLayout.RootPath);子代理的产出落这里</summary>
        public string? ParentOutputFolderName { get; init; }

        /// <summary>本工具装配成哪一档子代理</summary>
        public required SubAgentProfile Profile { get; init; }

        /// <summary>可点名的子智能体名单;为空则只有通用匿名子代理</summary>
        public required IReadOnlyList<SubAgentChoice> Roster { get; init; }

        /// <summary>本轮有没有人看着（每轮现取，见 <c>AgentBuildProfile.IsAttendedSource</c>）</summary>
        public Func<bool>? IsAttendedSource { get; init; }

        /// <summary>派活时把子会话标识交给界面</summary>
        public Action<string, string>? SubSessionStarted { get; init; }

        /// <summary>有没有人看着这一跑</summary>
        public bool IsAttended => IsAttendedSource?.Invoke() ?? false;
    }

    /// <summary>
    /// 创建委派的两把工具:<see cref="ToolName"/> 新开、<see cref="MessageToolName"/> 续聊
    /// </summary>
    /// <param name="context">派活上下文</param>
    /// <returns>两把工具,新开在前</returns>
    public static IReadOnlyList<AITool> Create(LaunchContext context) =>
        [CreateLaunch(context), CreateMessage(context)];

    private static AITool CreateLaunch(LaunchContext context)
    {
        // 刻意没有"自定义子代理提示词"这个参数。曾经有过,实测本地模型往里填的是与 prompt 重复的
        // 泛泛套话,既没信息量又挤掉了固定段该起的作用。要给对方换人格,
        // 请在角色上挂一个子智能体,而不是让模型现编。
        if (context.Roster.Count == 0)
        {
            // 没挂子角色就没有 character:schema 里没有可填名字的地方,也就编不出名字
            // (ADR 0044 补注:弱模型见到「可以填名字」就自己造一个)
            return ToolJson.CreateFunction(
                ([Description(SubAgentToolPrompts.PromptParam)] string prompt,
                    [Description(SubAgentToolPrompts.TopicParam)]
                    string? topic = null,
                    [Description(SubAgentToolPrompts.ModelParam)]
                    string? model = null,
                    [Description(SubAgentToolPrompts.ModeParam)]
                    string? mode = null) => Launch(context, prompt, null, topic, model, mode),
                ToolName,
                SubAgentToolPrompts.AgentDescription);
        }

        // character 的说明随名单装配时拼(SubAgentToolPrompts.BuildCharacterParam),[Description] 只能写常量
        AIFunction function = ToolJson.CreateFunction(
            ([Description(SubAgentToolPrompts.PromptParam)] string prompt,
                string? character = null,
                [Description(SubAgentToolPrompts.TopicParam)]
                string? topic = null,
                [Description(SubAgentToolPrompts.ModelParam)]
                string? model = null,
                [Description(SubAgentToolPrompts.ModeParam)]
                string? mode = null) => Launch(context, prompt, character, topic, model, mode),
            ToolName,
            SubAgentToolPrompts.AgentDescription);
        return new ParameterDescriptionFunction(function, "character",
            SubAgentToolPrompts.BuildCharacterParam(context.Roster));
    }

    private static AITool CreateMessage(LaunchContext context) =>
        ToolJson.CreateFunction(
            ([Description(SubAgentToolPrompts.ToParam)] string to,
                [Description(SubAgentToolPrompts.MessageParam)]
                string message) => SendAsync(context, to, message),
            MessageToolName,
            SubAgentToolPrompts.SendMessageDescription);

    /// <summary>
    /// 给聊过的人续发一条。<c>to</c> 只收本会话派出过的子会话标识（短号或完整 ID）；
    /// 短号撞车则列出完整 ID 让它挑。填了人名或留空都是想新开，报错指回 <see cref="ToolName"/>。
    ///
    /// 不是子代理时再看是不是<b>本会话建的群</b>（<see cref="GroupMessageChannel"/>）或<b>普通单聊</b>
    /// （<see cref="SessionMessenger"/>）：那里收群名/短号/单聊标题，发出去不等对方跑完，
    /// 起一个等待任务在波末或轮末把最后一句送回<b>本会话</b>（<see cref="LaunchContext.ParentSessionId"/>）。
    /// 子代理优先——两者撞名时延续「续聊」这个旧意图
    /// </summary>
    private static Task<string> SendAsync(LaunchContext context, string? to, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return Task.FromResult("Error: 消息不能为空。");

        string? target = NormalizeTo(to);
        if (target == null)
        {
            return Task.FromResult(UnknownRecipient(context, null));
        }

        // 按索引反查而不是猜标识格式:模型手里是短号,精确 Load 永远对不上(实测新委派因此全部续不上)
        IReadOnlyList<ChatSessionMeta> runs = SubSessionIdAlias.Match(context.ParentSessionId, target);
        if (runs.Count == 1) return ContinueAsync(context, runs[0].SessionId, message);
        if (runs.Count > 1) return Task.FromResult(AmbiguousRun(target, runs));

        IReadOnlyList<ChatSessionMeta> groups = GroupMessageChannel.Match(target);
        if (groups.Count == 1) return Task.FromResult(GroupMessageChannel.Post(groups[0], message, context.ParentSessionId));
        if (groups.Count > 1) return Task.FromResult(AmbiguousGroup(target, groups));

        IReadOnlyList<ChatSessionMeta> chats = SessionMessenger.Match(target);
        if (chats.Count == 1) return Task.FromResult(SessionMessenger.Post(chats[0], message, context.ParentSessionId));
        if (chats.Count > 1) return Task.FromResult(AmbiguousChat(target, chats));

        return Task.FromResult(UnknownRecipient(context, target));
    }

    /// <summary>
    /// 单聊标题/会话短号撞车：与 <see cref="AmbiguousRun"/> 同一口径，把候选的短号交给模型挑
    /// </summary>
    private static string AmbiguousChat(string target, IReadOnlyList<ChatSessionMeta> chats)
    {
        IEnumerable<string> lines = chats.Select(x =>
            $"- 《{x.Title}》[{SubSessionIdAlias.Short(x.SessionId)}]");
        return $"Error: '{target}' 匹配了多个单聊：\n"
               + string.Join("\n", lines)
               + "\n把你要的那一个的会话短号或标题作为 `to` 传进来。";
    }

    /// <summary>
    /// 群名撞车：与 <see cref="AmbiguousRun"/> 同一口径，把候选的短号交给模型挑
    /// </summary>
    private static string AmbiguousGroup(string target, IReadOnlyList<ChatSessionMeta> groups)
    {
        IEnumerable<string> lines = groups.Select(x =>
            $"- 《{x.Title}》[{SubSessionIdAlias.Short(x.SessionId)}]");
        return $"Error: '{target}' 匹配了多个群：\n"
               + string.Join("\n", lines)
               + "\n把你要的那一群的短号或群名作为 `to` 传进来。";
    }

    /// <summary>
    /// 短号撞车：把各候选的完整 ID 交给模型挑。它手里只有 8 位，让它「多给几位」它给不出来
    /// </summary>
    private static string AmbiguousRun(string target, IReadOnlyList<ChatSessionMeta> runs)
    {
        // 候选在前、指令紧跟。正文必须不以 [sub-session: …] 收尾——否则回放时
        // ToolCallItem.ParseSubSessionId 的正则（锚在末行末尾）会把这张报错卡误挂「查看过程」入口
        IEnumerable<string> lines = runs.Select(x =>
            $"- [sub-session: {x.SessionId}]" + (x.SubAgentName.Length > 0 ? $" ({x.SubAgentName})" : string.Empty));
        return $"Error: '{target}' 匹配了多个之前的会话：\n"
               + string.Join("\n", lines)
               + "\n把你要的那位的完整 id 作为 `to` 传进来。";
    }

    /// <summary>
    /// 收件人规范化：空与纯空白为 null，其余原样返回（trim 后）。
    ///
    /// 宽容：模型常把回执末行的 <c>[sub-session: xxx]</c> 整行原样粘进 <c>to</c>
    /// （实测两连错都是这么来的）。这里把方括号里的编号剥出来，后续按会话标识续跑；
    /// 只传裸编号当然也行，两边等价。
    /// </summary>
    /// <param name="to">模型填的收件人</param>
    /// <returns>空为 null；否则返回规范化后的收件人</returns>
    internal static string? NormalizeTo(string? to)
    {
        string? target = string.IsNullOrWhiteSpace(to) ? null : to.Trim();
        if (target == null) return null;
        Match marker = SubSessionRef.Match(target);
        if (marker.Success) return marker.Groups[1].Value;
        return target;
    }

    /// <summary>
    /// <see cref="MessageToolName"/> 的收件人不认识时的回话。<b>三条路都给</b>:模型此刻不知道
    /// 自己是想续聊却抄错了编号、想新开一位，还是想往某个群/单聊里说一句——只说一条它会在另一条上再错一次。
    ///
    /// 聊过的人直接列出来照抄:只说"去回执里找标识",模型会凭印象补写(实测把短号补成 GUID),
    /// 对不上就另起新人,前面做过的全丢。最近的单聊也列出来:模型不知道会场里有哪些会话,
    /// 光说「`to` 填单聊标题」它编不出来。名单有限量,不会长得不可读
    /// </summary>
    private static string UnknownRecipient(LaunchContext context, string? target)
    {
        string error = (target == null ? "Error: `to` 为空。 " : $"Error: 没有 '{target}' 这个会话。 ")
                       + $"要新开一位，用 `{ToolName}`。";

        List<ChatSessionMeta> earlier = SessionManager.Instance.GetSubSessions(context.ParentSessionId);
        StringBuilder text = new(error);
        if (earlier.Count > 0)
        {
            IEnumerable<string> lines = earlier.Take(MaxListedConversations).Select(x =>
            {
                string who = x.SubAgentName.Length > 0 ? x.SubAgentName : x.Title; //身份即会话标题
                return $"- [sub-session: {SubSessionIdAlias.Short(x.SessionId)}]" +
                       (who.Length > 0 ? $" — {who}" : string.Empty);
            });
            text.Append("\n本会话里你已联系过的人（把 id 传给 `to` 即可继续）：\n").AppendJoin("\n", lines);
        }

        IReadOnlyList<ChatSessionMeta> chats = SessionMessenger.RecentSingles(MaxListedConversations);
        if (chats.Count > 0)
        {
            IEnumerable<string> lines = chats.Select(x =>
                $"- 《{x.Title}》[{SubSessionIdAlias.Short(x.SessionId)}]");
            text.Append("\n最近的单聊（`to` 填标题或短号，就以用户的名义往那边说一句；那边回完会自动送一封回信）：\n")
                .AppendJoin("\n", lines);
        }

        return text.ToString();
    }

    /// <summary>
    /// 点名选角色。<c>character</c> 先按推荐名单（挂载的子智能体）匹配：角色卡标识、装配名
    /// （<see cref="AgentOptionsFactory.SanitizeAgentName"/> 的产物，中文名会被滤成标识）、显示名；
    /// 名单里没有就放宽到全角色库——只要角色存在就能点名（装配不校验名单，见
    /// <see cref="SubAgentAssembly.BuildSubSessionAssembly"/> 的 <c>named</c> 分支）
    /// </summary>
    internal static SubAgentChoice? PickChoice(IReadOnlyList<SubAgentChoice> roster, string agent)
    {
        string wanted = agent.Trim();
        if (wanted.Length == 0) return null;

        SubAgentChoice? inRoster = MatchInRoster(roster, wanted);
        if (inRoster != null) return inRoster;

        // 放宽到全角色库：按标识或显示名，存在即认
        CharacterData? card = CharacterManager.Instance.CharacterDataDictionary.Values.FirstOrDefault(x =>
            string.Equals(x.CharacterId, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.CharacterName, wanted, StringComparison.OrdinalIgnoreCase));
        return card == null
            ? null
            : new SubAgentChoice(AgentOptionsFactory.SanitizeAgentName(card.CharacterName, card.CharacterId),
                card.Description, card.CharacterId);
    }

    private static SubAgentChoice? MatchInRoster(IReadOnlyList<SubAgentChoice> roster, string wanted)
    {
        SubAgentChoice? byId = roster.FirstOrDefault(x =>
            string.Equals(x.CharacterId, wanted, StringComparison.OrdinalIgnoreCase));
        if (byId != null) return byId;

        SubAgentChoice? byName = roster.FirstOrDefault(x =>
            string.Equals(x.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName;

        return roster.FirstOrDefault(x =>
            CharacterManager.Instance.CharacterDataDictionary.TryGetValue(x.CharacterId, out CharacterData? card)
            && string.Equals(card.CharacterName, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// <see cref="ToolName"/> 的 <c>character</c> 不在名单也不在角色库里。只有挂了子角色才会走到这里
    /// (没挂就没有这个参数)。
    /// </summary>
    private static string UnknownSubagentType(LaunchContext context, string name) =>
        $"Error: 角色库中没有 '{name}'。可点名的（挂载的子智能体）：{string.Join(", ", context.Roster.Select(x => x.Name + "（" + x.CharacterId + "）"))}; "
        + "或留空 `character`（用通用子代理）。";

    /// <summary>
    /// 发信人插话的前缀。子代理提示词明确区分「用户在窗口说话」与「给它发消息的会话追问」，
    /// 插话以 user 身份进流时必须自报家门，否则子代理会把它当成用户的话。
    /// 跑中注入与排队续跑两分支都用它；落盘带前缀：它本来就是发信人说的，原样留痕才是实话。
    /// 名字跟随 ADR 0044 的对话心智（委派 = 给对方发消息），不再叫「派活方」
    /// </summary>
    internal const string ParentInterjectionPrefix = "【主代理】";

    /// <summary>
    /// 从派活上下文建一个子会话。<b>委派（<see cref="Launch"/>）与脑（<see cref="BrainTool"/>）共用</b>——
    /// 子会话字段几乎全部从派活者继承，差异只有类型、身份卡、标题与模型。两处各写一遍就会漂移。
    /// </summary>
    internal static ChatSession CreateSubSession(LaunchContext context, ESubAgentType type,
        string characterId, string title, string description, string name, string topic, string? modelName)
    {
        ChatSession session = new()
        {
            CharacterId = characterId,
            // 子会话恒为 agent 形态。<b>不跟着身份卡的身份走</b>：用户可以把一张普通角色卡
            // （IsAgent = false）设成通用子代理的默认人格，若让形态派生，装配会判成只能纯对话的
            // Chat 形态——工具与工作目录整份消失，子代理变成只会说话的哑巴，而界面上一切正常。
            IsAgentForm = true,
            Title = title,
            Description = description,
            WorkspacePath = context.WorkspacePath,
            PermissionModeIndex = context.PermissionModeIndex,
            PreAuthorizedShellPatterns = context.PreAuthorizedShellPatterns,
            ParentSessionId = context.ParentSessionId,
            ParentOutputFolderName = context.ParentOutputFolderName,
            SubAgentType = type,
            SubAgentName = name,
            SubAgentRole = topic,
            SessionModelName = modelName,
        };
        // 继承派活者的 active worktree：登记带工作区守卫，子代理自己 set 也可覆盖
        if (!string.IsNullOrWhiteSpace(context.InheritedActiveWorktreeRoot))
        {
            session.AddSessionApprovedWorktreeRoot(context.InheritedActiveWorktreeRoot, context.WorkspacePath);
            session.ActiveWorktreeRoot = context.InheritedActiveWorktreeRoot;
        }

        return session;
    }

    /// <summary>
    /// 派一位出去。<c>mode</c> 选档位（general / explore / review / design，ADR 0112），
    /// 它只决定<b>产出纪律、身份卡与模型</b>——<b>不决定权限边界与工具集</b>（四档同一份，
    /// 能不能改由权限档回答），人格仍由 <c>agent</c> 点名决定。三者正交。
    /// </summary>
    private static string Launch(LaunchContext context, string task, string? agent, string? topic = null,
        string? model = null, string? mode = null)
    {
        if (string.IsNullOrWhiteSpace(task)) return "Error: 任务不能为空。";

        // 档位认不出来就当场回绝：静默落进通用档会让它「以为派了个评审，实际派了个通用档」，
        // 而模型没有任何别的渠道能发现这件事
        if (!SubAgentMode.TryParse(mode, out ESubAgentType type)) return SubAgentMode.Reject(mode);

        // 空 agent 走默认;点了名才进花名册挑选,挑不到才报错
        SubAgentChoice? choice = null;
        if (!string.IsNullOrWhiteSpace(agent))
        {
            choice = PickChoice(context.Roster, agent);
            if (choice == null)
            {
                return UnknownSubagentType(context, agent.Trim());
            }
        }

        // 没点档位（mode 空，解析成 General）就沿用派活者那一档；点了名的那几档各取自己的档案
        SubAgentProfile profile = type == ESubAgentType.General ? context.Profile : SubAgentProfile.Of(type);
        string? normalizedTopic = NormalizeTopic(topic);
        ModelChoice modelChoice = ResolveSubAgentModelName(profile, model);
        ChatSession session = CreateSubSession(context, profile.Type,
            // 匿名子代理用身份角色卡,不沿用派活者的——否则子会话窗口会顶着派活者的
            // 名字和头像,看起来像在跟主代理说话。通用档可能是用户指定的默认卡（人格也从它取），
            // 探索 / 评审 / 设计各有自己的卡，署名上能看出这次派的是谁。
            // 能力仍然直接取派活者那一份(不经交集,见 SubAgentAssembly.BuildFromPlan)
            choice?.CharacterId ?? AnonymousCharacterOf(profile.Type),
            BuildTitle(task, normalizedTopic), task,
            choice?.Name ?? string.Empty, normalizedTopic ?? string.Empty, modelChoice.Name);
        SessionManager.Instance.Add(session);
        NoteStarted(context, session.SessionId);

        return DispatchToBackground(context, session, task, modelChoice.Notice);
    }

    private static async Task<string> ContinueAsync(LaunchContext context, string subSessionId, string message)
    {
        if (string.IsNullOrWhiteSpace(subSessionId)) return "Error: 子会话不能为空。";
        if (string.IsNullOrWhiteSpace(message)) return "Error: 消息不能为空。";

        ChatSession? session = SessionManager.Instance.Load(subSessionId);
        if (session == null) return $"Error: 没有 '{subSessionId}' 这个会话。";
        // 只允许续自己派出去的那些:子会话是按派活者归属的,跨会话续跑等于绕过能力交集
        if (!string.Equals(session.ParentSessionId, context.ParentSessionId, StringComparison.Ordinal))
        {
            return $"Error: '{subSessionId}' 不是本会话里你联系过的人。";
        }

        // 跑着就实时插话:新起一轮要等执行者闸门放行(它整轮持有),纠偏得等整轮跑完。
        // 插话走注入队列,在下一次模型请求前消费,效果并入当前轮的报告,不另交报告。
        if (SessionManager.Instance.Running.IsBusy(session.SessionId))
        {
            // 动态插话是「中途回复」：收尾后的报告会自动交回，不需要调工具——对这条插话立即作答
            // 必须用子代理自己那把 SendMessage（ParentMessageTool）发回来。脑（同步、只读、不反问）
            // 没有这把工具，它的回答当场返回，只让它直接作答即可
            string replyDirective = session.SubAgentType == ESubAgentType.Brain
                ? $"\n***\n【这是主代理动态发给你的消息，正在等你的答复：请在现在这一轮直接回答上面的问题。】"
                : $"\n***\n【这是主代理动态发给你的消息，正在等你的答复：请及时使用 `{ParentMessageTool.ToolName}` 工具回复这条消息，直接发言对方看不到——"
                  + $"收尾后的报告会自动交回，不用调工具；需要你中途回话时才用它。】";
            ChatMessage injection =
                session.CreateMessage(ChatRole.User, ParentInterjectionPrefix + message + replyDirective);
            ChatMessageAnnotations.MarkParentInterjection(injection);
            bool injected = false;
            try
            {
                injected = await session.Runner.TryInjectAsync(new[] { injection }).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // 入队失败就当没成功:回落到排队续跑,消息不丢
                Log.Warning($"Parent interjection failed, falling back to queued turn: "
                            + $"session={session.SessionId}: {e.Message}");
            }

            if (injected)
            {
                NoteStarted(context, session.SessionId);
                return BuildInjectedReceipt(session.Title, session.SessionId);
            }
        }

        // 空转拒绝只针对新起一轮；正在运行的轮次必须保留实时插话纠偏通道。
        if (TryBuildBlankTurnRefusal(session) is { } refusal) return refusal;

        NoteStarted(context, session.SessionId);

        // 没在跑(或注入失败回落到排队续跑):新起一轮。同样自报家门——子代理按【发信人】前缀
        // 区分发信人与用户,续跑轮不带上它,子代理会把它当成用户的话。
        // 只加前缀、不加 MarkParentInterjection:排队续跑的消息就是本轮任务本身,不是 mid-run 插话,
        // 带注记会让报告被错误挂上「additional instructions」跑题提示(见 RunTurnAsync)。
        return DispatchToBackground(context, session, ParentInterjectionPrefix + message);
    }

    /// <summary>
    /// 实时插话的回执(纯函数,可单测)。标记行必须是最后一行——回放历史时卡片靠
    /// <c>ToolCallItem.ParseSubSessionId</c> 的正则认出「这是一次委派」并挂出「查看过程」入口。
    /// </summary>
    /// <returns>当场返回给模型的工具结果</returns>
    public static string BuildInjectedReceipt(string name, string subSessionId) =>
        $"已向执行 {name} 的代理发送消息。\n[sub-session: {SubSessionIdAlias.Short(subSessionId)}]";

    /// <summary>
    /// 把这次委派转入后台并当场给出工具结果。
    ///
    /// <b>「有没有人看着」在此刻定死</b>：<c>IsAttendedSource</c> 是派活者<b>那一轮</b>的
    /// 现取委托，而那一轮马上就要结束了，跑到一半再问它答案已经不作数。
    ///
    /// <b>派活者的审批回应口不再尝试</b>：那一轮已经结束，恒定接不住（见 ADR 0025）。
    /// 嵌套审批直接登记到子会话，等用户去那边点选。
    /// </summary>
    private static string DispatchToBackground(LaunchContext context, ChatSession session, string message,
        string notice = "")
    {
        // 连续空转到顶就不再派发：再发一遍只会再空一遍，而每次都要付一整段上下文
        if (TryBuildBlankTurnRefusal(session) is { } refusal) return refusal;

        bool attended = context.IsAttended;
        return BackgroundSubAgentDispatcher.Dispatch(session,
            token => RunTurnAsync(session, message, attended, token), notice);
    }

    /// <summary>
    /// 记一次「这一轮一个字都没产出」，返回连续次数（过期的旧账在这里归零）
    /// </summary>
    /// <param name="sessionId">子会话标识</param>
    /// <returns>连续空转次数</returns>
    internal static int RecordBlankTurn(string sessionId) => RecordBlankTurn(sessionId, DateTimeOffset.Now);

    /// <summary>记录指定时刻的一次空转，用于固定时间窗口判定。</summary>
    /// <param name="sessionId">子会话标识</param>
    /// <param name="now">本次空转发生时刻</param>
    /// <returns>连续空转次数</returns>
    internal static int RecordBlankTurn(string sessionId, DateTimeOffset now)
    {
        (int Count, DateTimeOffset At) entry = _blankTurns.AddOrUpdate(sessionId,
            _ => (1, now),
            // At 记这一串空白的**第一次**，窗口从那时算起；每轮都刷新成 now 的话，
            // 每 9 分钟空一次就能无限累计，「连续两轮」这条刹车永远踩不下去
            (_, current) => current.At + BlankTurnWindow < now ? (1, now) : (current.Count + 1, current.At));
        return entry.Count;
    }

    /// <summary>清除成功产出后的连续空转记录。</summary>
    /// <param name="sessionId">子会话标识</param>
    internal static void ClearBlankTurn(string sessionId) => _blankTurns.TryRemove(sessionId, out _);

    /// <summary>
    /// 连续空转到顶时的拒发说明；未到顶返回 null。
    ///
    /// <para>
    /// 措辞要同时做到三件事：说清「空白不是结论」、给出可查的方向（日志关键字）、
    /// 留一条人能决定的后路（等一会儿再试 / 换个子会话 / 自己接手）。
    /// 只说「不许再发」会让主代理转而反复问同一个子会话，循环照样在，只是换了形状。
    /// </para>
    /// </summary>
    /// <param name="session">子会话</param>
    /// <returns>工具结果文本；不需要刹车时为 null</returns>
    internal static string? TryBuildBlankTurnRefusal(ChatSession session) =>
        TryBuildBlankTurnRefusal(session, DateTimeOffset.Now);

    /// <summary>按指定时刻判断是否应拒绝启动新一轮。</summary>
    /// <param name="session">子会话</param>
    /// <param name="now">当前判定时刻</param>
    /// <returns>拒绝说明；不需要刹车时为 null</returns>
    internal static string? TryBuildBlankTurnRefusal(ChatSession session, DateTimeOffset now)
    {
        if (!_blankTurns.TryGetValue(session.SessionId, out (int Count, DateTimeOffset At) entry)) return null;
        if (entry.At + BlankTurnWindow < now) return null;
        if (entry.Count < MaxBlankTurnStreak) return null;

        Log.Warning($"Sub-agent dispatch blocked after {entry.Count} blank turn(s): session={session.SessionId}");
        string who = session.SubAgentName.Length > 0 ? session.SubAgentName : session.SubAgentRole;
        return $"Error: 「{who}」连续 {entry.Count} 轮一个字的正文都没产出，这条路上再发一遍大概率还是空白，已先停下。\n"
               + "可能的原因：上游在流里回了错误帧（日志里搜 provider returned an error frame）、连接中途断了，"
               + "或这个子会话的上下文已经大到服务端直接拒绝。\n"
               + $"建议：这一步自己接手，或者换个子会话重开；确实要再试就等 {BlankTurnWindow.TotalMinutes:0} 分钟后，"
               + "并在消息里明确要求它「这一轮必须给出文字结论」，别再让它继续查材料。";
    }

    /// <summary>
    /// 把子会话标识交给界面。<b>必须在开跑之前</b>——"跑着的时候点开看看"正是这件事的重点，
    /// 而工具结果里那份标识要等跑完才有
    /// </summary>
    internal static void NoteStarted(LaunchContext context, string subSessionId)
    {
        string callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId ?? string.Empty;
        if (callId.Length > 0) context.SubSessionStarted?.Invoke(callId, subSessionId);
    }

    /// <summary>
    /// 在子会话上跑一轮,并把结论收成报告。派活与续跑共用——
    /// 两者的差别只有"会话是新建的还是读回来的"
    /// </summary>
    private static async Task<string> RunTurnAsync(ChatSession session, string message, bool attended,
        CancellationToken cancellationToken)
    {
        // 目标模式豁免：派活会话在目标模式里就按交互档墙钟（24 小时）跑，不落 30 分钟无人值守档。
        // 判定用派活者的会话标识（session.ParentSessionId），与 InheritedUnattendedApprovals 同源；
        // 只抬墙钟不碰审批（见 InGoalModeSource 注释）。
        // 注意 attended 本身冻结在派发时刻（DispatchToBackground），这里复用的不是它，
        // 而是按 parentSessionId 现问——目标模式可能在那之后才开始/结束
        TimeSpan limit = ResolveWallClockLimit(attended, session.ParentSessionId);
        using CancellationTokenSource timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(limit);
        return await RunSubSessionTurnAsync(session, message, attended, limit, timeoutSource, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 子代理的墙钟上限：有人看着（或派活会话在目标模式）按交互档 <see cref="Timeout"/>，
    /// 否则按无人值守档 <see cref="UnattendedTimeout"/>。
    ///
    /// 拆出来是为了不让「没人盯着的实现活被 30 分钟掐掉」这种回归有第二次机会：
    /// 判定只差一个注入口，而它会被测试直接钉住（见 SubAgentTool 的目标模式豁免测试）。
    /// </summary>
    /// <param name="attended">派发时刻有没有人看着</param>
    /// <param name="parentSessionId">派活会话标识；目标模式豁免按它问 <see cref="InGoalModeSource"/></param>
    /// <returns>墙钟上限</returns>
    internal static TimeSpan ResolveWallClockLimit(bool attended, string? parentSessionId)
    {
        bool goalMode = InGoalModeSource?.Invoke(parentSessionId ?? string.Empty) == true;
        return attended || goalMode ? Timeout : UnattendedTimeout;
    }

    /// <summary>
    /// 一轮跑完后的收尾判定：是墙钟超时、被停、还是正常结束。
    ///
    /// TurnDriver 把取消的 OCE 吞掉后正常返回（<c>WasCancelled=true</c>），不补判的话
    /// 墙钟超时会被记成「done」、报告不提示超时（实机 1800s 整被掐、报告只有几十字符）。
    /// 三种情形互斥：超时（timeout 请求取消且外部未取消）、被停（driver 取消但 timeout 未动，
    /// 用户按停止是 CancelSession 只取消 driver 内部令牌；外部上游取消也算停止）、正常（其余）。
    /// </summary>
    /// <param name="wasCancelled">TurnDriver 是否以取消收尾（<see cref="TurnDriver.WasCancelled"/>）</param>
    /// <param name="timeoutRequested">本轮墙钟超时源是否已请求取消</param>
    /// <param name="parentCancelled">外部上游令牌是否已取消（属于 stopped，不算 timedOut）</param>
    /// <returns>超时与停止两个布尔</returns>
    internal static (bool TimedOut, bool Stopped) ResolveOutcome(
        bool wasCancelled, bool timeoutRequested, bool parentCancelled)
    {
        bool timedOut = timeoutRequested && !parentCancelled;
        bool stopped = parentCancelled || (wasCancelled && !timeoutRequested);
        return (timedOut, stopped);
    }

    /// <summary>
    /// 在子会话上跑一轮并把结论收成报告。<b>委派（后台）与脑（同步）共用同一份编排</b>：
    /// 差异只有墙钟上限与审批解析器——脑只读、没有审批，传 <c>attended=false</c> 即得空解析器
    /// （<see cref="NestedApprovalResolver.Create"/> 无人值守档返回 null）。
    /// 脑那边由 <see cref="BrainTool"/> 调用，同步等它跑完，当场把报告作为工具结果返回。
    /// </summary>
    /// <param name="session">子会话（新建或读回）</param>
    /// <param name="message">这一轮的任务/追问</param>
    /// <param name="attended">有没有人看着（决定嵌套审批档；脑恒为 false）</param>
    /// <param name="limit">墙钟上限（委派按人看分档，脑恒为 <see cref="BrainTool.Timeout"/>）</param>
    /// <param name="timeoutSource">链到调用方令牌上的超时源，超时与外部停止由此区分</param>
    /// <param name="parentToken">调用方令牌（外部停止时已取消，据此不吞取消）</param>
    /// <returns>报告文本</returns>
    internal static async Task<string> RunSubSessionTurnAsync(ChatSession session, string message,
        bool attended, TimeSpan limit, CancellationTokenSource timeoutSource,
        CancellationToken parentToken)
    {
        SubAgentTurnSink turnSink = new();
        bool timedOut = false;
        bool stopped = false; //被用户/外部停掉。派活者的令牌回答不了,只有 TurnDriver 知道
        int unansweredClosed = 0; //审批未决封掉的孤儿调用数(正常结束路径用,见下)
        int loopRecoveries = 0; //退化后换路继续的次数,报告里要交代
        bool usedSummaryRound = false; //报告是否靠追加的「请总结」轮补出来的,要交代来源
        // 委派期间主代理那一头是同步阻塞的,日志里不留痕就只剩一段无法解释的沉默——
        // 用户看着像卡死(实际是子代理在跑)。起止各一条,带上子会话标识便于对到那个窗口
        long startedAt = Environment.TickCount64;
        Log.Debug($"Sub-agent turn started: session={session.SessionId} title=\"{session.Title}\"");
        // 嵌套审批的回应口:先问派活者那一轮,接不住时登记到子会话等用户去那边点选(见 NestedApprovalResolver)
        // 派活者那一轮已经结束(工具当场返回了),它的回应口恒定接不住,不再尝试——直接登记到子会话。
        // 于是那条「有审批在等你」的提示是**承重**的:5 分钟没人点就按拒绝收口(见 ADR 0025)
        //
        // 完全自动档是个例外:卡只能弹在子会话窗口,盯着主会话的用户看不见,问了也白问——
        // 5 分钟一到按拒绝收口、整轮白跑(实机:派到工作区外的活全灭)。有人看着时直接放行,
        // 无人值守仍拒绝(没人看着时静默改盘比停下来更糟)。放行要认账:理由送给模型、
        // 警告记进日志、路径点名进报告,三处缺一不可。
        bool fullAuto = ShouldAutoApproveNestedApprovals(attended, session.PermissionModeIndex);
        List<string> autoApprovedCalls = new();
        ApprovalResolver? nested = NestedApprovalResolver.Create(attended,
            session.SessionId, SessionApprovalRegistry.Instance, NestedApprovalTimeout,
            MaxDeniedApprovalRounds, timeoutSource.Token,
            () => BackgroundSubAgentDispatcher.Notifier?.Invoke(
                ESubAgentNotice.ApprovalWaiting, session.SessionId),
            autoApprove: fullAuto ? FullAutoApprovalFor : null,
            onAutoApproved: call =>
            {
                lock (autoApprovedCalls) autoApprovedCalls.Add(NestedApprovalResolver.Describe(call));
            });
        // 派活会话一条都不问（目标模式的自动同意）：子代理同样不问，无人值守时也不再当场拒——
        // 目标模式的活多半是派出去干的，不继承就推不动。放行同样要在报告里点名
        List<string> inheritedApprovedCalls = new();
        string? parentSessionId = session.ParentSessionId;
        UnattendedScope inherited = new(() => string.IsNullOrEmpty(parentSessionId)
            ? null
            : InheritedUnattendedApprovals?.Invoke(parentSessionId));
        ApprovalResolver? resolver = UnattendedApprovals.Prefer(inherited, () => nested, (requests, responses) =>
        {
            lock (inheritedApprovedCalls)
            {
                inheritedApprovedCalls.AddRange(requests.Take(responses.Count).Select(UnattendedApprovals.Describe));
            }
        });

        try
        {
            // 整轮同一实例：租约借出并挂接，Attach/Run/总结共用它——轮次中途的释放只延迟、不换实例
            using ChatSession.RunnerLease lease = await session.AcquireRunnerAsync(timeoutSource.Token)
                .ConfigureAwait(false);
            ICharacterRunner runner = lease.Runner;

            using TurnDriver driver = new(turnSink, new TurnUsageLedger());
            // 退化（复读 / 工具循环）时这一轮流出的正文是重复垃圾，记下起点以便整段丢弃——
            // 不清的话它会混进换路后的结论，一起被交回主代理
            ReportAccumulator.ReportMark mainMark = turnSink.MarkRun();
            // 令牌串的是本次委派自己的超时源。停止走 TurnDriver.CancelSession(子会话标识),
            // 它取消的是 driver 内部那个链接源——所以「有没有被停」只能问 driver,
            // 问我们手里这个令牌永远得到"没有"(见 TurnDriver.WasCancelled)
            await driver.RunAsync(session, runner, new ChatMessage(ChatRole.User, message),
                resolver, timeoutSource.Token, owner: ETurnOwner.Delivery).ConfigureAwait(false);
            // 墙钟超时由 timeoutSource 触发（CancelAfter），TurnDriver 内部把取消的 OCE 吞掉后
            // 正常返回（见 TurnDriver.RunAsync 的 catch），不会走到下面那个 catch——
            // 不在这里补判，超时就会被记成「done」，报告也不带超时说明（实机 1800s 整被掐）。
            // 用户点停止走的是 TurnDriver.CancelSession，取消的是 driver 内部令牌，
            // timeoutSource 一动不动，所以「它已请求取消」只可能是墙钟超时（或外部上游取消，
            // 那属于 stopped 而非 timedOut，见 parentToken）
            (timedOut, stopped) = ResolveOutcome(driver.WasCancelled,
                timeoutSource.IsCancellationRequested, parentToken.IsCancellationRequested);
            bool loopDetected = driver.WasLoopDetected;
            // 主轮退化：它流出的重复正文不是结论，先丢掉，换路报告从干净状态起算
            if (loopDetected) turnSink.DiscardRunText(mainMark);

            // 退化循环:不把整次委派判死,换一条路继续原任务。新 driver 的看门狗从头计数,
            // runner 与 turnSink 沿用同一个——历史是前缀追加,服务端缓存不冷,报告也接着攒。
            // 每轮换路前先丢掉上一轮攒下的重复正文：正文进报告，但重复的那截不能当结论交回主代理。
            // 每轮都先封孤儿:上一轮的调用被退化掐断,不补结果会在严格服务端留 tool_call 孤儿。
            while (loopDetected && loopRecoveries < MaxLoopRecoveries
                   && !stopped && !timeoutSource.IsCancellationRequested)
            {
                loopRecoveries++;
                Log.Warning($"Sub-agent tool loop, rerouting: session={session.SessionId} attempt={loopRecoveries}");
                using TurnDriver retryDriver = new(turnSink, new TurnUsageLedger());
                ReportAccumulator.ReportMark retryMark = turnSink.MarkRun();
                await retryDriver.RunAsync(session, runner,
                        new ChatMessage(ChatRole.User,
                            SubAgentPrompts.BuildContinueAfterLoopPrompt(message)),
                        resolver, timeoutSource.Token, owner: ETurnOwner.Delivery)
                    .ConfigureAwait(false);
                (timedOut, stopped) = ResolveOutcome(retryDriver.WasCancelled,
                    timeoutSource.IsCancellationRequested, parentToken.IsCancellationRequested);
                loopDetected = retryDriver.WasLoopDetected;
                if (loopDetected) turnSink.DiscardRunText(retryMark);
                unansweredClosed += ToolCallCancellation.CloseUnansweredAtTail(session,
                    ToolCallCancellation.ApprovalUnansweredResultText);
            }

            // 兜底网:正常结束时理论上不应再有孤儿(嵌套审批已按拒绝收口),
            // 留着防其他漏网路径。先封再总结:总结那一轮要看到"没跑成",
            // 否则模型会把没干的活写进报告。换路轮封过的要累加,别在这里冲掉
            unansweredClosed += ToolCallCancellation.CloseUnansweredAtTail(session,
                ToolCallCancellation.ApprovalUnansweredResultText);

            // 代码兜底:模型以工具调用结束、之后没产出文本(没写收尾总结)。
            // 提示层硬约束挡住大多数,这里兜漏网的——追加一轮"请总结"让模型补上报告
            // 被停掉时**不追加这一轮**:那是一条自动发给子代理的「请总结」,
            // 用户刚按下停止,紧接着又让它跑一轮,既违背那一下的意思,也会把报告变成一份
            // 看起来完整的总结,主代理更难看出这次委派没干完。
            // 守卫不能只看 timeoutSource:CancelSession 取消的是 driver 内部那个令牌,
            // 这一个一动不动(见 TurnDriver.WasCancelled)
            if (turnSink.Report.NeedsSummary && !stopped && !timeoutSource.Token.IsCancellationRequested)
            {
                usedSummaryRound = true;
                using TurnDriver summaryDriver = new(turnSink, new TurnUsageLedger());
                ReportAccumulator.ReportMark summaryMark = turnSink.MarkRun();
                //总结那一轮也可能被停,别把半截总结当成完整报告
                await summaryDriver.RunAsync(session, runner,
                        new ChatMessage(ChatRole.User, SubAgentPrompts.SummaryPrompt),
                        resolver, timeoutSource.Token, owner: ETurnOwner.Delivery)
                    .ConfigureAwait(false);
                // 总结轮也会复读：那一截重复正文同样不能当结论交回主代理
                if (summaryDriver.WasLoopDetected) turnSink.DiscardRunText(summaryMark);
                stopped |= ResolveOutcome(summaryDriver.WasCancelled,
                    timeoutSource.IsCancellationRequested, parentToken.IsCancellationRequested).Stopped;
                // 总结那一轮也共用同一个超时源：它若撞墙钟同样被 TurnDriver 吞掉正常返回，
                // 补判方式与主轮一致（见上）；timedOut 只能置 true 不能置回 false
                timedOut |= ResolveOutcome(summaryDriver.WasCancelled,
                    timeoutSource.IsCancellationRequested, parentToken.IsCancellationRequested).TimedOut;

                // 总结那一轮同样可能撞上审批未决(同一条断路),再封一次——无孤儿时是空操作
                unansweredClosed += ToolCallCancellation.CloseUnansweredAtTail(session,
                    ToolCallCancellation.ApprovalUnansweredResultText);
            }
        }
        catch (OperationCanceledException) when (!parentToken.IsCancellationRequested)
        {
            // 撞在 TurnDriver 之外的取消(挂接阶段等)。分清是哪一种:只有本次委派自己的
            // 墙钟超时才算超时,否则是外部停止——两者在报告里的措辞完全不同,
            // 混成「超时」会让主代理以为是意外而不是用户的决定
            timedOut = timeoutSource.IsCancellationRequested;
            stopped = !timedOut;
        }
        finally
        {
            // 执行者(含 shell executor)随这次委派释放,不挂到应用退出;
            // 之后用户打开该子会话会重新惰性创建——按同一份持久化身份重建。
            // 但此刻若还有别的轮次在跑(用户直接开的子会话窗口前台轮刚赶上),放了它
            // 前台那一轮就拿到已释放实例——没有别的轮次才释放。
            if (!SessionManager.Instance.Running.IsBusy(session.SessionId))
            {
                await session.DisposeRunnerAsync().ConfigureAwait(false);
            }
        }

        // 不缀 [sub-session: …]:它作为来信正文交回,信头已带署名(SubAgentReportHandoff.BuildText)
        string report = turnSink.Report.Build(timedOut, limit,
            stopped || parentToken.IsCancellationRequested, turnSink.SawUserInterjection);
        // 一句话都没有：这不是「干完了」。上游错误帧/空流会让一轮以「正常收尾」的样子结束，
        // 而派活方拿到空白回执只会当场再发一次——实机连撞三轮、每轮 45 秒。
        // 这里把真相写进报告，并记一次空转：连续几轮都空就刹车（见 TryBuildBlankTurnRefusal）
        if (turnSink.Report.ProducedNothing && !timedOut && !stopped)
        {
            int streak = RecordBlankTurn(session.SessionId);
            Log.Warning($"Sub-agent produced no text at all: session={session.SessionId} streak={streak}");
            report += "\n（注：他这一轮一个字的正文都没有产出——不是「做完了」，是这一轮没有结果。"
                      + "多半是上游在流里回了错误帧或连接中途断了；别把空白当成结论。"
                      + "真要接着试，就在消息里明确要求他「这一轮必须给出文字结论」。"
                      + "连撞几轮都空白时该换一条路，而不是原地重发。）";
        }
        else if (!timedOut && !stopped)
        {
            ClearBlankTurn(session.SessionId);
        }
        if (loopRecoveries > 0)
        {
            // 报告有两种来源:最后一次工具调用之后的正文(正常结论),或全程旁白兜底(Build 里那段
            // 「没写出最终答案就停了」)。换路耗尽又没总结成功时落到后者——得说清任务没做完,
            // 不能让主代理把"我接下来去查 X"的过程话当成换路后的结论。
            bool hasConclusion = turnSink.Report.HasConclusion;
            string core = hasConclusion
                ? "换路前的重复过程不算结论，以他最后给出的正文为准。"
                : "他换路后仍没能给出收尾结论，上面若有正文只是过程旁白——任务未完成，需要你接手。";
            // 总结轮也可能没写出正文。只有真有结论时才说「由总结轮补出」，
            // 否则「任务未完成」与「结论已补出」会在同一句里自相矛盾
            string summaryNote = usedSummaryRound
                ? hasConclusion ? "结论由追加的「请总结」轮补出。" : "追加的「请总结」轮同样没写出结论。"
                : "";
            report += $"\n（注：这一轮里他的输出陷入重复（反复生成同样的文字，或反复调同一把工具）而空转，"
                      + $"系统要求他换路继续，共 {loopRecoveries} 次。"
                      + core + summaryNote + "）";
        }
        else if (usedSummaryRound)
        {
            // 没换路但走了总结轮:报告是模型被要求补写的收尾,不是自然得出的结尾,主代理该知道
            report += "\n（注：他原本以工具调用收尾、没写结论，这份正文是系统追加一轮「请总结」让他补的。）";
        }
        // 派活方中途插过话:报告里可能答了原任务之外的东西,主代理该知道这份结论不全是它要的。
        // 与用户插话分开交代——两者来源不同,混成一句会让主代理误判是谁改了方向。
        if (turnSink.SawParentInterjection)
        {
            report += "\n（注：你在他干活时又给他发过消息，"
                      + "所以这份回复可能超出了你最初那条消息的内容。）";
        }

        if (unansweredClosed > 0)
        {
            // 有调用因审批未决根本没跑成,必须点名——否则主代理会把没干的活当成干完了
            report += $"\n（注：他的 {unansweredClosed} 条工具调用从未执行——"
                      + "审批在其停止前未被响应。"
                      + "那部分工作没有完成。）";
        }

        if (autoApprovedCalls.Count > 0)
        {
            // 完全自动档下放行的那些:放行即落子,主代理(和用户)必须知道动了界外的哪几处。
            // 只点名前几个——一轮写几十个文件时全列出来等于把报告撑成清单。
            string[] shown;
            lock (autoApprovedCalls) shown = autoApprovedCalls.Distinct().Take(5).ToArray();
            string more = autoApprovedCalls.Count > shown.Length ? "，…" : string.Empty;
            report += $"\n（注：{autoApprovedCalls.Count} 个通常需要审批的动作"
                      + "因你的会话运行在 FullAuto 模式而被自动放行："
                      + string.Join("; ", shown) + more + "。）";
        }

        if (inheritedApprovedCalls.Count > 0)
        {
            string[] shown;
            lock (inheritedApprovedCalls) shown = inheritedApprovedCalls.Distinct().Take(5).ToArray();
            string more = inheritedApprovedCalls.Count > shown.Length ? "，…" : string.Empty;
            report += $"\n（注：{inheritedApprovedCalls.Count} 个通常需要审批的动作"
                      + "因你的会话开着目标模式的「自动同意审批」而被自动放行："
                      + string.Join("; ", shown) + more + "。）";
        }

        string outcome = timedOut ? "timed out" : stopped || parentToken.IsCancellationRequested ? "stopped" : "done";
        Log.Debug($"Sub-agent turn {outcome}: session={session.SessionId} "
                  + $"elapsed={(Environment.TickCount64 - startedAt) / 1000}s report={report.Length} chars");
        return report;
    }

    /// <summary>
    /// 这次委派该用哪个模型，<b>在派活时刻定死并钉在子会话上</b>（会话覆写）。
    ///
    /// 钉住而不是每次请求现解析，换来两件事：界面显示的模型与实际问话的那个由构造保证一致
    /// （从前装配有自己一条解析链，界面另有一条，两边对不上就是截图里那个"模型显示不对"）；
    /// 以及一个子会话的模型在它整个生命里稳定，用户中途换全局模型不会让续跑换一个脑子。
    ///
    /// 配置的模型拉不起来时返回 null（跟随派活者/全局）——<b>绝不把一个永远不会就绪的模型
    /// 钉上去</b>，那会让惰性客户端死等，表现是 "Model is not running"。
    /// 本地模型无法热切换，于是天然落进这一支。
    ///
    /// 没点名时走的是一档的候选名单，<b>优先挑空闲的，全忙才依次取</b>（ADR 0111 及其忙闲修订）：
    /// 同时派出的几个子代理不该全挤在同一个模型上排队。取用细节在 <see cref="SubAgentModelRotation"/>。
    /// </summary>
    /// <param name="profile">子代理档</param>
    /// <param name="requested">派活方这一趟点名的模型；空则用设置页配的那档默认</param>
    /// <returns>钉在子会话上的模型名，以及要随回执交代的那句话</returns>
    internal static ModelChoice ResolveSubAgentModelName(SubAgentProfile profile, string? requested = null) =>
        SubAgentModelChooser.Pick(profile, requested, AgentSettingConfig.Current,
            LlmModelPinProbe.Instance, SessionModelBusyProbe.Instance);

    /// <summary>
    /// 匿名委派用哪张身份卡。
    ///
    /// 委派的四档各一张（脑经 BrainTool 另建，取基座卡）：通用档用用户指定的默认卡
    /// （未指定则为匿名基座卡）；探索档沿用「探索子代理」那张内置卡
    /// （名字带 Legacy 但现在是活档）、评审档用「评审子代理」、设计档用「设计子代理」——
    /// 各档身份卡分开，署名上能看出这次派的是谁。
    ///
    /// 判定本身收在 <see cref="SubAgentDefaultCharacter"/>：装配侧按同一处取人格，
    /// 若两边各读一次配置，就会出现「窗口显示 A、实跑人格 B」。
    /// </summary>
    private static string AnonymousCharacterOf(ESubAgentType type) => SubAgentDefaultCharacter.IdentityIdOf(type);

    /// <summary>子会话标题:有主题用主题,否则取任务首行,都截 40 字。标题纯显示、落盘、改不了名</summary>
    internal static string BuildTitle(string task, string? topic = null) =>
        Clip(string.IsNullOrWhiteSpace(topic) ? task.Trim().Split('\n', 2)[0].Trim() : topic);

    /// <summary>
    /// 截到 <see cref="MaxLabelLength"/> 字以内（含省略号）。拉丁文字退到词边界再截，不切半个词——
    /// 截出来的会当成名字署在回信上（实测「senior open-source docs/community mainta」）；中文没有词边界，照字截
    /// </summary>
    internal static string Clip(string text)
    {
        if (text.Length <= MaxLabelLength) return text;

        string head = text[..(MaxLabelLength - 1)];
        int boundary = head.LastIndexOfAny([' ', '/']);
        if (char.IsLetterOrDigit(text[MaxLabelLength - 1]) && boundary >= MaxLabelLength / 2) head = head[..boundary];
        return head.TrimEnd(' ', ',', '，', '/', '、') + "…";
    }

    /// <summary>主题清洗:trim、剥掉换行与反引号(防注入工具名)、截到 <see cref="MaxLabelLength"/> 字。返回 null 表示未设定</summary>
    private static string? NormalizeTopic(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic)) return null;
        StringBuilder sb = new(topic.Length);
        foreach (char c in topic.Trim())
        {
            if (c is '\r' or '\n' or '`') continue;
            sb.Append(c);
        }

        string result = sb.ToString().Trim();
        return result.Length == 0 ? null : Clip(result);
    }

    /// <summary>
    /// 从子代理的内容流里提取报告。
    ///
    /// 报告 = <b>最后一次工具调用之后</b>的正文,而非全程正文拼接。
    /// 框架默认工作循环明确要求 agent "explain what you learned and what you are going to do next
    /// between tool calls",于是全程正文里绝大部分是"我接下来去看 X"这类旁白。
    /// 把它们拼起来交给主代理有两个坏处:等于把子代理的思考过程塞回主上下文
    /// (正是委派要避免的那件事);旁白里的中间猜测常与最终结论相反,读起来自相矛盾。
    ///
    /// 抽成独立类型是为了能不起模型地单测——这段取舍不写测试就会在下次重构里被"顺手简化"掉。
    /// </summary>
    public sealed class ReportAccumulator
    {
        private readonly StringBuilder _report = new(); //最后一次工具调用之后的正文
        private readonly StringBuilder _allText = new(); //全程正文,仅在报告为空时兜底
        private bool _hadToolCall; //是否出现过至少一次工具调用

        /// <summary>
        /// 某一刻的累加位置。存的是<b>文本本身</b>而不是长度：一次调用里出现工具调用时
        /// <see cref="_report"/> 会被清空，按长度回退会拿空白字符把差额补齐，
        /// 反而把报告写坏
        /// </summary>
        /// <param name="Report">当时的报告正文</param>
        /// <param name="AllText">当时的全程正文</param>
        /// <param name="HadToolCall">当时是否已经出现过工具调用</param>
        public readonly record struct ReportMark(string Report, string AllText, bool HadToolCall);

        /// <summary>记下此刻的累加位置（整段重发时退回这里）</summary>
        /// <returns>可交给 <see cref="RollbackTo"/> 的位置</returns>
        public ReportMark Mark() => new(_report.ToString(), _allText.ToString(), _hadToolCall);

        /// <summary>
        /// 退回某个位置。整段重发时用：失败那一发写进来的旁白与正文都要丢掉，
        /// 否则同一段话会在报告里出现两遍
        /// </summary>
        /// <param name="mark">先前用 <see cref="Mark"/> 记下的位置</param>
        public void RollbackTo(ReportMark mark)
        {
            _report.Clear().Append(mark.Report);
            _allText.Clear().Append(mark.AllText);
            _hadToolCall = mark.HadToolCall;
        }

        /// <summary>
        /// 喂入一段内容
        /// </summary>
        /// <param name="content">来自子代理内容流的一段</param>
        public void Add(AIContent content)
        {
            switch (content)
            {
                case FunctionCallContent:
                    // 到此为止的正文都是"我接下来要查什么"的旁白,不是报告
                    _report.Clear();
                    _hadToolCall = true;
                    break;
                // 只取正文:思考段属过程,永不进主代理的上下文
                case TextContent { Text.Length: > 0 } text:
                    _report.Append(text.Text);
                    _allText.Append(text.Text);
                    break;
            }
        }

        /// <summary>
        /// 是否有旁白但缺少收尾总结——模型以工具调用结束、之后没产出文本。
        /// 用于代码兜底:追加一轮"请总结"让模型补上报告。
        /// </summary>
        public bool NeedsSummary => _hadToolCall && _report.Length == 0 && _allText.Length > 0;

        /// <summary>
        /// 报告里是不是真的有结论正文（最后一次工具调用之后写的），而不只是过程旁白兜底。
        /// 换路/总结的说明据此区分「任务完成」与「没做完只留了旁白」。
        /// </summary>
        public bool HasConclusion => _report.Length > 0;

        /// <summary>
        /// 这一轮<b>一个字的正文都没有</b>（思考段不算），且没有工具调用。工具调用本身算产出，
        /// 判据留给调用方决定怎么说——全无产出要么是上游故障，要么是模型空转，都不该被当成「干完了」。
        /// </summary>
        public bool ProducedNothing => !_hadToolCall && _report.Length == 0 && _allText.Length == 0;

        /// <summary>
        /// 生成交给主代理的报告
        /// </summary>
        /// <param name="timedOut">本次运行是否因超时被掐断</param>
        /// <returns>报告文本</returns>
        public string Build(bool timedOut) => Build(timedOut, Timeout, false, false);

        /// <summary>
        /// 生成交给主代理的报告
        /// </summary>
        /// <param name="timedOut">是否因超时被掐断</param>
        /// <param name="limit">本次适用的墙钟上限(交互与无人值守分档)</param>
        /// <param name="stoppedByUser">是否被用户中止</param>
        /// <param name="userInterjected">过程中用户是否插过话</param>
        /// <returns>报告文本</returns>
        public string Build(bool timedOut, TimeSpan limit, bool stoppedByUser,
            bool userInterjected)
        {
            StringBuilder result = new();
            if (_report.Length > 0)
            {
                result.Append(_report.ToString().Trim());
            }
            else if (_allText.Length > 0)
            {
                // 收尾总结缺失(轮次到顶/超时/被截断):给出全程旁白,但要说清它不是结论,
                // 否则主代理会把中间猜测当成子代理的判断
                result.AppendLine("【他没写出最终答案就停了。"
                                  + "下面是他在过程中的话，不是结论。】");
                result.Append(_allText.ToString().Trim());
            }

            if (result.Length == 0) result.Append("【他什么也没回复。】");

            if (timedOut)
            {
                result.AppendLine();
                result.Append($"【他停住了：撞上 {limit.TotalMinutes:0} 分钟的时间上限。】");
            }

            // 被用户中止与超时是两回事:后者是意外,前者是**用户的决定**。
            // 只说「还能接着跑」不够——实机见过主代理读完就自己重新派了一个,
            // 等于把用户刚按下的停止撤销掉
            if (stoppedByUser)
            {
                result.AppendLine();
                result.Append("【他的回话被用户终止，不是失败。"
                              + "不要转交给别人，也不要自己替他做；"
                              + "告诉用户他被停了，问接下来要做什么。"
                              + "用户要是要求，你可以接着这段对话继续。】");
            }

            // 用户插话改变了这次委派的性质,主代理该知道自己拿到的不全是它自己要的东西
            if (userInterjected)
            {
                result.AppendLine();
                result.Append("【注：用户在他干活时也直接跟他说过话，"
                              + "所以这份回复可能反映了你没给过的方向。】");
            }

            return result.ToString();
        }
    }
}

/// <summary>
/// 名单里的一个子智能体：给模型看的名字、一句用途，以及它是哪个角色。
/// </summary>
/// <param name="Name">子智能体名(模型按这个名字点名)</param>
/// <param name="Description">用途;空描述的子智能体模型无从判断该不该派给它</param>
/// <param name="CharacterId">对应角色标识——子会话据此在重开时装配出同一个子智能体</param>
public sealed record SubAgentChoice(string Name, string Description, string CharacterId);