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
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Execution.Extensions;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Execution.Skills;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 三种装配形态各自的 <see cref="HarnessAgentOptions"/>：纯提示词档、agent 档、子代理。
/// 全是纯函数，不碰单例。
/// </summary>
internal static class AgentOptionsFactory
{
    /// <summary>
    /// 主代理单轮工具往返的数量上限。框架两个默认都是 40——<c>FunctionInvokingChatClient</c> 的
    /// <c>MaximumIterationsPerRequest</c> 与 <c>ToolApprovalAgent</c> 的 <c>MaxAutoApprovalIterations</c>；
    /// 撞上后长轮后半段的工具调用不再自动执行，而是转成审批请求弹卡（实测 66 个工具调用即触发）。
    /// 设成 32768：现实任务不可能撞上（等于去掉数量限制），又保留失控兜底——主代理也跑无人值守
    /// 定时任务，无头 FullAuto 下没有审批拒绝可依赖，不能真设无限。
    /// </summary>
    internal const int MaxIterationsPerRequest = 32768;

    /// <summary>
    /// 三种形态共有的那五项口径，一处定义。
    ///
    /// <c>HarnessInstructions</c> 为空串：整段系统提示由我们自己按顺序拼，
    /// 框架对这一层只做一件事——拼在角色段<b>之前</b>，而人格必须排在最前（ADR 0005）。
    /// 框架自带搜索关闭，由自装配工具替代。压缩按需给（ADR 0006）。遥测不要。
    /// </summary>
    /// <param name="compaction">历史压缩策略；为 null 则关闭压缩</param>
    /// <returns>填好共有项的选项，调用方接着补自己那部分</returns>
    private static HarnessAgentOptions CreateBaseOptions(CompactionStrategy? compaction)
    {
        return new HarnessAgentOptions
        {
            HarnessInstructions = string.Empty,
            DisableWebSearch = true,
            DisableCompaction = compaction == null,
            CompactionStrategy = compaction,
            DisableOpenTelemetry = true,
        };
    }

    /// <summary>
    /// 关掉框架的全部有状态能力。扮演档与子代理共用：前者要的是零注入，
    /// 后者是一次性的纯工具循环，两者都不该有 todo / mode / 技能 / 文件记忆。
    /// agent 档不走这里——它那几项按角色的能力配置逐项决定。
    /// </summary>
    /// <param name="options">待关闭的选项</param>
    /// <returns>同一个选项对象，便于串写</returns>
    private static HarnessAgentOptions DisableStatefulProviders(HarnessAgentOptions options)
    {
        options.DisableFileMemory = true;
        options.DisableTodoProvider = true;
        options.DisableAgentModeProvider = true;
        options.DisableAgentSkillsProvider = true;
        return options;
    }

    /// <summary>
    /// 子代理的选项底子：与扮演档同样是「基本口径 + 框架有状态能力全关」。
    /// 两者形态迥异却共享这个底子，因为它们是同一种东西——不带框架附加状态的一次性调用。
    /// </summary>
    /// <param name="compaction">历史压缩策略</param>
    /// <returns>填好共有项的选项</returns>
    internal static HarnessAgentOptions CreateSubAgentBaseOptions(CompactionStrategy? compaction)
    {
        return DisableStatefulProviders(CreateBaseOptions(compaction));
    }

    // [MFA绕坑] 绕:框架默认向系统提示注入自身内容 因:无"纯透传"档,只能逐项 Disable 删除条件:框架提供 passthrough 模式
    /// <summary>
    /// 普通角色的纯提示词选项(纯函数,不碰单例)。不变量:框架侧一律关闭、HarnessInstructions 为空——
    /// 任何一项漏关都会向角色扮演的上下文里注入内容,该不变量由测试钉住。
    /// </summary>
    /// <param name="character">角色</param>
    /// <param name="history">历史提供器</param>
    /// <param name="contextProviders">上下文提供器</param>
    /// <param name="chatOptions">对话选项(含角色系统提示,工具应为空)</param>
    /// <returns>框架选项</returns>
    internal static HarnessAgentOptions BuildPromptOnlyOptions(CharacterData character,
        ChatHistoryProvider history, List<AIContextProvider> contextProviders, ChatOptions chatOptions,
        CompactionStrategy? compaction = null)
    {
        // 「零注入」不变量的唯一例外是压缩:它只做排除与工具结果折叠,不向上下文添加任何内容,
        // 而扮演档的长对话同样会溢出——它没有工具调用,这里等价于纯截断(ADR 0006)
        HarnessAgentOptions options = DisableStatefulProviders(CreateBaseOptions(compaction));
        options.Name = SanitizeAgentName(character.CharacterName, character.CharacterId);
        options.Description = character.Description;
        options.ChatHistoryProvider = history;
        options.DisableToolAutoApproval = true; //扮演档没有工具,连审批中间件都不必挂
        options.AIContextProviders = contextProviders;
        options.ChatOptions = chatOptions;
        return options;
    }

