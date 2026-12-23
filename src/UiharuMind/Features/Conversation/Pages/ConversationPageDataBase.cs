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
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.Configs;
using UiharuMind.Core.Core.Diagnostics;
using UiharuMind.Features.Conversation.SessionList;
using UiharuMind.Features.Diagnostics;
using UiharuMind.Shared.Shell;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Conversation.Pages;

/// <summary>
/// 对话类页面壳的公共部分：会话列表、左右面板的宽度、开合与窄宽响应式收起。
/// 界面侧的公共部分是 <c>ConversationPageShell</c>，它按本类做编译期绑定。
/// </summary>
public abstract partial class ConversationPageDataBase : PageDataBase
{
    /// <summary>
    /// 本页的会话列表。初始类型由子类构造时给定，之后经左栏切换器切
    /// </summary>
    public SessionListModel SessionList { get; }

    /// <param name="type">会话列表初始类型</param>
    /// <param name="messages">弹提示与确认用的消息服务，本页建的会话与列表都用它</param>
    protected ConversationPageDataBase(EConversationType type, IMessageService messages)
    {
        Messages = messages;
        SessionList = new SessionListModel(type, messages);
        // 新建会话空态草稿：会话本体还不存在，输入文字挂不到 ComposerDraft，由本壳持有一份
        _emptyDrafts = new EmptySessionDraftStore(NewConversationDraftConfig.Current);
    }

    /// <summary>弹提示与确认用的消息服务</summary>
    protected IMessageService Messages { get; }

    /// <summary>低于此宽度收起右栏</summary>
    private const double RightPaneCollapseWidth = 888;

    /// <summary>低于此宽度同时收起左右栏</summary>
    private const double BothPanesCollapseWidth = 666;

    /// <summary>侧栏可拖到的最窄宽度</summary>
    private const float MinPaneWidth = 120;

    /// <summary>侧栏可拖到的最宽宽度</summary>
    private const float MaxPaneWidth = 400;

    [ObservableProperty] private float _leftPaneWidth = 233;
    [ObservableProperty] private float _rightPaneWidth = 233;
    [ObservableProperty] private bool _isLeftPaneOpen = true;
    [ObservableProperty] private bool _isRightPaneOpen = true;

    /// <summary>
    /// 拖动左栏与右栏的分隔条。上下限放在这里而不是各页的 code-behind：
    /// 原先两页各写一份 clamp，于是同一个界面的两条边拖起来手感不一样
    /// </summary>
    /// <param name="deltaX">本次拖动的水平位移</param>
    public void DragLeftPane(double deltaX)
    {
        LeftPaneWidth = Math.Clamp(LeftPaneWidth + (float)deltaX, MinPaneWidth, MaxPaneWidth);
    }

    /// <summary>
    /// 拖动右栏的分隔条（右栏在分隔条左侧，位移取反）
    /// </summary>
    /// <param name="deltaX">本次拖动的水平位移</param>
    public void DragRightPane(double deltaX)
    {
        RightPaneWidth = Math.Clamp(RightPaneWidth - (float)deltaX, MinPaneWidth, MaxPaneWidth);
    }

    /// <summary>
    /// 窗口宽度响应：过窄时自动收起面板
    /// </summary>
    /// <param name="width">当前宽度</param>
    public void UpdateResponsiveState(double width)
    {
        if (width <= 0) return;
        if (width < BothPanesCollapseWidth)
        {
            IsLeftPaneOpen = false;
            IsRightPaneOpen = false;
        }
        else if (width < RightPaneCollapseWidth)
        {
            IsRightPaneOpen = false;
        }
    }

    [RelayCommand]
    private void ToggleLeftPane()
    {
        IsLeftPaneOpen = !IsLeftPaneOpen;
    }

    [RelayCommand]
    private void ToggleRightPane()
    {
        IsRightPaneOpen = !IsRightPaneOpen;
    }

    //================= 每会话一个视图模型 =================

