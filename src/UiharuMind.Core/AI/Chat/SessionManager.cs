/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat.CrossProcess;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.ToolCall;
using UiharuMind.Core.AI.Execution.Tools.BackgroundTasks;
using UiharuMind.Core.Core;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Core.Core.Singletons;
using UiharuMind.Core.Core.Extensions;
using System.Text.Json.Serialization.Metadata;

namespace UiharuMind.Core.AI.Chat;

/// <summary>
/// 会话的索引与持久化。取代了 ChatManager(启动时全量加载所有会话)与
/// AgentSessionIndex(agent 会话另一套索引)两套实现：
/// 角色对话与 agent 对话现在是同一种会话，同一个索引，同一套文件布局。
///
/// 布局：
///   SessionData/index.json              —— 元数据索引，启动只读这个
///   SessionData/{sessionId}.json        —— 会话本体，按需加载
///   SessionData/{sessionId}.agentstate.json —— 框架附加状态(todos/mode/审批)，可丢弃
/// </summary>
public partial class SessionManager : Singleton<SessionManager>, IInitialize
{
    private const string IndexFileName = "index.json";
    private const string AgentStateSuffix = ".agentstate.json";
    private const string MetaSuffix = ".meta.json"; //会话头(小,原子重写)
    private const string HistorySuffix = ".history.jsonl"; //历史(一行一条消息,追加式)
    private const string TranscriptSuffix = ".transcript.md"; //纯文本转录(交接时由历史重生成,供模型回查)

    /// <summary>会话新增</summary>
    public event Action<ChatSession>? OnSessionAdded;

    /// <summary>会话删除</summary>
    public event Action<ChatSession>? OnSessionRemoved;

    /// <summary>
    /// 会话元数据已刷新（标题、描述、最后更新时间、消息数）。
    ///
    /// 每次 <see cref="SaveMeta"/> 都抛——它同时是「<see cref="ChatSessionMeta.UpdatedAt"/> 变了」的
    /// 唯一时机，而排序按该字段倒序，所以列表既靠它重排也靠它刷新时间。
    /// 少了这个通知，说过话的会话不会浮到顶部、时间也停在开页那一刻。
    /// </summary>
    public event Action<ChatSession>? OnSessionMetaUpdated;

    /// <summary>
    /// 会话的输入草稿状态变了（有/无未发送输入）。
    ///
    /// 与 <see cref="OnSessionMetaUpdated"/> 分开：草稿落盘走 <see cref="SaveMeta"/> 的
    /// <c>touchUpdatedAt=false</c> 分支（不重排），但列表项上的小标记仍要随之刷新。
    /// 只在草稿状态<b>翻转</b>时抛，避免每次打字/落盘都搅动列表。
    /// 参数携带<b>落盘后的新元数据</b>：列表项要换引用才能读到新的草稿标记，
    /// 只刷那一条不必做全量 Sync。
    /// </summary>
    public event Action<ChatSession, ChatSessionMeta>? OnSessionDraftChanged;

    /// <summary>
    /// 某个会话刚收到服务端报的一次用量（<see cref="ChatSession.LastInputTokens"/> 已更新），参数是会话标识。
    /// 每次服务调用一次。跑这一轮的界面自己有逐块通知；旁观的窗口、群的成员列表靠它跟上，
    /// 否则要等这一轮结束才对得上。⚠️ 来自执行线程，订阅方自行 marshal
    /// </summary>
    public event Action<string>? SessionUsageReported;

    /// <summary>
    /// 通报一次用量（由跑这一轮的 TurnDriver 调用）
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    public void NotifyUsageReported(string sessionId) => SessionUsageReported?.Invoke(sessionId);

    /// <summary>
    /// 运行态登记处：界面的运行指示器、「跑时禁用删除」都读它，
    /// 界面轮次与无头轮次都往它上面登记
    /// </summary>
    public SessionRunRegistry Running { get; } = new();

    // 两张表与索引落盘共用一把锁:子代理并发派出、定时任务无头跑着时用户新建会话,
    // 都会从非 UI 线程进来。锁内只做内存操作与索引写盘,事件一律在锁外触发,免得监听方回调重入
    private readonly object _locker = new();
    private readonly Dictionary<string, ChatSessionMeta> _metas = new();

    // 已加载的本体(含临时会话)。临时会话只存在于此,不落盘也不进 _metas。
    // 本体一旦加载就<b>不换实例也不摘掉</b>——持有它的人认的是这一个实例。
    // 按会话长度增长的只有历史,那一份由驻留策略管(见 SessionResidencyPolicy)
    private readonly Dictionary<string, ChatSession> _loaded = new();

    private readonly ConcurrentDictionary<string, DateTime> _resident = new(); //历史仍在内存的会话及其最后访问时刻;不共用 _locker,卸载重载回调可能撞进任何持锁代码
    private readonly ConcurrentDictionary<string, int> _pins = new(); //被钉住的会话(界面壳挂着、条目还指着消息实例),钉住期间不卸历史

    /// <summary>驻留记账用的时钟。测试拨它越过冷却，别处不该动</summary>
    internal Func<DateTime> UtcClock { get; set; } = () => DateTime.UtcNow;

    /// <summary>已加载的会话本体数（含历史已卸载的那些）。诊断用</summary>
    public int LoadedSessionCount
    {
        get { lock (_locker) return _loaded.Count; }
    }

    /// <summary>历史仍留在内存里的会话数。诊断用，与驻留上限对照着看</summary>
    public int ResidentHistoryCount => _resident.Count;