    /// <summary>
    /// agent 档选项(纯函数,不碰单例)。<b>整段系统提示由本方法按固定顺序拼</b>：
    /// 基座 → 角色人格 → 用户卡 → 对话模板 → 工具纪律与工作目录 → 工作区规矩 → 人格 coda(末尾回锚)。
    ///
    /// 因此 <c>HarnessInstructions</c> 一律为空串：框架对它只做一件事——拼在角色段<b>之前</b>，
    /// 而人格该排在最前(见 ADR 0005)。框架自带的搜索/文件访问关闭,由自装配工具替代。
    /// </summary>
    /// <param name="plan">装配计划（角色、能力、工作目录、工作区规矩、技能源等已解析完毕）</param>
    /// <param name="history">历史提供器</param>
    /// <param name="contextProviders">上下文提供器</param>
    /// <param name="chatOptions">对话选项(含角色系统提示与已装配工具集,shell 工具已在其中)</param>
    /// <param name="promptSegments">拼接现场登记的分段清单，交给句柄供能力面板按段报占用</param>
    /// <returns>框架选项</returns>
    internal static HarnessAgentOptions BuildAgentOptions(AgentAssemblyPlan plan,
        ChatHistoryProvider history, List<AIContextProvider> contextProviders, ChatOptions chatOptions,
        string shellBinary, out IReadOnlyList<AgentPromptSegment> promptSegments)
    {
        CharacterData character = plan.Character;
        AgentToolConfig config = plan.Config;
        chatOptions.Instructions = AgentInstructionsComposer.Compose(chatOptions.Instructions,
            plan.Profile.GroupScene, plan.Profile.AvatarDuties, config,
            plan.WorkingDirectory, plan.WorkspaceInstructions,
            ExtensionRoster.Section(config, AgentToolScopes.ScopeOf(plan.Profile)),
            shellBinary, plan.PythonInterpreterPath, plan.OutputRoomDirectory, plan.MemoryDirectory,
            plan.WorktreesRoot,
            character.GetPersonaCoda(), out promptSegments);

        // 历史预算不再由我们裁剪,改由框架在环压缩按当前模型的上下文动态开窗(ADR 0006)
        HarnessAgentOptions options = CreateBaseOptions(plan.Compaction);
        options.Name = SanitizeAgentName(character.CharacterName, character.CharacterId);
        options.Description = character.Description;
        options.ChatHistoryProvider = history;
        // 与另两种形态不同:这几项按角色的能力配置逐项决定,故不走 DisableStatefulProviders
        options.DisableTodoProvider = !config.EnableTodoList;
        options.DisableAgentModeProvider = !config.EnableAgentMode;
        // 框架文件记忆已整体移除(ADR 0028):agent 档也要显式禁用,框架才不会因任何
        // 默认行为挂上 file_memory_* 工具与 ## File Based Memory 段
        options.DisableFileMemory = true;
        // 1.16:框架文件工具只随 FileAccessStore 出现;shell 改为普通工具挂在 ChatOptions.Tools
        options.FileAccessStore = null;
        options.AgentSkillsSource = plan.SkillsSource;
        // 技能模型可见性的全局总闸(ADR 0003 例外):关掉后框架 provider 不挂,
        // 清单与 load_skill 等三个工具一起消失;自建同名 load_skill 顶上(见
        // AgentAssembler.BuildTools),点名调用不依赖这一路
        options.DisableAgentSkillsProvider = plan.DisableSkillsProvider;
        options.AIContextProviders = contextProviders;
        // 长轮后半段不弹卡:框架默认 40 次工具往返后剩余调用转成审批请求交给界面
        options.MaximumIterationsPerRequest = MaxIterationsPerRequest;
        options.ToolApprovalAgentOptions = new ToolApprovalAgentOptions
        {
            AutoApprovalRules = ApprovalModeMapper.BuildRules(
                plan.Profile.PermissionModeSource ?? (() => plan.Profile.PermissionMode),
                plan.WorkingDirectory, plan.Profile.PreAuthorizedShellPatterns,
                plan.Profile.SessionShellApprovalSource,
                // 会话自己的产出房间视为界内:测试脚本与中间文件有地方去,就不必为它们弹审批
                AgentOutputLayout.GetRoomAbsolutePath(plan.Profile.OutputFolderName),
                // 记忆目录:任何权限档可写(ADR 0028)。范围只认 Memory/ 这一格,与房间豁免互不重叠
                plan.MemoryDirectory,
                plan.Profile.SessionExtensionApprovalSource,
                plan.Profile.SessionWorktreeRootsSource,
                plan.WorktreesRoot,
                // 没人在场（定时运行、它派出的子代理、群离席）：「只认扩展不再询问」那一档直接拒
                unattendedSource: plan.Profile.UnattendedSource,
                // 有效工作目录与登记守卫分开：切到 worktree 后界内收窄到那棵树，
                // 登记时记的主工作区仍用于校验根外登记的归属
                effectiveWorkspaceRootSource: plan.EffectiveWorkingDirectory,
                grantWorkspaceRoot: plan.Profile.WorkspacePath),
            // 自动放行链同口径:默认 40 次后不再自动放行、剩余请求弹卡
            MaxAutoApprovalIterations = MaxIterationsPerRequest,
        };
        options.ChatOptions = chatOptions;
        return options;
    }


    internal static string SanitizeAgentName(string displayName, string fallback)
    {
        string name = new(displayName.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(name) ? fallback : name;
    }
}