    /// <summary>
    /// 缓存中的实例（含当前与后台还在跑的），按最近使用排序（最新在头），见 <see cref="MarkMostRecent"/>。
    /// 缓存实例数 = 当前 + <see cref="MaxIdleRetainedConversations"/> 份空闲 + 正在跑/有保留理由的
    /// </summary>
    private readonly List<ConversationViewModel> _conversations = new();
    private readonly EmptySessionDraftStore _emptyDrafts; // 新建会话空态输入草稿（普通对话/智能体两档）

    /// <summary>
    /// 当前会话之外还允许留下的空闲实例数。来回切的是同一两三个会话时，多留几份就能走
    /// 「切回缓存实例」那条路（贴底 + 实体化），不再冷装载；切走的实例已被后台裁剪压到
    /// 首屏量级，留着的内存是可控的
    /// </summary>
    private const int MaxIdleRetainedConversations = 2;

    /// <summary>
    /// 当前展示的会话视图模型（<c>ConversationView</c> 的 DataContext）。
    /// 切会话是换实例，不是把同一个实例清空重填
    /// </summary>
    [ObservableProperty] private ConversationViewModel _conversation = null!;

    /// <summary>
    /// 换当前实例时同步「谁在界面上」。切走的那份据此中止还没做完的装载——
    /// 它抢的是同一个主线程，快速点会话列表时列表本身就是被这些装载卡住的
    /// </summary>
    partial void OnConversationChanged(ConversationViewModel? oldValue, ConversationViewModel newValue)
    {
        if (oldValue != null) oldValue.IsDisplayed = false;
        newValue.IsDisplayed = true;
    }

    /// <summary>
    /// 造一个本页配置好的视图模型（新建会话用的默认角色、输入框占位文案等）
    /// </summary>
    /// <returns>新实例</returns>
    protected abstract ConversationViewModel CreateConversation();

    /// <summary>
    /// 新实例刚进缓存。页面壳在此挂它的事件（挂在<b>每个</b>实例上而不是只挂当前那个——
    /// 后台跑完的那一轮同样要刷新列表）
    /// </summary>
    /// <param name="conversation">新实例</param>
    protected virtual void OnConversationCreated(ConversationViewModel conversation)
    {
    }

    /// <summary>
    /// 实例即将被弃用，页面壳在此卸掉自己挂的事件
    /// </summary>
    /// <param name="conversation">将被弃用的实例</param>
    protected virtual void OnConversationDiscarding(ConversationViewModel conversation)
    {
    }

    /// <summary>
    /// 切到某会话：缓存里有就复用（后台还在跑的那一轮因此原样接回界面），
    /// 没有就新建并装载。<paramref name="meta"/> 为 null 即新会话空态。
    /// <b>切到当前正显示的那个是空操作</b>——包括"已经在空态时再点新建"。
    /// </summary>
    /// <param name="meta">会话元数据；null 为新会话空态</param>
    /// <param name="forceRecreate">
    /// 强制重建空会话：类型切换时空态会话的创建配置（默认角色/占位/工作区继承）随类型变，
    /// 而幂等早退会挡住重建——显式传 true 绕过（仅当当前为空态时有意义，旧空实例由
    /// <see cref="PruneConversations"/> 回收）
    /// </param>
    protected void SwitchConversation(ChatSessionMeta? meta, bool forceRecreate = false)
    {
        // 要切去的就是当前正显示的那个:什么都不做。
        // 空态尤其要拦——meta 为 null 时下面的 FindConversation 无从匹配,于是"再点一次新建"
        // 会丢掉当前那个空实例、另建一个,整个视图的 DataContext 跟着换掉,右栏整块重建一次
        if (!forceRecreate && Conversation != null && Conversation.CurrentMeta?.SessionId == meta?.SessionId) return;

        // 探针:这一段是切会话的**同步窗口**——点下去到交回消息循环之间 UI 线程被占的部分。
        // 切换之后几帧里发生的事(落位、裁剪、逐帧放行的 markdown)不在这个桶里,
        // 那些各有自己的打点,合起来才对得上 UiStallProbe 报的那一次掉帧
        long switchBegin = StartupPhaseProbe.Begin();

        ConversationViewModel? target = meta == null ? null : FindConversation(meta.SessionId);
        // 缓存着的视图钉着一份已被另一个实例改过的旧本体(ADR 0064):弃掉重建,新视图会读到盘上那份。
        // 还在跑或承载实时的不动——那一轮本就认领着会话,轮到它写盘时自会被拒
        if (target is { IsGenerating: false, IsCompacting: false, IsRealtimeVoiceActive: false }
            && HoldsOutdatedCopy(meta!.SessionId))
        {
            Discard(target);
            target = null;
        }

        bool cacheHit = target != null;
        if (target == null)
        {
            target = CreateConversation();
            target.PropertyChanged += OnConversationStateChanged;
            target.EmptyDraftConsumed += OnEmptyDraftConsumed;
            _conversations.Add(target);
            OnConversationCreated(target);
            _ = target.LoadSessionAsync(meta);
        }

        // 换实例前把当前会话的输入草稿落盘:草稿原本只在 VM 弃用(缓存淘汰)时写,
        // 切走 N 个会话才轮到它,列表的草稿标记随之滞后(与运行态同类的刷新缺口)
        Conversation?.SaveComposerDraft();
        SaveEmptyDraft(Conversation);
        // 新建会话空态恢复输入草稿:空态没有会话本体,普通那条恢复路(LoadSessionAsync
        // 读 ComposerDraft)走不到,这里对标补上。两档(普通对话/智能体)互不污染
        if (meta == null) target.InputText = _emptyDrafts.DraftOf(target.NewSessionIsAgentForm);

        Conversation = target;
        MarkMostRecent(target);
        // 切会话也算正在干活:空闲回收器据此把压缩式全回收推后,免得叠在这次的落位排版上
        IdleMemoryReclaimer.NoteConversationSwitch();
        PruneConversations();
        StartupPhaseProbe.End($"conversation/switch:cached={(cacheHit ? 1 : 0)},live={_conversations.Count}", switchBegin);
    }

