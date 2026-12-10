/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using UiharuMind.Core.AI.Chat;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 子代理派活时「这个模型此刻忙不忙」的判据。抽成接口是为了让挑选规则可测——
/// 生产实现去读运行会话表，测试注入一个假表。
/// </summary>
internal interface ISubAgentModelBusyProbe
{
    /// <summary>当前被会话占用（在跑、待审批、或已派出未交回）的模型名快照</summary>
    IReadOnlySet<string> BusyModels();
}

/// <summary>
/// 生产判据：正在跑的会话，加上已派出但还没交回的子会话，各按元数据反查它钉住的模型。
/// </summary>
/// <remarks>
/// 只看 <c>ActiveSessions</c> 会漏掉刚派出的子会话：<c>Dispatch</c> 时 <c>AddPendingTurn</c> 同步登记，
/// 但 <c>BeginRun</c> 在 <c>Task.Run</c> 里异步发生，这中间它不在运行表里，模型名却已经钉死。
/// 漏掉它，空闲优先就会跳过正在忙的游标起点、又落到这个刚派出的模型上，连派几个照样堆一处——
/// 游标推进被空闲优先抵消。<c>BackgroundReportPending</c> 在派活时同步置位、交回时才清，
/// 正好覆盖这段窗口（ADR 0114）。<c>AwaitingApproval</c> 算忙：它占着执行者、暂时接不了新活。
/// </remarks>
internal sealed class SessionModelBusyProbe : ISubAgentModelBusyProbe
{
    /// <summary>单例：无状态，每次调用现取快照</summary>
    public static SessionModelBusyProbe Instance { get; } = new();

    /// <summary>此刻有轮次占用（在跑、待审批、或已派出未交回）的模型名快照</summary>
    public IReadOnlySet<string> BusyModels()
    {
        HashSet<string> busy = [];
        foreach (KeyValuePair<string, ESessionRunState> active in SessionManager.Instance.Running.ActiveSessions())
        {
            AddModel(busy, active.Key);
        }

        // 已派出未交回的子会话：Dispatch 时同步置位，覆盖 BeginRun 之前的窗口。
        // 谓词在锁内跑、只读元数据不加载会话本体，比全量 Load 轻得多。
        foreach (ChatSessionMeta meta in SessionManager.Instance.FindSessions(x => x.BackgroundReportPending))
        {
            if (!string.IsNullOrWhiteSpace(meta.SessionModelName)) busy.Add(meta.SessionModelName);
        }

        return busy;
    }

    private static void AddModel(HashSet<string> busy, string sessionId)
    {
        string? model = SessionManager.Instance.GetMeta(sessionId)?.SessionModelName;
        if (!string.IsNullOrWhiteSpace(model)) busy.Add(model);
    }
}