    public void OnInitialize()
    {
        bool rebuild;
        lock (_locker)
        {
            _metas.Clear();
            _loaded.Clear();
            _metaStamps.Clear();
            _historyStamps.Clear();
            _stale.Clear();

            _indexStamp = FileStamp.Of(GetIndexPath());
            // 索引缺失或损坏时读不到东西:本体文件才是权威,出去扫目录重建
            List<ChatSessionMeta>? index =
                SaveUtility.Load<List<ChatSessionMeta>>(GetIndexPath(), SessionJsonOptions.Default);
            rebuild = index == null;
            if (index != null)
            {
                foreach (ChatSessionMeta meta in index)
                {
                    if (!string.IsNullOrEmpty(meta.SessionId))
                    {
                        FreezeForm(meta);
                        _metas[meta.SessionId] = meta;
                    }
                }
            }
        }

        // 重建要写索引，而那一步会先拿跨进程文件锁：不能攥着 _locker 进去，
        // 否则与「先拿文件锁、再取 _locker」的写路径撞成死锁
        if (rebuild) RebuildIndex();
    }

    /// <summary>
    /// 全部会话元数据，按最后更新时间倒序
    /// </summary>
    /// <returns>元数据列表</returns>
    public List<ChatSessionMeta> GetSessions()
    {
        lock (_locker) return _metas.Values.OrderByDescending(x => x.UpdatedAt).ToList();
    }

    /// <summary>
    /// 普通对话的会话（普通对话形态），按最后更新时间倒序。
    /// 归类看<b>会话自身形态</b>（默认跟角色身份，见 ADR 0050）而非实时派生：
    /// 形态在创建/迁移时定格，角色身份改变不再让老会话换侧。
    /// </summary>
    /// <returns>元数据列表</returns>
    public List<ChatSessionMeta> GetChatSessions() => GetSessions(IsChatSide);

    /// <summary>
    /// 智能体的会话，按最后更新时间倒序
    /// </summary>
    /// <returns>元数据列表</returns>
    public List<ChatSessionMeta> GetAgentSessions() => GetSessions(IsAgentSide);

    /// <summary>
    /// 会话归不归智能体一侧。群壳看群类型（建群时定、不变），其余看<b>会话自身形态</b>——
    /// 没存形态的老数据（迁移期）跟所属角色的身份。群壳挂的是占位的空角色，按角色判它永远落在
    /// 普通对话那边，故必须先看群类型
    /// </summary>
    /// <param name="meta">会话元数据</param>
    /// <returns>归智能体一侧为 true</returns>
    public static bool IsAgentSide(ChatSessionMeta meta) =>
        meta.IsGroup ? meta.IsAgentGroup : (meta.IsAgentForm ?? CharacterOf(meta).IsAgent);

    /// <summary>会话归不归普通对话一侧。与 <see cref="IsAgentSide"/> 同一口径，用户卡两边都不归</summary>
    /// <param name="meta">会话元数据</param>
    /// <returns>归普通对话一侧为 true</returns>
    public static bool IsChatSide(ChatSessionMeta meta) =>
        meta.IsGroup ? !meta.IsAgentGroup : !IsAgentSide(meta) && !CharacterOf(meta).IsUserCard;

    /// <summary>
    /// 老数据定格（ADR 0050 决策 4）：没存形态的会话按<b>当前</b>身份补写。
    /// 只发生在装载那一刻；此后身份翻转不再挪已有会话。
    /// 调用方须持有 <c>_locker</c> 或该会话不可能被并发改动。
    /// </summary>
    private static void FreezeForm(ChatSessionMeta meta)
    {
        if (meta.IsAgentForm == null) meta.IsAgentForm = CharacterOf(meta).IsAgent;
    }

    /// <summary>
    /// 某个群的成员会话，含已退群的（无序）。要「谁在群里」问 <see cref="Group.GroupRoster"/>，别在这上面自己筛
    /// </summary>
    /// <param name="groupId">群壳会话标识</param>
    /// <returns>成员会话元数据</returns>
    public List<ChatSessionMeta> GetGroupMembers(string groupId)
    {
        lock (_locker) return _metas.Values.Where(x => x.GroupId == groupId).ToList();
    }

    /// <summary>
    /// 群壳清空历史后把成员与化身的投递游标归零。游标是群流水下标,历史一清、下标全失效:
    /// 不归零的话成员按旧游标取投递,新发言落在游标之前,<c>BuildDelivery</c> 恒空,
    /// 群从此听不见新话。已退群的成员一并归零无害(再入群时按回填口径重设);
    /// 化身归零让离席从新历史开始读。调用方须保证群不在跑(ClearChatHistory 的闸已拦)
    /// </summary>
    /// <param name="groupId">群壳会话标识</param>
    public void ResetGroupCursors(string groupId)
    {
        foreach (ChatSessionMeta meta in GetGroupMembers(groupId))
        {
            ChatSession? member = Load(meta.SessionId);
            if (member == null) continue;
            if (member.GroupCursor == 0 && member.GroupConsumedPosts.Count == 0) continue;
            member.GroupCursor = 0;
            member.GroupConsumedPosts = [];
            member.SaveMeta(touchUpdatedAt: false);
        }
    }

    /// <summary>
    /// 某个角色名下的 <b>agent 形态</b> 会话数，<b>含子会话</b>。
    /// 编辑页据它决定智能体能不能翻回普通角色：名下还有 agent 形态会话时翻回去，
    /// 那些历史里的工具调用会不挂工具定义原样发出（ADR 0043「已定」）。
    /// 普通对话形态的会话不拦——它们本来就在聊天侧，翻回去不受影响（ADR 0050 决策 5）。
    /// </summary>
    /// <param name="characterId">角色标识</param>
    /// <returns>agent 形态会话数</returns>
    public int CountSessionsOf(string characterId)
    {
        lock (_locker) return _metas.Values.Count(x => x.CharacterId == characterId && IsAgentSide(x));
    }