    /// <summary>
    /// 把刚切到的实例提到列表头部，让 <see cref="PruneConversations"/> 按「最旧先裁」腾位
    /// </summary>
    /// <param name="conversation">当前展示的实例</param>
    private void MarkMostRecent(ConversationViewModel conversation)
    {
        _conversations.Remove(conversation);
        _conversations.Insert(0, conversation);
    }

    // 缓存里的本体已被摘掉(被盘上新读的顶替),或别的实例改过它的历史
    private static bool HoldsOutdatedCopy(string sessionId)
    {
        ChatSession? loaded = SessionManager.Instance.GetLoaded(sessionId);
        return loaded == null || SessionManager.Instance.IsOutdated(loaded);
    }

    /// <summary>
    /// 找出承载某会话的实例（含还在后台跑的）
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>实例；没有则为 null</returns>
    protected ConversationViewModel? FindConversation(string sessionId) =>
        _conversations.FirstOrDefault(x => x.CurrentMeta?.SessionId == sessionId);

    /// <summary>
    /// 找出承载某会话、仍在缓存里的实例（开发通道按 id 等待与审批用）
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>实例；已回收或从未打开则为 null</returns>
    public ConversationViewModel? FindLiveConversation(string sessionId) => FindConversation(sessionId);

    /// <summary>
    /// 弃用承载某会话的实例（会话被删除时用）
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    protected void DiscardConversation(string sessionId)
    {
        if (FindConversation(sessionId) is not { } target || target == Conversation) return;
        Discard(target);
    }

