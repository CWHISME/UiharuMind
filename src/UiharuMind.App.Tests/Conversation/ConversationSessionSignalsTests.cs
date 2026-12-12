/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Features.Conversation;
using UiharuMind.Features.Conversation.Items;
using UiharuMind.Features.Conversation.Turn;
using UiharuMind.Features.Conversation.Stream;
using UiharuMind.Features.Conversation.Session;

namespace UiharuMind.App.Tests.Conversation;

/// <summary>
/// 「视图挂着哪个会话」这台小状态机：挂上、已经是它就不重挂、换了一份要跟着换、
/// 弃用之后不许复活。
///
/// 从前这四件散在视图模型的三处调用点上，而「首轮建出来的会话」与「切回的缓存实例」
/// 两条路一处都没走到——实机表现是子代理交回的报告早已落盘、主代理界面一直不动。
/// 现在它自成一个单位，不必建视图模型也不必建窗口就能钉住。
/// </summary>
public class ConversationSessionSignalsTests
{
    private readonly ChatSession _session = NewSession("a");
    private readonly ChatSession _other = NewSession("b");
    private readonly List<int> _replaced = []; //历史里被原地替换的下标,用来证明信号真的接上了

    private static ChatSession NewSession(string name) =>
        new(name, new CharacterData { CharacterId = name }) { IsTransient = true };

    /// <summary>与视图模型构造里那份同形的最小回调集</summary>
    private SessionSignalHandlers Handlers() => new(
        _ => Task.FromResult<IReadOnlyList<ChatMessage>>([]),
        _ => { },
        (index, _) => _replaced.Add(index),
        () => { },
        new ConversationTranscript(new List<ConversationItemBase>(), () => new TextConversationItem(isUser: false)),
        this);

    [Fact]
    public void Attach_WiresHistoryAndRegistersApprovalHost()
    {
        using ConversationSessionSignals signals = new(Handlers());

        signals.Attach(_session);

        Assert.Same(_session, signals.Session);
        Assert.True(WakeApprovalHosts.HasHost(_session.SessionId));
        _session.NotifyHistoryMessageReplaced(7, new ChatMessage(ChatRole.User, "old"));
        Assert.Equal([7], _replaced);
    }

    /// <summary>已经是它就别再挂一遍：重挂会重新 Pin、重新登记审批宿主，而这条路每次上屏都走</summary>
    [Fact]
    public void Ensure_SameBody_DoesNothing()
    {
        using ConversationSessionSignals signals = new(Handlers());
        signals.Attach(_session);

        Assert.False(signals.Ensure(_session));
        Assert.Same(_session, signals.Session);
    }

    /// <summary>换了一份本体要跟着换——旧会话的信号从此不该再画到界面上</summary>
    [Fact]
    public void Ensure_AnotherBody_SwitchesOver()
    {
        using ConversationSessionSignals signals = new(Handlers());
        signals.Attach(_session);

        Assert.True(signals.Ensure(_other));
        Assert.Same(_other, signals.Session);
        Assert.False(WakeApprovalHosts.HasHost(_session.SessionId), "旧会话的审批宿主不能留着");

        _session.NotifyHistoryMessageReplaced(1, new ChatMessage(ChatRole.User, "old"));
        Assert.Empty(_replaced);
    }

    /// <summary>空态（没有会话本体）什么都不做</summary>
    [Fact]
    public void Ensure_Null_DoesNothing()
    {
        using ConversationSessionSignals signals = new(Handlers());

        Assert.False(signals.Ensure(null));
        Assert.Null(signals.Session);
    }

    /// <summary>弃用之后不许复活：否则挂上就永久 Pin 住历史（视图已经在收尾了）</summary>
    [Fact]
    public void Dispose_ThenAttachOrEnsure_RevivesNothing()
    {
        ConversationSessionSignals signals = new(Handlers());
        signals.Dispose();

        signals.Attach(_session);
        Assert.False(signals.Ensure(_session));

        Assert.Null(signals.Session);
        Assert.False(WakeApprovalHosts.HasHost(_session.SessionId));
    }

    [Fact]
    public void Dispose_Twice_IsHarmless()
    {
        ConversationSessionSignals signals = new(Handlers());
        signals.Attach(_session);

        signals.Dispose();
        signals.Dispose();

        Assert.Null(signals.Session);
        Assert.False(WakeApprovalHosts.HasHost(_session.SessionId));
    }
}