    // 刻意不提供"传一个判据"的公开重载:那个形状邀请调用方手写 !IsAgent,
    // 用户卡就会掉进普通对话那边。分区只有上面这两个出口
    private List<ChatSessionMeta> GetSessions(Func<ChatSessionMeta, bool> predicate)
    {
        lock (_locker)
        {
            return _metas.Values
                // 子会话不进左栏:左栏是跨会话导航,而子会话是会话内的事。
                // 它仍然在索引里(右栏「子代理」面板按 ParentSessionId 取用),只是不在这两个出口露面。
                // 群成员会话同理:入口是群的右栏成员列表
                .Where(x => !x.IsSubSession && !x.IsGroupMember)
                .Where(predicate)
                .OrderByDescending(x => x.UpdatedAt)
                .ToList();
        }
    }

    /// <summary>
    /// 取会话所属的角色
    /// </summary>
    /// <param name="meta">会话元数据</param>
    /// <returns>角色；已被删除时回退到内置的空角色（按普通角色处理）</returns>
    public static CharacterData CharacterOf(ChatSessionMeta meta)
    {
        return CharacterManager.Instance.GetCharacterData(meta.CharacterId);
    }

    /// <summary>
    /// 取某个会话派出去的全部子会话，按最后更新时间倒序。
    /// 右栏「子代理」面板的数据源——无需新存储，索引里本来就有
    /// </summary>
    /// <param name="parentSessionId">派活者的会话标识</param>
    /// <returns>子会话元数据列表</returns>
    public List<ChatSessionMeta> GetSubSessions(string? parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId)) return [];
        lock (_locker)
        {
            return _metas.Values
                .Where(x => string.Equals(x.ParentSessionId, parentSessionId, StringComparison.Ordinal))
                .OrderByDescending(x => x.UpdatedAt)
                .ToList();
        }
    }

    /// <summary>
    /// 名下有没有子会话正在跑（含前台私聊轮）。后台委派未交回另由 <c>PendingWork</c> 覆盖。
    /// 左栏父会话那一行据此显示运行中——子会话不进左栏，那一行是用户唯一能看见的地方。
    /// 遍历登记处的活动会话反查而不是遍历全索引：活动会话数通常远小于会话总数
    /// </summary>
    /// <param name="parentSessionId">派活者的会话标识</param>
    /// <returns>有则 true</returns>
    public bool HasRunningSubSessions(string? parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId)) return false;
        foreach (KeyValuePair<string, ESessionRunState> active in Running.ActiveSessions())
        {
            if (GetMeta(active.Key)?.ParentSessionId == parentSessionId) return true;
        }

        return false;
    }

    /// <summary>
    /// 名下有没有子会话卡在审批上（含前台私聊轮）。与 <see cref="HasRunningSubSessions"/> 分开：
    /// 卡审批需要用户动手、有时限，左栏父会话那一行要单独挂橙点而不是只转圈
    /// </summary>
    /// <param name="parentSessionId">派活者的会话标识</param>
    /// <returns>有则 true</returns>
    public bool HasAwaitingApprovalSubSessions(string? parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId)) return false;
        foreach (KeyValuePair<string, ESessionRunState> active in Running.ActiveSessions())
        {
            if (active.Value == ESessionRunState.AwaitingApproval
                && GetMeta(active.Key)?.ParentSessionId == parentSessionId) return true;
        }

        return false;
    }

    /// <summary>
    /// 按条件找会话元数据，<b>不排序</b>——给只关心命中、不关心顺序的反查用，省掉全量排序
    /// </summary>
    /// <param name="predicate">筛选条件（在锁内执行，别做重活）</param>
    /// <returns>命中的元数据</returns>
    public List<ChatSessionMeta> FindSessions(Func<ChatSessionMeta, bool> predicate)
    {
        lock (_locker) return _metas.Values.Where(predicate).ToList();
    }

    /// <summary>
    /// 取元数据
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>元数据；不存在为 null</returns>
    public ChatSessionMeta? GetMeta(string sessionId)
    {
        lock (_locker) return _metas.GetValueOrDefault(sessionId);
    }

    /// <summary>
    /// 按需加载会话本体（含内存中的临时会话），结果会被缓存
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>会话；文件缺失或损坏为 null</returns>
    public ChatSession? Load(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;

        // 探针分段（主题六 switch 异步化）：524ms 后台 load 的构成——读盘 vs 卸载写盘
        long readBegin = UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        ChatSession? loaded = ResolveLoaded(sessionId);
        UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End("sessionmanager/load-read", readBegin);

        long unloadBegin = UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        // 命中也走一遍:超出上限的那几个未必赶得上下一次未命中,而没超限时这一趟几乎不花钱。
        // 排在锁外:卸载要写盘、要放执行者
        UnloadColdHistories();
        UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End("sessionmanager/load-unload", unloadBegin);
        return loaded;
    }

    /// <summary>
    /// 只取已加载的本体：不读盘、不刷新访问时刻、不触发冷历史卸载。
    /// 给高频读取自己那一份的持有者用（界面壳的属性 getter、事件回调）——<see cref="Load"/> 顺带的卸载
    /// 可能同步写盘，不该跟着一次绑定求值跑。本体实例一经加载就不换（ADR 0036），被删除后这里返回 null
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>已加载的本体；没加载过或已删除为 null</returns>
    public ChatSession? GetLoaded(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        lock (_locker) return _loaded.GetValueOrDefault(sessionId);
    }

    /// <summary>
    /// 取本体，缓存没有就读盘。<b>整段在锁内</b>：两个线程同时首次加载同一会话，
    /// 否则会各持一份本体，历史被写坏。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>会话；文件缺失或损坏为 null</returns>
    private ChatSession? ResolveLoaded(string sessionId)
    {
        // 「有没有人持有」要在锁外问:它会进到后台委派那边的锁,锁内问就是锁序颠倒
        bool replaceStale = IsStaleOnDisk(sessionId) && !IsHeld(sessionId);
        ChatSession? dropped = null;
        try
        {
            lock (_locker) return ResolveLoadedLocked(sessionId, replaceStale, out dropped);
        }
        finally
        {
            DisposeRunner(dropped);
        }
    }

    // 调用方须持有 _locker。别的实例改过、这边又没人持有的旧本体换成新读的(ADR 0064),旧的由调用方放掉执行者
    private ChatSession? ResolveLoadedLocked(string sessionId, bool replaceStale, out ChatSession? dropped)
    {
        dropped = null;
        if (replaceStale && _loaded.ContainsKey(sessionId))
        {
            dropped = DropStaleLoaded(sessionId);
        }

        if (_loaded.TryGetValue(sessionId, out ChatSession? cached))
        {
            // 历史已卸掉的只是取本体(标题、成员名单),不算访问历史:记回驻留表的话,
            // 下次清扫会为了卸它先把整份历史读回来再写一遍盘
            if (cached.IsHistoryResident) Touch(sessionId);
            return cached;
        }

        // 指纹先于读取取:读完再取的话,中间别人写的那一下会被当成自己见过的
        FileStamp stamp = FileStamp.Of(GetMetaPath(sessionId));
        ChatSession? session = LoadHeader(GetMetaPath(sessionId), sessionId);
        if (session == null)
        {
            Log.Warning($"Load chat session '{sessionId}' failed.");
            return null;
        }

        _stale.TryRemove(sessionId, out _); //新读的这份就是盘上最新的,旧标记不能沿用
        TrackHistory(session);
        session.History = new SessionHistory(LoadHistoryTracked(session));
        // 进程级中断(崩溃/强杀)时当场补的代码跑不到,孤儿 tool_call 留在盘上——
        // 严格的服务端下一条请求直接 400,这个会话从此发不出话。读取时修:下次打开就有代码可跑了。
        // 只补末尾那一轮(硬杀只会留下末尾孤儿),中间的历史遗留孤儿不碰(追加到末尾会打乱配对顺序);
        // 补写幂等,已配对的不动,无孤儿时这里零开销
        // 正在别的实例里跑的不是崩溃残局:末尾那些调用的结果还在路上,补「已中断」就是替人家收尾(ADR 0064)
        if (!SessionLease.IsHeldElsewhere(sessionId))
        {
            ToolCallCancellation.DropDuplicateResults(session);
            ToolCallCancellation.CloseUnansweredAtTail(session);
        }

        _loaded[sessionId] = session;
        _metaStamps[sessionId] = stamp;
        return session;
    }

    /// <summary>
    /// 钉住一个会话：钉住期间它的历史不会被卸掉。
    ///
    /// 谁该钉：<b>持有历史里那些 <see cref="ChatMessage"/> 实例的人</b>。界面壳是典型——
    /// 每个气泡都指着历史里的某一条，历史一换实例，编辑/删除/分叉/重试全部静默失效。
    /// 短促的读写不必钉，驻留策略的冷却时间已经把那条竞态排除了
    /// （见 <see cref="SessionResidencyPolicy.MinIdleBeforeUnload"/>）。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>解钉句柄；标识为空时是个空操作句柄</returns>
    public IDisposable Pin(string? sessionId) => new PinScope(this, sessionId);

    /// <summary>记一次访问。卸载只挑最冷的那几个，这里就是「冷」的判据</summary>
    private void Touch(string sessionId) => _resident[sessionId] = UtcClock();

    /// <summary>
    /// 交代这个会话的历史怎么卸、怎么取回来。<b>只给落盘过的会话</b>——
    /// 临时会话只存在于内存，卸了就真没了。
    /// </summary>
    private void TrackHistory(ChatSession session)
    {
        string sessionId = session.SessionId;
        session.SetHistoryReload(() =>
        {
            Touch(sessionId);
            return LoadHistoryTracked(session);
        });
        Touch(sessionId);
    }

    /// <summary>
    /// 把超出驻留上限的冷会话历史卸掉，连同它们的执行者一起放掉。
    ///
    /// 卸之前先把历史落一次盘：内存里那份才是权威，而「有没有人改过它还没保存」
    /// 在这里判不出来。多写一次几毫秒，换的是「卸载永远不会丢东西」。
    /// </summary>
    private void UnloadColdHistories()
    {
        IReadOnlyList<string> doomed =
            SessionResidencyPolicy.SelectForUnload(_resident, CanUnloadHistory, UtcClock());

        foreach (string sessionId in doomed)
        {
            ChatSession? session;
            lock (_locker) _loaded.TryGetValue(sessionId, out session);
            // 历史已经不在内存(驻留表里是一笔过期的记账)就只销账。下面读 History 会触发重载——
            // 为了卸载先加载,等于白白整读整写一遍
            if (session is not { IsHistoryResident: true })
            {
                _resident.TryRemove(sessionId, out _);
                continue;
            }

            int count = session.History.Count;
            // 空历史一律不写:会话文件读坏时 LoadHistory 也会给出空列表,
            // 这时候回写等于拿一次读取失败把盘上那份真历史抹了
            // 被别的实例改过的就只卸不写:盘上那份更新(WriteBackHistory 里就地核)
            if (count > 0) WriteBackHistory(session, session.History);

            if (!session.UnloadHistory()) continue;

            // 卸载与「别人正好在读」是竞态的：getter 在锁外读盘，可能抢在置 null 之后又把历史装了回去。
            // 那一份要是没被销账，就成了「常驻但没人管」——驻留策略再也扫不到它，直到进程退出
            if (session.IsHistoryResident)
            {
                _resident[sessionId] = UtcClock();
                continue;
            }

            _resident.TryRemove(sessionId, out _);
            // 执行者一起放掉:装配快照、框架会话状态与 MCP 租约都挂在它身上,
            // 留着一个冷会话的执行者没有意义,下次用到时惰性重建
            DisposeRunner(session);
            Log.Debug($"Unloaded history of cold session '{sessionId}' ({count} messages).");
        }
    }

    /// <summary>这个会话此刻卸得动吗</summary>
    private bool CanUnloadHistory(string sessionId)
    {
        if (_pins.ContainsKey(sessionId)) return false;

        ChatSession? session;
        lock (_locker) _loaded.TryGetValue(sessionId, out session);
        if (session == null || session.IsTransient) return false;

        // 在跑(含卡在审批上)、名下还有未了结的工作:历史随时会被写,卸了就是在它脚下抽地板
        if (Running.IsBusy(sessionId)) return false;
        if (PendingWork.Has(sessionId)) return false;
        return !session.BackgroundReportPending;
    }

    /// <summary>解钉句柄。重入计数：同一个会话可以被多个壳同时钉住</summary>
    private sealed class PinScope : IDisposable
    {
        private readonly SessionManager _owner;
        private readonly string? _sessionId;
        private bool _released;

        public PinScope(SessionManager owner, string? sessionId)
        {
            _owner = owner;
            _sessionId = sessionId;
            if (!string.IsNullOrEmpty(sessionId))
            {
                owner._pins.AddOrUpdate(sessionId, 1, (_, count) => count + 1);
            }
        }

        public void Dispose()
        {
            if (_released || string.IsNullOrEmpty(_sessionId)) return;
            _released = true;
            _owner._pins.AddOrUpdate(_sessionId, 0, (_, count) => count - 1);
            _owner._pins.TryRemove(new KeyValuePair<string, int>(_sessionId, 0));
        }
    }

    /// <summary>
    /// 逐行读一个会话的历史文件，不装载、不驻留（跨会话搜索扫全部会话用：装载会把几百份历史留在内存里）。
    /// 读的是磁盘上那份，正在跑的那一轮还没落盘的部分不在里面。
    ///
    /// 枚举时才打开，且<b>不挡写入与删除</b>：<c>File.ReadLines</c> 只共享读，Windows 上读着的时候
    /// 那一轮的追加会撞共享冲突、记一条日志就丢了（追加不重试）
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>历史文件的行；文件不在为空</returns>
    public static IEnumerable<string> ReadHistoryLines(string sessionId)
    {
        string path = GetHistoryPath(sessionId);
        if (!File.Exists(path)) yield break;

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    private static List<ChatMessage> LoadHistory(string sessionId)
    {
        string path = GetHistoryPath(sessionId);
        if (!File.Exists(path)) return [];
        try
        {
            return HistoryJsonl.Parse(File.ReadLines(path));
        }
        catch (Exception e)
        {
            Log.Warning($"Load history of '{sessionId}' failed: {e.Message}");
            return [];
        }
    }

    /// <summary>
    /// 新建并持久化一个会话
    /// </summary>
    /// <param name="characterData">所属角色</param>
    /// <param name="greeting">显式开场白；null 回落角色卡默认</param>
    /// <returns>会话</returns>
    public ChatSession StartNewSession(CharacterData characterData, string? greeting = null)
    {
        ChatSession session = new(characterData.CharacterName, characterData, greeting);
        Add(session);
        return session;
    }

    /// <summary>
    /// 新建一个临时会话：不落盘、不进索引、不出现在列表，仅在内存中按标识可解析。
    /// 快捷翻译/解释等一次性调用用它，用户选择保留时再 <see cref="ChatSession.Persist"/>。
    /// </summary>
    /// <param name="characterId">所属角色标识</param>
    /// <param name="arguments">模板参数</param>
    /// <returns>临时会话</returns>
    public ChatSession CreateTransientSession(string characterId, Dictionary<string, object?>? arguments = null)
    {
        CharacterData character = CharacterManager.Instance.GetCharacterData(characterId);
        ChatSession session = new()
        {
            CharacterId = character.CharacterId,
            Title = character.CharacterName,
            Description = character.Description,
            IsTransient = true,
        };
        if (arguments != null)
        {
            foreach ((string key, object? value) in arguments) session.CustomParams[key] = value;
        }

        lock (_locker) _loaded[session.SessionId] = session;
        return session;
    }

    /// <summary>
    /// 把会话纳入索引并落盘
    /// </summary>
    /// <param name="session">会话</param>
    public void Add(ChatSession session)
    {
        session.IsTransient = false;
        lock (_locker) _loaded[session.SessionId] = session;
        TrackHistory(session); //这一刻起它就是落盘会话,冷下来之后照样让位
        Save(session);
        // 新建是结构变化:别的实例/下次启动都要在索引里见到它,不能等合并窗口
        FlushIndexIfDirty();
        OnSessionAdded?.Invoke(session);
    }

    /// <summary>
    /// 落盘并刷新索引。临时会话为空操作。
    /// </summary>
    /// <param name="session">会话</param>


    public void Save(ChatSession session)
    {
        if (session.IsTransient) return;
        if (RefuseWrite(session, "save")) return;
        WriteHistoryTracked(session.SessionId, x => SaveUtility.SaveText(x, HistoryJsonl.SerializeLines(session.History)));
        SaveMeta(session);
    }

    /// <summary>
    /// 只保存会话头与索引,不动历史文件(标题/参数/统计等头字段变更用)
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="touchUpdatedAt">是否刷新 UpdatedAt 并通知列表重排。
    /// 草稿这类高频、低价值的旁置状态落盘时应传 false,避免打字就搅动列表排序</param>
    public void SaveMeta(ChatSession session, bool touchUpdatedAt = true)
    {
        if (session.IsTransient) return;
        if (RefuseWrite(session, "meta save")) return;

        if (touchUpdatedAt) session.UpdatedAt = DateTimeOffset.Now;
        // 会话头冗余保存同一份元数据,索引损坏时可据此重建
        SaveUtility.Save(GetMetaPath(session.SessionId), session, SessionJsonOptions.Default);
        RememberMetaStamp(session.SessionId);
        session.MarkDraftSaved();

        ChatSessionMeta meta = session.ToMeta();
        bool draftChanged;
        lock (_locker)
        {
            _loaded[session.SessionId] = session;
            draftChanged = _metas.TryGetValue(session.SessionId, out ChatSessionMeta? prev)
                && prev.HasComposerDraft != meta.HasComposerDraft;
            _metas[session.SessionId] = meta;
        }
        // 索引只置脏，盘上那份由一次合并的冲刷去写（见 MarkIndexDirty）：会话头文件才是权威，
        // 索引丢了能从目录重建，所以它不必跟着每一次落盘就走一趟磁盘
        MarkIndexDirty();

        if (!touchUpdatedAt && draftChanged) OnSessionDraftChanged?.Invoke(session, meta);
        if (touchUpdatedAt) OnSessionMetaUpdated?.Invoke(session);
    }

    /// <summary>
    /// 追加保存:把 History 自 fromIndex 起的新消息追加到历史文件,并刷新会话头。
    /// 常规轮次落盘走这里——追加成本与会话长度无关;
    /// 进程中断最坏留下残缺尾行,读取端逐行容错,旧数据不受影响。
    /// </summary>
    /// <param name="session">会话</param>
    /// <param name="fromIndex">新消息起始下标</param>
    public void Append(ChatSession session, int fromIndex)
    {
        if (session.IsTransient) return;
        if (RefuseWrite(session, "history append")) return;

        // 落盘起点钳到当前长度：这个下标是追加那一刻拿的，中间被删过消息的话可能已经越界
        int from = Math.Clamp(fromIndex, 0, session.History.Count);
        string path = GetHistoryPath(session.SessionId);
        if (from == 0 || !File.Exists(path))
        {
            // 从头写或文件缺失:退化为全量,保证文件与内存一致
            Save(session);
            return;
        }

        try
        {
            // 快照在写闸内取（与 Save 同口径）：闸外取的话，两个写方的行会交错着写进同一个文件。
            // 只复制尾部几条，不是整份历史——这条是每次服务调用都要走的
            WriteHistoryTracked(session.SessionId,
                x => File.AppendAllText(x, HistoryJsonl.SerializeLines(session.History.SnapshotFrom(from))));
        }
        catch (Exception e)
        {
            Log.Error($"Append history of '{session.SessionId}' failed: {e}");
        }

        SaveMeta(session);
    }

    /// <summary>
    /// 复制一个会话（新标识、标题加后缀）
    /// </summary>
    /// <param name="session">源会话</param>
    /// <param name="titleSuffix">标题后缀</param>
    /// <returns>新会话</returns>
    public ChatSession Copy(ChatSession session, string titleSuffix = "_Copy")
    {
        ChatSession copy = DeepCopy(session);
        copy.SessionId = Guid.NewGuid().ToString("N");
        copy.Title += titleSuffix;
        copy.CreatedAt = DateTimeOffset.Now;
        // 附件文件仍归原会话所有:两边都登记会导致删除任一方时打断另一方
        copy.OwnedAttachmentFiles.Clear();
        CarrySessionFiles(session, copy);
        Add(copy);
        return copy;
    }

    /// <summary>
    /// 把源会话房间里的附件复制到目标会话房间。
    ///
    /// <para>草稿目录按会话分房间，而历史里写的是 <c>$DRAFT/…</c> 相对路径：不复制过去，
    /// 投影在新会话里找不到文件，那条消息会<b>静默</b>降级成 <c>[Image no longer available]</c>，
    /// 字节与源会话不同，前缀从那里起永久断（实测分叉会话的缓存停在第一张图之前）。</para>
    ///
    /// <para>复制而非共享：两个房间各存一份，删掉任一方都不影响另一方（与
    /// <see cref="ChatSession.OwnedAttachmentFiles"/> 同一口径——谁的文件谁删）。</para>
    /// </summary>
    /// <param name="source">源会话</param>
    /// <param name="target">目标会话（已分配新标识）</param>
    /// <returns>复制了几个文件</returns>
    public int CarrySessionFiles(ChatSession source, ChatSession target) =>
        ImagePreview.CarryOverPreviews(target.History,
            AgentBuildProfile.DraftRoomOf(source), AgentBuildProfile.DraftRoomOf(target));

    /// <summary>
    /// 深拷贝一个会话（不入索引）
    /// </summary>
    /// <param name="session">源会话</param>
    /// <returns>副本</returns>
    public ChatSession DeepCopy(ChatSession session)
    {
        JsonTypeInfo<ChatSession> sessionInfo = SessionJsonOptions.Default.GetTypeInfo<ChatSession>();
        JsonTypeInfo<List<ChatMessage>> historyInfo = SessionJsonOptions.Default.GetTypeInfo<List<ChatMessage>>();
        ChatSession copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(session, sessionInfo), sessionInfo)!;
        // History 不随会话头序列化(JsonIgnore),单独往返一次拿到完全独立的副本。
        // 先定格成 List 再序列化:historyInfo 就是 List<ChatMessage> 的,直接喂快照数组会走到
        // 非泛型重载上,类型对不上
        List<ChatMessage> original = [..session.History.Snapshot()];
        copy.History = new SessionHistory(
            JsonSerializer.Deserialize(JsonSerializer.Serialize(original, historyInfo), historyInfo) ?? []);
        return copy;
    }

    /// <summary>
    /// 删除会话及其全部文件
    /// </summary>
    /// <param name="session">会话</param>
    /// <returns>是否删了；正在别的实例里跑的不删</returns>
    public bool Delete(ChatSession session) => Delete(session.SessionId);

    /// <summary>
    /// 删除会话及其全部文件
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>是否删了；正在别的实例里跑的不删（ADR 0064），那一轮落盘时文件已经没了</returns>
    public bool Delete(string sessionId)
    {
        // 删的全程持着租约(连同级联要删的):只查不占的话,查完到删完之间对方开跑,它的追加会把刚删的历史文件又建出来
        List<IDisposable> leases = new();
        try
        {
            if (!TryClaimTree(sessionId, leases))
            {
                Log.Warning($"Skipped deleting session '{sessionId}': it or one of its sub-sessions is running in another instance.");
                return false;
            }

            DeleteClaimed(sessionId);
            return true;
        }
        finally
        {
            foreach (IDisposable lease in leases) lease.Dispose();
        }
    }

    // 调用方已持着这个会话及其名下全部会话的租约
    private void DeleteClaimed(string sessionId)
    {
        // 级联删掉它派出去的子会话:子会话的入口全都挂在派活者身上(卡片与右栏面板),
        // 派活者没了它们就再也打不开,留在盘上只是孤儿。先收集再删——
        // 递归调用会改 _metas,边遍历边删会抛
        foreach (ChatSessionMeta child in GetSubSessions(sessionId))
        {
            DeleteClaimed(child.SessionId);
        }

        // 群的成员会话同理:入口只在群的右栏,群没了它们就打不开
        foreach (ChatSessionMeta member in GetGroupMembers(sessionId))
        {
            DeleteClaimed(member.SessionId);
        }

        // 名下还在跑的后台任务一并叫停:界面上有未了结的工作时本就删不了,这里兜住别的删除入口。
        // 不停的话进程会跑到时限,结果也无处可落
        BackgroundTaskRegistry.StopAllOf(sessionId);

        // 附件路径记在本体里,所以要在删文件之前把它读出来
        ChatSession? session = Load(sessionId);
        DeleteOwnedAttachments(session);
        RetireDeleted(session);
        DisposeRunner(session);

        SaveUtility.Delete(GetMetaPath(sessionId));
        SaveUtility.Delete(GetHistoryPath(sessionId));
        SaveUtility.Delete(GetTranscriptPath(sessionId));
        SaveUtility.Delete(GetBodyPath(sessionId)); //旧单文件格式残留
        SaveUtility.Delete(GetAgentStatePath(sessionId));
        AgentOutputLayout.DeleteAll(sessionId); //agent 画的图与导出的数据,按 id 后缀通配

        bool indexChanged;
        lock (_locker)
        {
            ForgetLoaded(sessionId);
            indexChanged = _metas.Remove(sessionId);
        }
        // 删除同样是结构变化:别的实例正盯着盘上那份,立刻写,不等合并窗口
        if (indexChanged) SaveIndex();

        if (session != null) OnSessionRemoved?.Invoke(session);
    }

    /// <summary>
    /// 清理本会话自己落盘的附件。只删应用创建的文件，用户从磁盘选中的原始文件不在此列。
    /// </summary>
    private static void DeleteOwnedAttachments(ChatSession? session)
    {
        if (session == null) return;
        foreach (string path in session.OwnedAttachmentFiles)
        {
            SaveUtility.Delete(path);
        }
    }

    /// <summary>
    /// 把会话从内存缓存卸载并释放其执行者。临时会话用完（快捷窗口关闭且未保留）时调用；
    /// 已落盘的会话卸载后可随时经 <see cref="Load"/> 重新加载。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    public void Release(string sessionId)
    {
        ChatSession? session;
        lock (_locker)
        {
            if (!_loaded.Remove(sessionId, out session)) return;
        }

        _resident.TryRemove(sessionId, out _);

        DisposeRunner(session);
    }

    /// <summary>
    /// 把全部已加载会话的输入草稿落盘（应用退出前调用）。草稿平时只在切走、实例弃用与轮末落盘，
    /// 打完字没切会话直接关窗口的那些字就靠这一次补上；没改动过的会话内部会自己跳过
    /// </summary>
    public void FlushDrafts()
    {
        List<ChatSession> sessions;
        lock (_locker) sessions = _loaded.Values.ToList();
        foreach (ChatSession session in sessions)
        {
            try
            {
                session.SaveDraft();
            }
            catch (Exception e)
            {
                // 退出路径上写失败只能记一笔：此刻没有任何界面可提示，也不该拦着进程走
                Log.Warning($"Flush draft of '{session.SessionId}' failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 释放全部已加载会话的执行者（应用退出时调用，尽力而为不等待）
    /// </summary>
    public void DisposeAllRunners()
    {
        List<ChatSession> sessions;
        lock (_locker) sessions = _loaded.Values.ToList();
        foreach (ChatSession session in sessions)
        {
            DisposeRunner(session);
        }
    }

    /// <summary>
    /// 释放执行者。删除/卸载是同步流程,释放挂后台尽力而为;
    /// 执行者内部与运行同闸,进行中的轮次结束后才真正释放。
    /// </summary>
    private static void DisposeRunner(ChatSession? session)
    {
        if (session == null) return;
        ValueTask task = session.DisposeRunnerAsync();
        if (task.IsCompleted) return;
        _ = task.AsTask().ContinueWith(
            t => Log.Warning($"Dispose runner failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// 扫描目录重建索引（索引文件丢失或损坏时的恢复路径）
    /// </summary>
    public void RebuildIndex()
    {
        lock (_locker)
        {
            _metas.Clear();
            if (Directory.Exists(AppPaths.Data.Sessions))
            {
                foreach (string file in Directory.GetFiles(AppPaths.Data.Sessions, "*" + MetaSuffix))
                {
                    ChatSession? session = LoadHeader(file, Path.GetFileName(file)[..^MetaSuffix.Length]);
                    if (session == null) continue;
                    _metas[session.SessionId] = session.ToMeta();
                }

                Log.Debug($"Session index rebuilt: {_metas.Count} sessions.");
            }
        }

        // 写盘在锁外：那一步会先拿跨进程文件锁，攥着 _locker 进去会与写路径撞成死锁
        SaveIndex();
    }

    //================= 框架附加状态(可丢弃) =================

    /// <summary>
    /// 保存框架附加状态（todos / mode / 审批决定）。
    /// 历史不在其中——历史的权威来源是会话本体，因此该文件丢失只影响侧栏，不丢对话。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <param name="state">框架序列化产物</param>
    public async Task SaveAgentStateAsync(string sessionId, JsonElement state)
    {
        if (RefuseWrite(sessionId, "agent state save")) return;
        try
        {
            string dir = AppPaths.Data.Sessions;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(GetAgentStatePath(sessionId), state.GetRawText()).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Error($"Save agent state failed: {e}");
        }
    }

    /// <summary>
    /// 读取框架附加状态
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>状态文档；缺失或损坏为 null</returns>
    public async Task<JsonDocument?> LoadAgentStateAsync(string sessionId)
    {
        string path = GetAgentStatePath(sessionId);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonDocument.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
        }
        catch (Exception e)
        {
            Log.Warning($"Load agent state '{sessionId}' failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 删除框架附加状态。清空历史时必须一并删除，否则 todos/mode/审批会残留，
    /// 下次挂接又被读回来——出现「历史空了但任务清单还在」。
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    public void DeleteAgentState(string sessionId)
    {
        SaveUtility.Delete(GetAgentStatePath(sessionId));
    }

    /// <summary>
    /// 覆盖写入会话的纯文本转录（见 <c>HistoryTranscript</c>）。历史 jsonl 仍是唯一真源
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <param name="transcript">转录正文</param>
    /// <returns>转录文件的绝对路径；写盘失败为 null</returns>
    public string? SaveTranscript(string sessionId, string transcript)
    {
        string path = Path.GetFullPath(GetTranscriptPath(sessionId));
        SaveUtility.SaveText(path, transcript);
        return File.Exists(path) ? path : null; //SaveText 失败只记日志不抛,给出一个不存在的路径比不给更糟
    }

    /// <summary>
    /// 会话转录文件的绝对路径（<c>$TRANSCRIPT</c> 的展开目标）。按当前 <c>AppPaths.Root</c> 现算，
    /// 配置目录整个搬走也不会指向旧位置。文件可能尚未生成——写没写过由 <see cref="SaveTranscript"/> 决定
    /// </summary>
    /// <param name="sessionId">会话标识</param>
    /// <returns>转录文件绝对路径</returns>
    public static string TranscriptPathOf(string sessionId) => Path.GetFullPath(GetTranscriptPath(sessionId));

    //================= 路径 =================

    private static string GetIndexPath()
    {
        return Path.Combine(AppPaths.Data.Sessions, IndexFileName);
    }

    private static string GetBodyPath(string sessionId)
    {
        return Path.Combine(AppPaths.Data.Sessions, sessionId + ".json");
    }

    private static string GetMetaPath(string sessionId)
    {
        return Path.Combine(AppPaths.Data.Sessions, sessionId + MetaSuffix);
    }

    private static string GetHistoryPath(string sessionId)
    {
        return Path.Combine(AppPaths.Data.Sessions, sessionId + HistorySuffix);
    }

    private static string GetTranscriptPath(string sessionId)
    {
        return Path.Combine(AppPaths.Data.Sessions, sessionId + TranscriptSuffix);
    }

    private static string GetAgentStatePath(string sessionId)
    {
        return Path.Combine(AppPaths.Data.Sessions, sessionId + AgentStateSuffix);
    }
}
