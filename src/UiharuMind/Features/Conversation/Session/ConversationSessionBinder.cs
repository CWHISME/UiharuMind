/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Threading.Tasks;
using System.Threading;
using System;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Execution;

namespace UiharuMind.Features.Conversation.Session;

/// <summary>
/// 会话本体与执行者的挂接：建会话、装载会话、把界面当前的工作目录与权限档送进去。
///
/// 刻意<b>只管会话与执行者，不碰任何界面状态</b>——标题、当前角色、记忆库面板、
/// 属性变更通知全都留在视图模型里。所以这里的方法一律「参数进、会话出」，
/// 唯一的对外回调是执行者的忙碌态上报。
/// </summary>
public sealed class ConversationSessionBinder
{
    private const int TitleMaxLength = 30; //取自首句的标题长度上限

    private readonly Action _onBusyChanged;

    /// <param name="onBusyChanged">执行者忙碌态变化(整理交接文档等具名等待)</param>
    public ConversationSessionBinder(Action onBusyChanged)
    {
        _onBusyChanged = onBusyChanged;
    }

    /// <summary>
    /// 新建会话并挂接其执行者。标题取自首句，<b>描述显式清空</b>——
    /// 标题已经取自这句话了，再存一份只会让列表副行重复显示同一句；
    /// 而且必须显式写，<see cref="ChatSession.Description"/> 的默认值是字面量 "Empty"，
    /// 省着不写会让副行显示这四个字母。
    /// </summary>
    /// <param name="character">会话角色</param>
    /// <param name="titleSeed">用来取标题的原文</param>
    /// <param name="workspacePath">界面当前的工作目录</param>
    /// <param name="permissionModeIndex">界面当前的权限档</param>
    /// <param name="cancellationToken">取消标记</param>
    /// <param name="sessionModelName">空态草稿的覆写模型名；为空即默认跟随全局</param>
    /// <param name="isAgentForm">会话形态（ADR 0050）：agent 卡开成普通对话时传 false，
    /// 走 prompt-only 管线、不绑工作区；传 true 则装配 agent 那一套</param>
    /// <returns>已挂接的会话本体</returns>
    public async Task<ChatSession> CreateAsync(CharacterData character, string titleSeed,
        string? workspacePath, int permissionModeIndex, CancellationToken cancellationToken,
        string? sessionModelName = null, bool isAgentForm = true, string? greeting = null)
    {
        ChatSession created = new()
        {
            CharacterId = character.CharacterId,
            Title = TitleFrom(titleSeed),
            Description = string.Empty,
            IsAgentForm = isAgentForm,
            WorkspacePath = workspacePath,
            PermissionModeIndex = permissionModeIndex,
            SessionModelName = sessionModelName,
        };
        // 懒建补开场白：与急建（带角色构造）同一语义——普通对话形态且有 FirstGreeting 就作为旁白
        // 写进历史，否则首轮发送建出的会话没有开场白、模型第一轮会自我重介绍（见 ADR 0016）。
        // agent 形态不发开场白（ADR 0043 决策 2）：编辑页连字段都藏了，创建入口也要同口径
        if (!isAgentForm && !string.IsNullOrEmpty(greeting ?? character.FirstGreeting)) created.AddNarration(character, greeting);
        SessionManager.Instance.Add(created);
        ICharacterRunner runner = created.Runner;
        WatchBusy(runner); //必须在 AttachAsync 之前,装配就在它里面
        await runner.AttachAsync(created, cancellationToken);
        return created;
    }

    /// <summary>
    /// 加载会话本体并挂接其执行者。工作目录与权限档取自界面当前值，
    /// 变化时由执行者内部按装配指纹重建并迁移框架附加状态。
    /// </summary>
    /// <param name="meta">会话元数据</param>
    /// <param name="workspacePath">界面当前的工作目录</param>
    /// <param name="permissionModeIndex">界面当前的权限档</param>
    /// <param name="cancellationToken">取消标记</param>
    /// <returns>会话本体；文件缺失或损坏为 null</returns>
    public async Task<ChatSession?> AttachAsync(ChatSessionMeta meta, string? workspacePath,
        int permissionModeIndex, CancellationToken cancellationToken)
    {
        ChatSession? session = SessionManager.Instance.Load(meta.SessionId);
        if (session == null) return null;

        // 群成员的工作区与权限档跟群走、装配时现取（GroupChatSessions.WorkspaceOf / PermissionOf），不认界面上这一份
        if (!session.IsGroupMember)
        {
            session.WorkspacePath = workspacePath;
            session.PermissionModeIndex = permissionModeIndex;
        }
        // 回调要在 AttachAsync **之前**挂上:装配就发生在它里面,挂在后面的话第一次等待一声不响
        ICharacterRunner runner = session.Runner;
        WatchBusy(runner);
        await runner.AttachAsync(session, cancellationToken);
        return session;
    }

    /// <summary>
    /// 把界面上改动的工作目录与权限档写回会话本体
    /// </summary>
    /// <param name="meta">会话元数据(已带上界面的新值)</param>
    public static void PersistSettings(ChatSessionMeta meta)
    {
        ChatSession? session = SessionManager.Instance.Load(meta.SessionId);
        if (session == null) return;
        if (!session.IsGroupMember) //成员跟群走，不存副本
        {
            // 换绑工作目录：旧仓库的 worktree 登记一并清掉，免得跨项目继续免审批
            bool workspaceChanged = !string.Equals(session.WorkspacePath, meta.WorkspacePath,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            session.WorkspacePath = meta.WorkspacePath;
            session.PermissionModeIndex = meta.PermissionModeIndex;
            if (workspaceChanged) session.ClearSessionApprovedWorktreeRoots();
        }
        session.SessionModelName = meta.SessionModelName;
        session.SaveMeta(); //只动头字段,不必重写整份历史
        // 群改了权限档：成员现取，正在跑的那一轮下一条调用就按新档审批；只需让打开着的成员窗口刷新显示
        GroupChatSessions.NotifyPermissionChanged(session);
    }

    /// <summary>
    /// 接上执行者的忙碌态上报。赋值而非累加订阅：一个会话一个执行者、一个视图，
    /// 重复挂接只会覆盖成同一个回调，不会攒出多份。
    /// </summary>
    /// <param name="runner">本会话的执行者</param>
    private void WatchBusy(ICharacterRunner runner)
    {
        runner.BusyChanged = _onBusyChanged;
    }

    private static string TitleFrom(string seed) =>
        seed.Length > TitleMaxLength ? seed[..TitleMaxLength] + "…" : seed;
}
