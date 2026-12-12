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
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Audio;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Conversation.Turn;

/// <summary>
/// 视图挂在会话上要接的几路回调。视图构造时建一份，每次挂会话都用它
/// </summary>
/// <param name="ResolveApprovals">后台子代理跑完起的唤醒轮，审批只有本壳接得住（见 <see cref="WakeApprovalHosts"/>）。
/// 只管用户点选：无人值守的判据由唤醒轮自己那一轮的通道定</param>
/// <param name="ApprovalsSettled">唤醒轮用自己的通道判了无人值守的审批，卡片仍要在这里就地收掉；null 不收</param>
/// <param name="HistoryAppended">历史被追加了（参数是新增段起点）；可能来自后台线程</param>
/// <param name="HistoryReplaced">历史里某一条被别处原地换掉了；可能来自后台线程</param>
/// <param name="TurnEnded">观察的那一轮结束了</param>
/// <param name="LiveSink">实时内容流的落点</param>
/// <param name="LiveIdentity">落点的身份：自己驱动时按它去重，不会渲染两遍</param>
/// <param name="SpeechRequested">智能体要开口（Speak 工具）；来自工具线程。null 不接</param>
public sealed record SessionSignalHandlers(
    ApprovalResolver ResolveApprovals,
    Action<int> HistoryAppended,
    Action<int, ChatMessage> HistoryReplaced,
    Action TurnEnded,
    ITurnSink LiveSink,
    object LiveIdentity,
    Func<SpeechRequest, Task<bool>>? SpeechRequested = null,
    Action<IReadOnlyList<ToolApprovalRequestContent>, IReadOnlyList<ChatMessage>>? ApprovalsSettled = null);

/// <summary>
/// 视图挂在一个会话上的全部信号：钉住历史、唤醒轮审批、历史追加与替换、实时内容流与轮末。
///
/// 会话比视图活得久，挂了必摘——不摘就是一路泄漏到已销毁的视图上，换会话时还会串台。
/// 一个实例只管一个会话，<see cref="Dispose"/> 一次全部摘掉。
/// </summary>
public sealed class SessionSignalSubscription : IDisposable
{
    private readonly ChatSession _session;
    private readonly SessionSignalHandlers _handlers;
    private readonly IDisposable _pin;
    private readonly IDisposable _liveObservation;
    private bool _disposed;

    /// <summary>挂的是哪个会话本体。视图据此判断要不要重挂：同一个会话标识可以有两个本体</summary>
    internal ChatSession Session => _session;

    /// <summary>
    /// 挂上全部信号
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="handlers">回调</param>
    public SessionSignalSubscription(ChatSession session, SessionSignalHandlers handlers)
    {
        _session = session;
        _handlers = handlers;
        // 钉住它的历史:每个气泡都指着历史里的某一条消息实例,历史被卸掉重载之后
        // 那些引用全部认不回来,编辑/删除/分叉/重试会静默失效(见 SessionResidencyPolicy)
        _pin = SessionManager.Instance.Pin(session.SessionId);
        // 本体身份进日志:界面的两条上屏通道(历史追加、内容流观察)都挂在这个实例上,
        // 一旦它与「正在跑的那一轮用的那个」不是同一个,两条会同时哑掉、界面要等轮末对账才动。
        // 光看会话标识分不出这件事(同一个 id 可以有两个本体),所以记实例身份
        Log.Debug($"Session signals attached: session={session.SessionId} "
                  + $"instance={RuntimeHelpers.GetHashCode(session)}");
        WakeApprovalHosts.Register(session.SessionId, handlers.ResolveApprovals);
        if (handlers.ApprovalsSettled != null) WakeApprovalHosts.RegisterSettled(session.SessionId, handlers.ApprovalsSettled);
        session.HistoryAppended += OnHistoryAppended;
        session.HistoryMessageReplaced += handlers.HistoryReplaced;
        // 这一轮跑到一半才挂上来也补得齐(尚未落盘的那一段会当场补发)
        _liveObservation = session.LiveTurn.Observe(handlers.LiveSink, handlers.LiveIdentity);
        session.LiveTurn.TurnEnded += handlers.TurnEnded;
        if (handlers.SpeechRequested != null) session.SpeechRequested += handlers.SpeechRequested;
    }

    /// <summary>
    /// 历史被追加了。顺手核一次本体身份：<b>这个信号必须由「正在被写的那一份」发出来</b>。
    ///
    /// 同一个会话标识可以有两个本体（被盘上新读的顶替、或两个壳各持一份）。挂错了那一份的话，
    /// 历史追加与内容流观察会<b>同时</b>哑掉，而轮末对账走的是 <c>GetLoaded</c>、照样能补上——
    /// 表现就是「一轮跑十几分钟界面不动，跑完才刷」。这条只在真的挂错时打，平时零噪音
    /// </summary>
    /// <param name="fromIndex">新增段的起始下标</param>
    private void OnHistoryAppended(int fromIndex)
    {
        if (SessionManager.Instance.GetLoaded(_session.SessionId) is { } loaded &&
            !ReferenceEquals(loaded, _session))
        {
            Log.Warning($"History append arrived on a stale session body: session={_session.SessionId} "
                        + $"fired={RuntimeHelpers.GetHashCode(_session)} "
                        + $"loaded={RuntimeHelpers.GetHashCode(loaded)}");
        }

        _handlers.HistoryAppended(fromIndex);
    }

    /// <summary>摘掉全部信号（重复调用无害）</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Log.Debug($"Session signals detached: session={_session.SessionId} "
                  + $"instance={RuntimeHelpers.GetHashCode(_session)}");
        WakeApprovalHosts.Unregister(_session.SessionId, _handlers.ResolveApprovals);
        if (_handlers.ApprovalsSettled != null) WakeApprovalHosts.UnregisterSettled(_session.SessionId, _handlers.ApprovalsSettled);
        _session.HistoryAppended -= OnHistoryAppended;
        _session.HistoryMessageReplaced -= _handlers.HistoryReplaced;
        _session.LiveTurn.TurnEnded -= _handlers.TurnEnded;
        if (_handlers.SpeechRequested != null) _session.SpeechRequested -= _handlers.SpeechRequested;
        _liveObservation.Dispose();
        _pin.Dispose();
    }
}
