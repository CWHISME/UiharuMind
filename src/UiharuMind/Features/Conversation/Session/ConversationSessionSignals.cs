/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Session;

/// <summary>
/// 视图挂在当前会话上的那套信号，以及「挂的是哪一份本体」这件事本身。
///
/// 抽出来不只是为了不再往视图模型那座两千四百行的山上堆东西：订阅本来就是一台小状态机
/// ——先摘再挂、按本体实例校验、弃用之后不许复活，而它从前散在视图模型的三处调用点上。
/// 少一处就是「界面上什么都不动」：新建出来的会话与切回的缓存实例那两条路正是这样漏的
/// （实机：子代理交回的报告早已落盘，主代理界面一直不动）。
///
/// 收成一个类之后它自成一个可测的单位——不必建视图模型、不必建窗口，一条
/// <see cref="ChatSession"/> 就能把「挂上 / 已经是它 / 换了一份 / 弃用后不许复活」全测掉。
/// </summary>
public sealed class ConversationSessionSignals : IDisposable
{
    private readonly SessionSignalHandlers _handlers;
    private SessionSignalSubscription? _current; //当前挂着的那一份
    private bool _disposed;

    /// <param name="handlers">挂上之后要接的那几路回调</param>
    public ConversationSessionSignals(SessionSignalHandlers handlers)
    {
        _handlers = handlers;
    }

    /// <summary>当前挂着的会话本体；没挂为 null</summary>
    public ChatSession? Session => _current?.Session;

    /// <summary>挂上这一份（先摘再挂，不攒订阅）</summary>
    /// <param name="session">会话本体</param>
    public void Attach(ChatSession session)
    {
        if (_disposed) return;

        Detach();
        _current = new SessionSignalSubscription(session, _handlers);
    }

    /// <summary>
    /// 确保挂着的就是这一份。已经是它则什么都不做——重挂会重新 Pin、重新登记审批宿主，
    /// 而这条路每次上屏都会走一遍。
    /// </summary>
    /// <param name="session">当前会话本体；null（空态、会话已被删除）什么都不做</param>
    /// <returns>真的换了一份返回 true；已经是它、或者已经弃用则为 false</returns>
    public bool Ensure(ChatSession? session)
    {
        if (_disposed || session == null) return false;
        if (_current != null && ReferenceEquals(_current.Session, session)) return false;

        Attach(session);
        return true;
    }

    /// <summary>摘掉，可重复调用</summary>
    public void Detach()
    {
        _current?.Dispose();
        _current = null;
    }

    /// <summary>
    /// 弃用。此后 <see cref="Attach"/> / <see cref="Ensure"/> 一律不动手：
    /// 视图已经在收尾，这时挂上一份订阅就是把它连同历史一起永久钉住。
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}