    private void OnConversationStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationViewModel.IsGenerating))
        {
            // 后台那一轮跑完,留着它的理由就没了。等到下次切会话再回收也行,
            // 但那意味着「一个已经跑完的长会话的全部气泡」会一直占着内存。
            //
            // 排到下一个循环再回收:这个通知是从运行循环的收尾里抛出来的,它后面还有几句
            // (SessionsChanged 通知、交接文档),当场把实例弃用会打断它自己的收尾
            Dispatcher.UIThread.Post(PruneConversations);
        }
        else if (e.PropertyName == nameof(ConversationViewModel.InputText)
                 && sender is ConversationViewModel { CurrentMeta: null } empty)
        {
            // 空态没有会话本体,文字挂不到 ComposerDraft:只记进内存槽,写盘交给切走与退出
            _emptyDrafts.Set(empty.NewSessionIsAgentForm, empty.InputText);
        }
    }

    /// <summary>
    /// 回收缓存。留下的理由有四个：正在展示、还在跑（含卡在审批上——
    /// 那种情形 IsGenerating 仍为真，运行循环还等在审批的回应上）、
    /// 或正在整理交接文档（压缩不是轮次，IsGenerating 为假，但占位卡与
    /// BusyLabel 都还挂在 VM 上，回收了切回来就什么都没了）、
    /// 或有实时语音正由它承载（实时是后台服务，切到别的会话也得能继续把话发回本会话）。
    /// 空闲且没有保留理由的，按最近使用留 <see cref="MaxIdleRetainedConversations"/> 份，
    /// 最旧的先裁——这样来回切同一个会话不用每次冷装载
    /// </summary>
    private void PruneConversations()
    {
        int discardable = 0;
        foreach (ConversationViewModel conversation in _conversations)
        {
            if (conversation == Conversation || conversation.IsGenerating || conversation.IsCompacting
                || conversation.IsRealtimeVoiceActive || ShouldRetainConversation(conversation)) continue;
            discardable++;
        }

        int excess = discardable - MaxIdleRetainedConversations;
        if (excess <= 0) return;

        // 列表按最近使用排序,从最旧（尾部）开始裁
        for (int i = _conversations.Count - 1; i >= 0 && excess > 0; i--)
        {
            ConversationViewModel conversation = _conversations[i];
            if (conversation == Conversation || conversation.IsGenerating || conversation.IsCompacting
                || conversation.IsRealtimeVoiceActive || ShouldRetainConversation(conversation)) continue;
            Discard(conversation);
            excess--;
        }
    }

    /// <summary>
    /// 缓存回收时是否额外保留该实例。默认不保留；子类可把"切回来还要接着看"的实例留下来
    /// （对话页按类型各留一个，切类型直接复用，不走冷重载）
    /// </summary>
    /// <param name="conversation">候选实例</param>
    /// <returns>保留为 true</returns>
    protected virtual bool ShouldRetainConversation(ConversationViewModel conversation) => false;

    /// <summary>
    /// 把空态实例的输入文字收进本壳的草稿槽(内存即改、写配置文件)。只在切走前调一处:
    /// 任何空态实例被弃用前都必然先被切走(见 <see cref="SwitchConversation"/>),弃用时再存一次
    /// 只会把那份旧文字盖回新草稿上(缓存回收不看新旧)。有会话的草稿走 ComposerDraft,不在这里
    /// </summary>
    /// <param name="conversation">要离开展示位的实例；null 或非空态时不处理</param>
    private void SaveEmptyDraft(ConversationViewModel? conversation)
    {
        if (conversation == null || conversation.CurrentMeta != null) return;
        _emptyDrafts.Save(conversation.NewSessionIsAgentForm, conversation.InputText);
    }

    /// <summary>
    /// 空态草稿被消费：首轮建出会话的那一刻，视图自己把「空态→会话」这件事报上来
    /// （对标 <c>SendMessage</c> 里的「发送即清草稿」）。此前是拿 <see cref="ConversationViewModel.SessionsChanged"/>
    /// 反推，那信号一轮结束/换角色/建群都会发，且不带是谁发的——只能再叠一份「空态出生」名单
    /// 与「当前展示」判据，后台实例的事件仍会从缝里漏过去
    /// </summary>
    /// <param name="isAgentForm">新会话形态：清哪一档槽</param>
    private void OnEmptyDraftConsumed(bool isAgentForm) => _emptyDrafts.Clear(isAgentForm);

    /// <summary>
    /// 应用退出前把还没落盘的空态草稿写下去。打字只记内存（见 <see cref="EmptySessionDraftStore.Set"/>），
    /// 而落盘原本只有「切走」一处——打完字直接退出的那些字就靠这一次补上
    /// </summary>
    public override void FlushPendingDrafts() => _emptyDrafts.Flush();

    private void Discard(ConversationViewModel conversation)
    {
        _conversations.Remove(conversation);
        conversation.PropertyChanged -= OnConversationStateChanged;
        conversation.EmptyDraftConsumed -= OnEmptyDraftConsumed;
        OnConversationDiscarding(conversation);
        conversation.Dispose();
    }
}
