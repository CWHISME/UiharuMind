/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using UiharuMind.Core.AI;
using UiharuMind.Core.AI.Execution;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Core;
using UiharuMind.Core.AI.Memory;
using UiharuMind.Core.Core.Process;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Core.AI.Audio;

namespace UiharuMind.Core.AI.Chat;

/// <summary>
/// 表示一个对话。历史直接以 <see cref="ChatMessage"/> 持久化——
/// 存储、请求与渲染共用同一个模型，不再需要任何映射层，
/// 也因此能无损承载工具调用、思考内容与审批请求（旧的单文本模型表达不了这些）。
/// </summary>
// 注意:不要让本类实现 IEnumerable<ChatMessage>。System.Text.Json 会把实现了
// IEnumerable<T> 的类型序列化成一个数组,于是所有属性(SessionId/Title/CharacterId/
// CustomParams/WorkspacePath...)全部丢失,存档退化成一个裸消息数组且无法反序列化回来。
// 需要遍历历史请直接用 History。
public class ChatSession
{
    private SessionHistory? _history = new(); //null = 已卸载,下次访问按 _historyReload 取回;卸载条件见 SessionManager 驻留策略(ADR 0036)
    private readonly object _historyLock = new(); //守护 _history 字段本身(装/卸/懒重载),内容并发由 SessionHistory 自己管
    private Func<List<ChatMessage>>? _historyReload; //卸载后把历史取回来的入口;只有落盘过的会话给得出
    private string _savedDraft = ""; //最后一次读入或写进会话头的草稿
    private readonly object _compactionLock = new(); //守护下面的压缩预约字段
    private long _compactionTurnId; //预约所属的轮次 id；0 = 无预约
    private string? _compactionNote; //随预约附带的额外指示

    /// <summary>
    /// 预约本轮结束后压缩本会话。工具调用跑在轮次内,当场改写历史会与本轮写入打架,
    /// 故只登记意图,由 <see cref="TryTakeCompactionRequest"/> 在轮末压缩点取走执行。
    /// 预约带轮次 id：只有登记它的那一轮能消费，避免同一会话两轮重叠时先结束的一轮取走别轮的预约。
    /// </summary>
    /// <param name="turnId">登记预约的轮次 id（TurnDriver 经 AsyncLocal 传给工具）</param>
    /// <param name="note">随压缩请求带给模型的额外指示；可空</param>
    public void RequestCompaction(long turnId, string? note)
    {
        // turnId 为 0 表示不在任何轮次里（轮外调用不该登记，否则成了没人消费的幽灵预约）
        if (turnId == 0) return;
        lock (_compactionLock)
        {
            // 同一轮重复预约且这次没带指示：保留上次的指示，别把它清成 null
            if (_compactionTurnId == turnId && string.IsNullOrWhiteSpace(note)) return;
            _compactionTurnId = turnId;
            _compactionNote = note;
        }
    }

    /// <summary>
    /// 取走并清空本会话的压缩预约（轮末压缩点调用，一次消费）。
    /// 只有传进来的轮次 id 与登记时一致才消费——另一轮重叠时不误取别轮的预约。
    /// </summary>
    /// <param name="turnId">取走方的轮次 id</param>
    /// <param name="note">预约时附带的额外指示；无预约为 null</param>
    /// <returns>有本轮的预约返回 true</returns>
    public bool TryTakeCompactionRequest(long turnId, out string? note)
    {
        lock (_compactionLock)
        {
            note = null;
            if (_compactionTurnId == 0 || _compactionTurnId != turnId) return false;
            note = _compactionNote;
            _compactionTurnId = 0;
            _compactionNote = null;
            return true;
        }
    }

    /// <summary>存档格式版本(4 起:头文件 .meta.json + 历史 .history.jsonl 分离)</summary>
    public int FormatVersion { get; set; } = 4;

    /// <summary>会话唯一标识，同时是存档文件名</summary>
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>标题与副标题的出厂哨兵：表示「还没填」，读的地方别把它当成真内容</summary>
    public const string EmptyText = "Empty";

    /// <summary>标题（纯显示，允许重复，改名不动文件）</summary>
    public string Title { get; set; } = EmptyText;

    /// <summary>列表副标题</summary>
    public string Description { get; set; } = EmptyText;

    /// <summary>
    /// 所属角色的标识（<see cref="CharacterData.CharacterId"/>）。角色改名不会断开该引用。
    /// </summary>
    public string CharacterId { get; set; } = nameof(DefaultCharacter.None);

    /// <summary>
    /// 会话形态：是否为 agent 形态（ADR 0050）。<c>null</c> = 老数据未定格，路由时跟角色身份派生；
    /// 建会话时默认跟身份，从普通对话侧发起（或在普通群里）可显式为 <c>false</c>——
    /// agent 卡开成普通对话形态 = 走 prompt-only 管线，无 harness、无工具、无工作区，只借人格文本。
    /// 定格：存量迁移按当前身份补写，之后身份翻转不再挪已有会话。群壳看 <see cref="IsAgentGroup"/>。
    /// </summary>
    public bool? IsAgentForm { get; set; }

    /// <summary>有效形态：未定格时跟角色身份。列表归类与装配分叉的唯一判据（经 <c>SessionManager</c>）</summary>
    [JsonIgnore]
    public bool EffectiveIsAgentForm => IsAgentForm ?? CharacterData.IsAgent;


    /// <summary>记忆库名</summary>
    public string MemoryName { get; set; } = "";

    /// <summary>绑定的工作目录（仅 agent 会话有意义）</summary>
    public string? WorkspacePath { get; set; }

    /// <summary>权限档索引（仅 agent 会话有意义）</summary>
    public int PermissionModeIndex { get; set; } = 1;

    /// <summary>
    /// 会话覆写的模型名。为空表示无覆写——<b>只在还没跑过时</b>跟随全局当前模型；
    /// 第一轮开跑就定格成本轮实际用的那个（见 <see cref="PinModelIfFollowingGlobal"/>）
    /// </summary>
    public string? SessionModelName { get; set; }

    /// <summary>
    /// 本会话自设的上下文上限（token）。0 = 跟随当前模型的真实窗口。
    ///
    /// 它<b>只会收紧、不会放宽</b>：解析时与模型窗口取小（见 <see cref="SessionContextBudget.Resolve"/>），
    /// 因为放宽只会让请求撞上服务端的上限直接失败。压低它等于把交接/折叠的水位整体前移——
    /// 因此<b>压缩与交接也必须读它</b>，只改显示那一半就会变成「环显示 40%、交接按 128k 判」。
    /// </summary>
    public int ContextLengthOverride { get; set; }

    /// <summary>
    /// 派活给它的那个会话；为空表示这是一个普通会话。非空即<b>子会话</b>，
    /// 见 <c>docs/CONTEXT.md</c> 的「子会话」与 ADR 0021。
    /// </summary>
    public string? ParentSessionId { get; set; }

    /// <summary>
    /// 派活者（主代理）的产出目录名（相对 <c>AgentOutputLayout.RootPath</c>）。
    /// 子代理的产出直接落进派活者会话的目录,不单开目录——同名覆盖风险接受:需要隔离的是
    /// 多个主会话之间的污染(见 AgentOutputLayout),同一会话内的主代理与子代理共用一个。
    /// 仅子会话有意义;旧存档没有这个值,回退子会话自己的目录。
    /// </summary>
    public string? ParentOutputFolderName { get; set; }

    /// <summary>会话是不是子会话</summary>
    [JsonIgnore]
    public bool IsSubSession => !string.IsNullOrEmpty(ParentSessionId);

    /// <summary>
    /// 会话亲和值：同一会话的所有请求（含工具往返、写交接文档那种旁路请求）带同一个值，
    /// 网关据此把它们钉到同一台后端——前缀缓存按副本各存一份，落到没建过该前缀的副本上
    /// 就是整段冷启动，命中率看着像坏了，其实是另一台机器在答。
    /// 装配那边（<see cref="Execution.Assembly.AgentBuildProfile.CacheAffinity"/>）搬的就是这个值。
    ///
    /// <b>按会话自己算，不继承父会话</b>：与 pi 同口径（它的子代理是另起一个进程、另一份会话）；
    /// 与 opencode 相反——它按 <c>parentID ?? fork?.sessionID ?? id</c> 让子会话继承父会话。
    /// <b>别照抄 opencode</b>：它的子会话是同一份上下文的分支，前缀与父会话共享；我们的子会话
    /// 是一等会话，工具集按档位裁剪、角色卡可以另配（ADR 0021 / 0043），
    /// 前缀从第一个 token 就分叉，绑同一个值只会把两套前缀挤到同一台副本上。
    /// </summary>
    [JsonIgnore]
    public string CacheAffinity => AI.SessionAffinity.Of(SessionId);

    /// <summary>
    /// 子会话装配成哪一种子代理。<b>必须落盘</b>：重开一个子会话续跑时，装配要按同一档重建，
    /// 否则只读的脑会被重建成委派档——那就是「子代理比派活的能力更大」。仅子会话有意义。
    /// </summary>
    public ESubAgentType SubAgentType { get; set; } = ESubAgentType.General;

    /// <summary>
    /// 被点名的子智能体名（`AgentOptionsFactory.SanitizeAgentName` 的产物）；
    /// 空串表示通用匿名子代理（人格为空、能力取派活者那一份）。仅子会话有意义。
    /// </summary>
    public string SubAgentName { get; set; } = string.Empty;

    /// <summary>
    /// 委派时给的一句话主题名称（可选）；空串表示未设定。随会话落盘：
    /// 重开子会话续跑时注入「# 主题」段，也直接用作会话标题与匿名子代理的署名。
    /// 仅子会话有意义。字段名保留旧名 SubAgentRole：存档兼容，语义已是主题
    /// </summary>
    public string SubAgentRole { get; set; } = string.Empty;

    /// <summary>
    /// 这是一个<b>群壳会话</b>：历史是群流水（用户与成员的群发言，只给人看、<b>永不喂给模型</b>），
    /// 自己永不跑轮。成员各有一个真会话，群发言投递进他们自己的历史（ADR 0046）。
    /// </summary>
    public bool IsGroup { get; set; }

    /// <summary>
    /// 群的类型，建群时定、之后不变（ADR 0042「已定」）。智能体群绑工作区（就是本会话的
    /// <see cref="WorkspacePath"/>），可混装普通角色；普通群不绑，只收普通角色。仅群壳有意义。
    /// </summary>
    public bool IsAgentGroup { get; set; }

    /// <summary>
    /// 成员会话标识，顺序即发言顺序。仅群壳有意义。
    /// ⚠️ 只整份替换、不原地改：调度与成员发群在后台线程边跑边读，替换引用让读的一方永远拿到完整的一份。
    /// 建群之后改名单一律经 <see cref="Group.GroupChatCoordinator.TryEditRoster"/>
    /// </summary>
    public IReadOnlyList<string> GroupMemberSessionIds { get; set; } = [];

    /// <summary>群的调度模式（ADR 0049 决策 1）。运行中可切换，下一波起生效。仅群壳有意义</summary>
    public EGroupScheduleMode GroupScheduleMode { get; set; }

    /// <summary>并行群聊的停止条件（ADR 0049 决策 6）。仅群壳有意义</summary>
    public EGroupStopPolicy GroupStopPolicy { get; set; }

    /// <summary>
    /// 主持人的成员会话标识；null 为无主持人（ADR 0049 决策 4）。可改：身份写在各成员系统提示的场景段里，
    /// 改了各自下一轮开跑时重建装配（ADR 0048）。仅群壳有意义
    /// </summary>
    public string? GroupHostSessionId { get; set; }

    /// <summary>
    /// 所属群壳会话；非空即<b>群成员会话</b>。刻意不复用 <see cref="ParentSessionId"/>：
    /// 那会让成员按子代理装配（能力与群壳取交集、不能再开子代理），而成员是 peer（ADR 0046 决策 2）。
    /// </summary>
    public string? GroupId { get; set; }

    /// <summary>
    /// 群流水交到哪儿了：下标在它之前的群发言都已投递给这个成员。仅群成员有意义。
    /// 必须落盘——重开应用之后要接着投，而不是把整段群流水再塞给他一遍。
    /// </summary>
    public int GroupCursor { get; set; }

    /// <summary>
    /// 游标之后、已作为插话被他读过的群流水下标：下一轮投递跳过它们，开投即清。仅群成员有意义。
    /// 与 <see cref="GroupCursor"/> 同理必须落盘——只放内存的话，重开应用后这几条会随下一轮再投一遍。
    /// </summary>
    public HashSet<int> GroupConsumedPosts { get; set; } = [];

    /// <summary>
    /// 已被移出群的成员会话：<see cref="GroupId"/> 仍在（随群级联删除、可在群右栏点开），但不在名单里、不再算在场。
    /// 可以加回（ADR 0046 修订「建群之后增删成员」）。仅群成员有意义
    /// </summary>
    public bool HasLeftGroup { get; set; }

    /// <summary>
    /// 入群摘要：新加入或加回时由一位成员写的背景，随他下一次投递放在最前，交出即清。仅群成员有意义
    /// </summary>
    public string? GroupBriefing { get; set; }

    /// <summary>
    /// 群的化身会话（ADR 0055）：离席时替用户坐在群里。也挂 <see cref="GroupId"/>（权限、工作区、轮次闸、级联删除照成员走），
    /// 但不进名单、对成员而言说的话就是用户说的。每群至多一份，见 <see cref="Group.GroupAvatar"/>
    /// </summary>
    public bool IsGroupAvatar { get; set; }

    /// <summary>会话是不是群成员会话（含化身）</summary>
    [JsonIgnore]
    public bool IsGroupMember => !string.IsNullOrEmpty(GroupId);

    /// <summary>
    /// 这个子会话是<b>后台派出、报告还没交回</b>。仅子会话有意义。
    ///
    /// 必须落盘：进程被杀时它就是「父会话里那条『已派出』永远等不到下文」的唯一线索，
    /// 启动时据此扫描收口（往父会话落一条「因退出而中止」）。进程内它还是唤醒排队的依据。
    /// 见 [ADR 0025]。
    /// </summary>
    public bool BackgroundReportPending { get; set; }

    /// <summary>
    /// 后台委派已经跑完、回信还没送到时的那份回信正文（仅子会话有意义）。送到即清。
    /// 落盘是为了进程在送到之前没了时，启动扫描补送这一份，而不是把跑完的说成被中止（ADR 0062）
    /// </summary>
    public string? PendingReport { get; set; }

    /// <summary>
    /// 最近一次派发/续跑的开始时刻（仅子会话有意义）。每次派发时由
    /// <c>BackgroundSubAgentDispatcher.Dispatch</c> 写入并随会话落盘——
    /// 右栏「子代理」面板的「本次已运行 / 末轮耗时」靠它重算，不依赖 UI 计时器。
    /// 旧数据没有该字段，显示时回退到最后更新时间戳。
    /// </summary>
    public DateTimeOffset? LastRunStartedAt { get; set; }

    /// <summary>会话累计输入 token（响应 usage 不随消息持久化，累计值记在本体上）</summary>
    public long TotalInputTokens { get; set; }

    /// <summary>
    /// 会话累计命中前缀缓存的输入 token，与 <see cref="TotalInputTokens"/> 同源累加
    /// （两个数来自同一批请求，命中率才成立）。不记的话切回会话就只能看到最近一次那点命中
    /// </summary>
    public long TotalCachedInputTokens { get; set; }

    /// <summary>会话累计输出 token</summary>
    public long TotalOutputTokens { get; set; }

    /// <summary>
    /// 会话累计思考（推理）token。与累计值一样记在本体上——
    /// 响应 usage 不随消息持久化，不记的话切回会话思考累计就丢了。
    /// </summary>
    public long TotalReasoningTokens { get; set; }

    /// <summary>
    /// 最近一次响应的输入 token，即这个会话的上下文占用。
    /// 与累计值一样记在本体上——不记的话每次切回会话都要等下一次响应才知道有多满。
    /// </summary>
    public long LastInputTokens { get; set; }

    /// <summary>
    /// 最近一次响应里命中前缀缓存的输入 token，与 <see cref="LastInputTokens"/> 成对（命中率由两数现算）。
    /// 不记的话重开会话、或在子会话窗口里旁观（账本在驱动方手里）都看不到缓存命中
    /// </summary>
    public long LastCachedInputTokens { get; set; }

    /// <summary>最近一轮的输入 token（一轮多次工具往返时为各次之和），悬停面板「本轮」那一行的存档</summary>
    public long LastTurnInputTokens { get; set; }

    /// <summary>最近一轮的输出 token</summary>
    public long LastTurnOutputTokens { get; set; }

    /// <summary>最近一轮命中前缀缓存的输入 token，<see cref="LastTurnInputTokens"/> 的命中那一半</summary>
    public long LastTurnCachedInputTokens { get; set; }

    /// <summary>
    /// 会话累计生图张数。生图按张计费、不报 token，不进 token 累计；与 token 累计一样记在本体上
    /// </summary>
    public int TotalGeneratedImages { get; set; }

    /// <summary>
    /// 会话累计模型请求次数（每次拿到一次响应用量计一次）。与 token 累计一样记在本体上——
    /// 响应 usage 不随消息持久化，不记的话切回会话请求次数就丢了。
    /// 群后台的旁路调用（离席摘要）也走同一累计，见 <see cref="AccumulateUsage"/>
    /// </summary>
    public int TotalRequests { get; set; }

    /// <summary>创建时间</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>最后更新时间</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>
    /// 对话历史。不随会话头序列化——单独以 JSONL 追加式持久化。
    ///
    /// <b>可能是卸载态</b>：本体缓存有上限（见 <c>SessionManager</c> 的驻留策略），
    /// 冷会话的历史会被卸掉，读到这里时按需重载。因此
    /// <b>不要把它取出来存成字段再跨 await 用</b>——中途卸载会让你手上那份成为孤儿，
    /// 往里写的东西没人落盘。要么现取现用，要么先 <c>Pin</c> 住。
    ///
    /// <b>跨线程</b>：写方（执行线程、子代理、群投递）与读方（UI 线程）共用这一份。
    /// 单条读写本身是安全的，但<b>跨多条操作的读必须先 <see cref="SessionHistory.Snapshot"/></b>——
    /// 取活引用再按下标切片或整表枚举，会在别处追加时抛
    /// <c>Collection was modified</c> 或 <c>ArgumentOutOfRange</c>。
    /// </summary>
    [JsonIgnore]
    public SessionHistory History
    {
        get
        {
            SessionHistory? resident = Volatile.Read(ref _history);
            if (resident != null) return resident;

            // 重载是磁盘 IO，放在锁外做：拿着锁读盘会把同时进来的读方一起堵住。
            // 两个线程都读了一次盘也无妨——后到的在锁里发现已经有人发布过，
            // 就丢掉自己那份（它还没交给任何人，不存在写丢）。
            SessionHistory loaded = new(_historyReload?.Invoke() ?? []);
            lock (_historyLock) return _history ??= loaded;
        }
        set
        {
            lock (_historyLock) _history = value;
        }
    }

    /// <summary>
    /// 交代「卸载之后怎么把历史取回来」。只有落盘过的会话给得出——
    /// 临时会话只存在于内存，卸了就真没了，因此永远不给。
    /// </summary>
    /// <param name="reload">重载入口</param>
    internal void SetHistoryReload(Func<List<ChatMessage>> reload) => _historyReload = reload;

    /// <summary>历史此刻在不在内存里。问它不会触发重载（读 <see cref="History"/> 会）</summary>
    /// <remarks>字段由 <c>_historyLock</c> 守护，这里与 getter 同口径走 <see cref="Volatile.Read"/></remarks>
    internal bool IsHistoryResident => Volatile.Read(ref _history) != null;

    /// <summary>
    /// 把历史从内存里卸掉（下次访问按需重载）。会话本体<b>不换实例</b>，
    /// 于是所有持有它的人都不受影响；受影响的只有持有 <see cref="ChatMessage"/>
    /// <b>实例</b>的界面条目，重载之后它们认不回来——而那正是「冷会话」的定义。
    /// </summary>
    /// <returns>真的卸掉了返回 true</returns>
    internal bool UnloadHistory()
    {
        lock (_historyLock)
        {
            if (_historyReload == null || _history == null) return false;

            _history = null;
            return true;
        }
    }

    /// <summary>
    /// 本轮开始时刻。每轮由 <c>TurnDriver</c> 盖章，<c>SessionChatHistoryProvider</c>
    /// 落盘时取用后清空——一次性凭据，没有它就退化成落盘时刻。
    ///
    /// 存在的理由：框架交给持久化的请求消息是<b>重建的副本</b>，丢了我们在
    /// <see cref="CreateMessage"/> 里盖的 <c>CreatedAt</c>。补成落盘时刻的话，
    /// 一轮跑几分钟（工具往返、长回复）之后用户消息会显示得比模型回复还晚。
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? TurnStartedAt { get; set; }

    /// <summary>
    /// 本轮开始时刻（整轮的标记）。每轮由 <c>TurnDriver</c> 起跑时盖章、轮末清除——
    /// 与 <see cref="TurnStartedAt"/> 分工：那一个是给落盘定请求消息时间的<b>一次性凭据</b>
    /// （每次服务调用都要消费一次），这一个轮内不清，中途打开窗口的外驱观察者读到的才是真起点。
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? CurrentRunStartedAt { get; set; }

    /// <summary>
    /// 本轮检索到的知识库片段。由 <c>MemoryContextProvider</c> 盖章，
    /// <c>SessionChatHistoryProvider</c> 落盘时取用后清空——与 <see cref="TurnStartedAt"/>
    /// 同一套一次性凭据模式。
    ///
    /// 走凭据而不是当场写进历史：检索发生在轮次开始时，那一刻本轮的用户消息还没落进
    /// <see cref="History"/>（它由 <c>StoreChatHistoryAsync</c> 在轮次结束后才追加），
    /// 当场写会让检索卡排到用户气泡<b>前面</b>去。
    /// </summary>
    [JsonIgnore]
    public string PendingKnowledgeSnippets { get; private set; } = "";

    /// <summary>本轮检索到片段时触发，供 <c>TurnDriver</c> 转成界面通知</summary>
    public event Action<string>? KnowledgeRetrieved;

    /// <summary>
    /// 历史被追加了（参数是新增段的起始下标）。<b>外驱的界面壳靠它跟上</b>——
    /// 它不驱动这一轮，拿不到内容流，只能等这个信号再去读新增的那几条。
    ///
    /// 粒度是<b>每次服务调用</b>（框架每调一次模型就落一次盘），不是逐 token。
    /// 逐 token 走的是 <see cref="LiveTurn"/>：同一条内容流的分岔，不是第二份真相。
    /// 两者的分工写在那里。
    ///
    /// ⚠️ <b>可能来自后台线程</b>（子代理与定时任务都不在 UI 线程上），订阅方自行 marshal。
    /// </summary>
    public event Action<int>? HistoryAppended;

    /// <summary>
    /// 智能体想把一段话念给用户听（<c>Speak</c> 工具）。正在显示这个会话的界面接手、念完返回 true；
    /// 没人接（没在看）就是没出声。⚠️ 来自工具调用的线程，订阅方自行 marshal
    /// </summary>
    public event Func<SpeechRequest, Task<bool>>? SpeechRequested;

    /// <summary>
    /// 请界面把这段话念出来
    /// </summary>
    /// <param name="request">念什么、什么语气</param>
    /// <returns>有界面接手且念到了结尾为 true</returns>
    public async Task<bool> RequestSpeechAsync(SpeechRequest request)
    {
        foreach (Func<SpeechRequest, Task<bool>> handler in
                 SpeechRequested?.GetInvocationList().Cast<Func<SpeechRequest, Task<bool>>>() ?? [])
        {
            if (await handler(request).ConfigureAwait(false)) return true;
        }

        return false;
    }

    /// <summary>
    /// 框架完成了<b>一次服务调用</b>并把它的请求与响应落进了历史。
    ///
    /// 与 <see cref="HistoryAppended"/> 的区别：那个信号凡追加都发（别处交回报告也算），
    /// 这个只在执行者自己的服务调用边界上发——执行者据此往内容流里放消息边界
    /// （<c>MessageBoundaryContent</c>），中途被别人追加一条不会把正在流的气泡切成两半。
    ///
    /// ⚠️ 来自执行线程，订阅方自行 marshal。
    /// </summary>
    public event Action? ServiceCallPersisted;

    /// <summary>
    /// 通报一次服务调用已落盘（由历史提供器在每次落盘后调用）
    /// </summary>
    public void NotifyServiceCallPersisted()
    {
        // 落了盘的那次调用不必再给中途挂上来的观察者补发:它从历史里读得到,补发就是渲染两遍。
        // 只认服务调用边界,不认凡追加(SaveAppended):别处追加一条时正在流的那段还没落盘,清了就补不齐
        LiveTurn.NoteHistoryPersisted();
        ServiceCallPersisted?.Invoke();
    }

    /// <summary>
    /// 本会话的实时内容分岔口。跑这一轮的 <c>TurnDriver</c> 把内容交给它，
    /// 打开着的窗口把自己的渲染落点挂上去（<see cref="LiveTurnStream.Observe"/>），
    /// 于是<b>观察者也能逐 token 看</b>，而不是只等按服务调用粒度落盘的 <see cref="HistoryAppended"/>。
    ///
    /// 与历史的分工：流负责助手正文/思考段/工具卡以及被消费的用户消息（<c>UserMessageContent</c>），
    /// 历史负责它产不出的那几类（检索卡、旁白、交接文档、后续报告）与落盘配对。
    /// </summary>
    [JsonIgnore]
    public LiveTurnStream LiveTurn { get; } = new();

    /// <summary>
    /// 历史里的某<b>一条被原地换掉</b>了（不是追加）。参数是下标与<b>被换掉的那一条</b>
    /// ——界面靠后者认回自己当初为它渲染出的条目，从而只重建那一处。
    ///
    /// 带上位置而不是发个"整份改写了"：界面若因此清空重放，满屏气泡的 markdown 渲染器
    /// 会一起重建，表现是整个窗口闪一下。
    ///
    /// 目前唯一的来源是「后续报告原地替换上一份」（见 <c>SubAgentReportHandoff</c>）——
    /// 刻意<b>不</b>由 <see cref="Save"/> 统一发：那个方法到处都在调，
    /// 变成每次保存都让界面重建一次。
    ///
    /// ⚠️ 同样<b>可能来自后台线程</b>，订阅方自行 marshal。
    /// </summary>
    public event Action<int, ChatMessage>? HistoryMessageReplaced;

    /// <summary>
    /// 通知订阅方历史里的某一条被原地换掉了。只该由「确实绕过了当前界面去改历史」的那些路径调用
    /// </summary>
    /// <param name="index">被替换的下标</param>
    /// <param name="replaced">被换掉的那一条</param>
    public void NotifyHistoryMessageReplaced(int index, ChatMessage replaced) =>
        HistoryMessageReplaced?.Invoke(index, replaced);

    /// <summary>
    /// 记录本轮检索到的知识库片段：存进一次性凭据等落盘，同时通知界面即时显示
    /// </summary>
    /// <param name="snippets">拼好的片段文本</param>
    public void ReportKnowledgeRetrieved(string snippets)
    {
        if (string.IsNullOrEmpty(snippets)) return;

        PendingKnowledgeSnippets = snippets;
        KnowledgeRetrieved?.Invoke(snippets);
    }

    /// <summary>取走并清空本轮的检索片段凭据</summary>
    /// <returns>片段文本；本轮没检索到则为空串</returns>
    public string TakeKnowledgeSnippets()
    {
        string snippets = PendingKnowledgeSnippets;
        PendingKnowledgeSnippets = "";
        return snippets;
    }

    /// <summary>输入框草稿（尚未发送的输入内容）。随会话头持久化，切会话/重启后恢复；发送成功后清空。</summary>
    public string ComposerDraft { get; set; } = "";

    /// <summary>自定义模板参数</summary>
    public Dictionary<string, object?> CustomParams { get; set; } = [];

    /// <summary>
    /// 本会话产生的、由应用自己落盘的附件文件（粘贴的图片等），删除会话时一并清理。
    /// 只记录应用创建的文件——用户从磁盘选中的附件是他的原始文件，绝不能跟着会话被删掉。
    /// </summary>
    public List<string> OwnedAttachmentFiles { get; set; } = [];

    /// <summary>
    /// 临时会话：不落盘、不进索引、不出现在会话列表，但在内存中可按标识解析
    /// （自定义 ChatHistoryProvider 需要靠标识反查本会话）。
    /// 快捷翻译/解释等一次性调用即为临时会话，用户点"转为对话"时调用 <see cref="Persist"/> 提升为正式会话。
    /// </summary>
    [JsonIgnore]
    public bool IsTransient { get; set; }

    /// <summary>
    /// 无人值守 shell 预授权命令模式（glob）。定时任务在挂接执行者前设置，
    /// 只属于"这一次无头运行"而非会话本身，因此仅运行期有效、不落盘。
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string>? PreAuthorizedShellPatterns { get; set; }

    /// <summary>
    /// 这是一次定时任务的无头运行。只属于这一次运行、不落盘。
    /// 装配据此不挂后台任务：一次性运行跑完就收工，不该留下活得比它久、跑完还要叫醒它的进程
    /// </summary>
    [JsonIgnore]
    public bool IsScheduledRun { get; set; }

    /// <summary>
    /// 本会话内用户点"记住同类命令"放行的 shell 命令模式（glob）。
    /// 随会话持久化；审批规则每次执行现取现用，追加无需重建装配。
    /// 工具级的"本会话总是允许"由框架审批状态承担，这里只管 shell 的命令粒度。
    /// </summary>
    public List<string> SessionApprovedShellPatterns { get; set; } = [];

    /// <summary>
    /// 记住一条会话级 shell 放行模式并立即持久化（重复添加忽略）。
    /// 加锁写、审批规则侧快照读——放行发生在用户交互线程，规则跑在运行线程。
    /// </summary>
    /// <param name="pattern">glob 模式</param>
    public void AddSessionApprovedShellPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return;
        lock (SessionApprovedShellPatterns)
        {
            if (SessionApprovedShellPatterns.Contains(pattern)) return;
            SessionApprovedShellPatterns.Add(pattern);
        }

        SaveMeta();
    }

    /// <summary>
    /// 会话级 shell 放行模式的线程安全快照（审批规则读取用）
    /// </summary>
    /// <returns>模式列表副本</returns>
    public IReadOnlyList<string> SnapshotSessionApprovedShellPatterns()
    {
        lock (SessionApprovedShellPatterns)
        {
            return SessionApprovedShellPatterns.ToArray();
        }
    }

    /// <summary>
    /// 本会话放行过的扩展名（ADR 0079）：审批卡上点「本会话允许」记一个，输入框设置里勾「扩展不再询问」
    /// 记 <c>*</c>（全部）。只管一般级的扩展调用，硬问的（接管、浏览器去本机地址）照问。
    /// 随会话持久化；审批规则每次执行现取现用，变化无需重建装配
    /// </summary>
    public List<string> SessionApprovedExtensions { get; set; } = [];

    /// <summary>
    /// 放行或收回一个扩展并立即持久化
    /// </summary>
    /// <param name="extension">扩展名；<c>*</c> 代表全部</param>
    /// <param name="approved">放行为 true，收回为 false</param>
    public void SetSessionApprovedExtension(string extension, bool approved)
    {
        if (string.IsNullOrWhiteSpace(extension)) return;
        lock (SessionApprovedExtensions)
        {
            int index = SessionApprovedExtensions.FindIndex(x =>
                string.Equals(x, extension, StringComparison.OrdinalIgnoreCase));
            if (approved == index >= 0) return;
            if (approved) SessionApprovedExtensions.Add(extension);
            else SessionApprovedExtensions.RemoveAt(index);
        }

        SaveMeta();
    }

    /// <summary>
    /// 会话放行扩展名的线程安全快照（审批规则读取用）
    /// </summary>
    /// <returns>名单副本</returns>
    public IReadOnlyList<string> SnapshotSessionApprovedExtensions()
    {
        lock (SessionApprovedExtensions)
        {
            return SessionApprovedExtensions.ToArray();
        }
    }

    /// <summary>
    /// 一次 worktree 登记：根路径 + 登记时的有效工作区。审批按<b>当前有效工作区</b>过滤，
    /// 换绑工作区/群换工作区后旧仓库的登记自动失效，不必逐会话清理、也没有加载窗口
    /// </summary>
    /// <param name="Root">worktree 根（绝对路径，规范化）</param>
    /// <param name="Workspace">登记时的有效工作区（群成员是群工作区，其余是自己绑的）；空串=未绑定</param>
    public sealed record SessionWorktreeGrant(string Root, string Workspace);

    /// <summary>
    /// 本会话登记的 worktree（git worktree）。落在里面、且登记工作区与当前有效工作区一致的写入
    /// 按工作区内豁免审批（worktree 扩展 create/set 写入，<see cref="ApprovalModeMapper"/> 判界内）。
    /// 随会话持久化；审批规则每次执行现取现用，变化无需重建装配、不动系统提示。
    /// 子代理经 <see cref="Execution.Assembly.AgentBuildProfile.FromSession"/> 继承派活者的名单
    /// </summary>
    public List<SessionWorktreeGrant> SessionApprovedWorktreeRoots { get; set; } = [];

    /// <summary>
    /// 登记一个 worktree 根并立即持久化（重复添加忽略）。登记工作区缺省取<b>当前有效工作区</b>
    /// （群成员跟群走，见 <see cref="Group.GroupChatSessions.WorkspaceOf"/>）——
    /// 换绑工作区后这条登记自然失效
    /// </summary>
    /// <param name="path">worktree 根目录的绝对路径</param>
    /// <param name="workspace">登记所属工作区；缺省为当前有效工作区</param>
    public void AddSessionApprovedWorktreeRoot(string path, string? workspace = null)
    {
        string normalized = NormalizeWorktreeRoot(path);
        if (normalized.Length == 0) return;
        string grantedWorkspace = NormalizeWorktreeRoot(string.IsNullOrWhiteSpace(workspace)
            ? Group.GroupChatSessions.WorkspaceOf(this) ?? string.Empty
            : workspace);
        lock (SessionApprovedWorktreeRoots)
        {
            if (SessionApprovedWorktreeRoots.Any(x => WorktreeRootComparer.Equals(x.Root, normalized))) return;
            SessionApprovedWorktreeRoots.Add(new SessionWorktreeGrant(normalized, grantedWorkspace));
        }

        SaveMeta();
    }

    /// <summary>
    /// 取消登记一个 worktree 根并立即持久化；没登记过则不动
    /// </summary>
    /// <param name="path">worktree 根目录的绝对路径</param>
    public void RemoveSessionApprovedWorktreeRoot(string path)
    {
        string normalized = NormalizeWorktreeRoot(path);
        if (normalized.Length == 0) return;
        lock (SessionApprovedWorktreeRoots)
        {
            SessionApprovedWorktreeRoots.RemoveAll(x => WorktreeRootComparer.Equals(x.Root, normalized));
        }

        if (WorktreeRootComparer.Equals(NormalizeWorktreeRoot(ActiveWorktreeRoot ?? string.Empty), normalized))
            ActiveWorktreeRoot = null;
        SaveMeta();
    }

    /// <summary>
    /// 取消全部登记（换绑工作目录时顺手清掉，见 <see cref="ConversationSessionBinder.PersistSettings"/>；
    /// 即便不主动清，审批按工作区过滤后旧登记也失效，这只是让 status/list 干净）。不落盘：调用方随后会 SaveMeta
    /// </summary>
    public void ClearSessionApprovedWorktreeRoots()
    {
        lock (SessionApprovedWorktreeRoots)
        {
            SessionApprovedWorktreeRoots.Clear();
        }

        ActiveWorktreeRoot = null;
    }

    /// <summary>
    /// 会话登记 worktree 的线程安全快照（审批规则读取用）
    /// </summary>
    /// <returns>名单副本</returns>
    public IReadOnlyList<SessionWorktreeGrant> SnapshotSessionApprovedWorktreeRoots()
    {
        lock (SessionApprovedWorktreeRoots)
        {
            return SessionApprovedWorktreeRoots.ToArray();
        }
    }

    /// <summary>
    /// 本会话当前激活的 worktree 根（绝对路径）；空串/null = 主工作区。
    /// 随会话持久化；读取时按当前工作区与登记校验，换绑工作区或取消登记后自动回落主工作区。
    /// </summary>
    public string? ActiveWorktreeRoot { get; set; }

    /// <summary>
    /// 当前生效的 worktree 根。没激活、或它已不属于当前工作区/登记时返回 null。
    /// 工作区守卫与 <see cref="SessionWorktreeGrant"/> 同一口径：群成员跟群走，换绑即失效
    /// </summary>
    /// <returns>生效的 worktree 根；没有时为 null</returns>
    public string? EffectiveWorktreeRoot()
    {
        string active = NormalizeWorktreeRoot(ActiveWorktreeRoot ?? string.Empty);
        if (active.Length == 0) return null;
        string workspace = NormalizeWorktreeRoot(GroupChatSessions.WorkspaceOf(this) ?? string.Empty);
        if (workspace.Length == 0) return null;

        bool granted = SnapshotSessionApprovedWorktreeRoots().Any(x =>
            WorktreeRootComparer.Equals(x.Root, active) &&
            WorktreeRootComparer.Equals(x.Workspace, workspace));
        if (granted) return active;

        // 项目 Worktrees 根内天然界内，不逐会话登记（与 ApprovalModeMapper.InScopePredicate 同源）
        string worktreesRoot = NormalizeWorktreeRoot(WorktreeLayout.GetWorktreesRoot(workspace));
        return worktreesRoot.Length > 0 && AgentPathResolver.IsUnder(active, worktreesRoot) ? active : null;
    }

    /// <summary>
    /// 会话此刻的有效工作目录：激活的 worktree 或主工作区（群成员跟群走）。
    /// 每次现取、不进装配快照——切换 worktree 时系统提示与工具定义字节不变，前缀缓存不失效
    /// </summary>
    /// <returns>有效工作目录；没绑工作区时为空串</returns>
    [JsonIgnore]
    public string EffectiveWorkingDirectory =>
        EffectiveWorktreeRoot() ?? NormalizeWorktreeRoot(GroupChatSessions.WorkspaceOf(this) ?? string.Empty);

    /// <summary>
    /// 切换生效 worktree 并立即持久化；path 为空表示切回主工作区。
    /// 登记带工作区守卫，换绑工作区后旧的激活态自动失效
    /// </summary>
    /// <param name="path">worktree 根绝对路径；空 = 切回主工作区</param>
    /// <param name="register">根外且尚未登记时是否顺手登记（worktree.use 用 true）</param>
    public void SetActiveWorktreeRoot(string? path, bool register = true)
    {
        string normalized = NormalizeWorktreeRoot(path ?? string.Empty);
        string workspace = GroupChatSessions.WorkspaceOf(this) ?? string.Empty;
        if (normalized.Length == 0 || workspace.Length == 0)
        {
            ActiveWorktreeRoot = null;
            SaveMeta();
            return;
        }

        if (register)
        {
            string normalizedWorkspace = NormalizeWorktreeRoot(workspace);
            bool already = SnapshotSessionApprovedWorktreeRoots().Any(x =>
                WorktreeRootComparer.Equals(x.Root, normalized) &&
                WorktreeRootComparer.Equals(x.Workspace, normalizedWorkspace));
            if (!already) AddSessionApprovedWorktreeRoot(normalized, workspace);
        }

        ActiveWorktreeRoot = normalized;
        SaveMeta();
    }

    /// 规范化登记路径：绝对化 + 去尾分隔符；空或不成形返回空串
    private static string NormalizeWorktreeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static StringComparer WorktreeRootComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>所属角色</summary>
    [JsonIgnore]
    public CharacterData CharacterData =>
        _characterData ??= CharacterManager.Instance.GetCharacterData(CharacterId);

    /// <summary>
    /// 换绑角色。<b>不要只改 <see cref="CharacterId"/></b>——角色本体与记忆库都有缓存字段，
    /// 漏清就会出现"系统提示已经换了人、记忆库还挂在旧角色上"这种半换状态。
    /// 会话形态<b>不动</b>：换的是人格，不是运行方式（ADR 0050）——
    /// 普通对话形态的会话换成 agent 卡仍是普通对话，反过来亦然。
    ///
    /// 执行者不在此处重挂：装配快照含角色标识与重算的系统提示，
    /// 下一轮发送时挂接会自然重建，因此生成中换角色不会打断当前这一轮。
    /// </summary>
    /// <param name="character">新角色</param>
    public void ChangeCharacter(CharacterData character)
    {
        if (character.CharacterId == CharacterId) return;

        CharacterId = character.CharacterId;
        _characterData = character;
        // 用户手动挂过库时那份优先,不动;没挂过才让它回落到新角色自带的库
        if (string.IsNullOrEmpty(MemoryName)) _memory = null;
        SaveMeta(); //只动了头字段,历史一个字没改——Save() 会把整份历史重新序列化一遍
    }

    /// <summary>
    /// 记忆库。未显式指定时回退到角色的默认记忆——
    /// 该回退只影响运行时解析，不再偷偷改写 <see cref="MemoryName"/> 字段
    /// （旧实现在 getter 里改字段却不落盘，使该字段的值取决于本次运行有没有读过它）。
    /// </summary>
    [JsonIgnore]
    public MemoryData? Memory
    {
        get
        {
            if (_memory != null) return _memory;
            if (!string.IsNullOrEmpty(MemoryName) &&
                MemoryManager.Instance.TryGetMemoryData(MemoryName, out _memory))
            {
                return _memory;
            }

            return _memory = CharacterData.Memory;
        }
        set
        {
            if (_memory == value) return;
            _memory = value;
            MemoryName = value?.Name ?? "";
            SaveMeta(); //同上:换知识库不动历史

        }
    }

    [JsonIgnore] private ModelRunningData? _modelRunningData;

    /// <summary>该对话是否有会话覆写（钉选了专属模型）</summary>
    [JsonIgnore]
    public bool HasSessionModelOverride => !string.IsNullOrEmpty(SessionModelName);

    /// <summary>
    /// 该对话实际问话的模型（有效模型）：运行期覆写 → 会话覆写名 → 全局当前模型。
    /// 会话覆写名在模型列表里找不到时回落全局，但名字保留（模型回来自动恢复）。
    /// </summary>
    [JsonIgnore]
    public ModelRunningData? ChatModelRunningData
    {
        get => OwnModelRunningData ?? LlmManager.Instance.CurrentRunningModel;
        set
        {
            _modelRunningData = value;
            // 临时会话转正（Persist）走 JSON 落盘，JsonIgnore 的运行期覆写带不过去——
            // 在这里把名字一并盖到持久化字段上，转正后覆写不丢
            if (value != null) SessionModelName = value.ModelName;
        }
    }

    /// <summary>
    /// 本会话<b>自己</b>指定的模型（运行期覆写或钉的名字），<b>不回落全局</b>。
    ///
    /// 与 <see cref="ChatModelRunningData"/> 的差别就在这一条回落上：后者会把「本会话没指定」
    /// 变成「全局当前模型」，于是看不出这个会话到底有没有自己的选择。
    /// 顶栏的供应商额度读数要的就是后者（会话有钉选就报那家），
    /// 所以单独开一个口，不改既有那条的语义。
    /// </summary>
    [JsonIgnore]
    public ModelRunningData? OwnModelRunningData => _modelRunningData ?? FindModelByName(SessionModelName);

    private static ModelRunningData? FindModelByName(string? modelName)
    {
        if (string.IsNullOrEmpty(modelName)) return null;
        return LlmManager.Instance.CacheModelDictionary.GetValueOrDefault(modelName);
    }

    /// <summary>
    /// 把「跟着全局走」的会话定格到本轮实际要用的模型上，并落盘。
    ///
    /// 只在<b>没有覆写</b>且定得出模型时生效：第一轮开跑那一刻用的就是全局当下这个模型，
    /// 从此名字写进 <see cref="SessionModelName"/>。不定的话，用户之后随手换个全局模型，
    /// 这个会话的下一发就跟着换窗口——整段前缀缓存作废，钱与首字延迟都要再付一遍。
    ///
    /// 已经钉过的一律不动（钉着的模型没在跑时保留名字、回落全局是另一条既有语义，
    /// 见 <see cref="ChatModelRunningData"/>）。落盘放在这里：同一次开跑后面那次
    /// <c>SaveMeta</c> 也可能因别处异常走不到，凭它兜不住；而本方法一个会话一辈子只写一次。
    /// </summary>
    /// <param name="serving">本轮真正会发请求的模型（<c>LazyChatClient.ServingModel</c> 的结果）</param>
    /// <returns>真的定格了返回 true</returns>
    public bool PinModelIfFollowingGlobal(ModelRunningData? serving)
    {
        if (serving == null || string.IsNullOrEmpty(serving.ModelName) || HasSessionModelOverride) return false;

        SessionModelName = serving.ModelName;
        SaveMeta(); //只动了头字段，历史一个字没改
        return true;
    }

    /// <summary>首条消息时间;历史为空或该消息没有时间戳时回落会话创建时间</summary>
    [JsonIgnore]
    public DateTime FirstTime => LocalTimeOf(History.Head, CreatedAt);

    /// <summary>末条消息时间;历史为空或该消息没有时间戳时回落会话更新时间</summary>
    [JsonIgnore]
    public DateTime LastTime => LocalTimeOf(History.Tail, UpdatedAt);

    private CharacterData? _characterData;
    private MemoryData? _memory;
    private ICharacterRunner? _runner;
    private readonly object _runnerLock = new(); //守护 _runner、租借计数与延迟释放标记,字段操作从不跨 await
    private int _runnerLeases; //正借出给轮次的租约数;归零且有延迟释放时才真正释放
    private bool _runnerDisposeRequested; //租约持有期间有人要释放,等归零再动

    public ChatSession()
    {
    }

    public ChatSession(string title, CharacterData characterData, string? greeting = null)
    {
        _characterData = characterData;
        CharacterId = characterData.CharacterId;
        Title = title;
        // 建会话默认跟角色身份（ADR 0050）；从普通对话侧发起时由调用方显式覆写
        IsAgentForm = characterData.IsAgent;
        // agent 不发开场白（ADR 0043 决策 2，见 0016）：开场白是普通角色的人格旁白，
        // 智能体带着工具与任务能力，不需要自我介绍。副标题与历史同口径，否则列表副行
        // 显示开场白、历史里却没有——同一份数据两处对不上。
        // greeting 显式传入时优先它（角色页「开始对话」下拉选开场白）；null 回落卡上默认
        string narration = greeting ?? characterData.FirstGreeting;
        bool hasGreeting = !characterData.IsAgent && !string.IsNullOrEmpty(narration);
        Description = hasGreeting ? narration : characterData.Description;
        if (hasGreeting) AddNarration(characterData, narration);
    }

    /// <summary>
    /// 投影为索引用的元数据
    /// </summary>
    /// <returns>元数据</returns>
    public ChatSessionMeta ToMeta()
    {
        return new ChatSessionMeta
        {
            SessionId = SessionId,
            Title = Title,
            Description = Description,
            CharacterId = CharacterId,
            MemoryName = MemoryName,
            IsAgentForm = IsAgentForm,
            WorkspacePath = WorkspacePath,
            PermissionModeIndex = PermissionModeIndex,
            SessionModelName = SessionModelName,
            ContextLengthOverride = ContextLengthOverride,
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
            MessageCount = History.Count,
            LastInputTokens = LastInputTokens,
            HasComposerDraft = !string.IsNullOrWhiteSpace(ComposerDraft),
            ParentSessionId = ParentSessionId,
            SubAgentType = SubAgentType,
            SubAgentName = SubAgentName,
            BackgroundReportPending = BackgroundReportPending,
            LastRunStartedAt = LastRunStartedAt,
            IsGroup = IsGroup,
            IsAgentGroup = IsAgentGroup,
            GroupId = GroupId,
            HasLeftGroup = HasLeftGroup,
            IsGroupAvatar = IsGroupAvatar,
            GroupMemberSessionIds = GroupMemberSessionIds,
            GroupHostSessionId = GroupHostSessionId,
            GroupScheduleMode = GroupScheduleMode,
            GroupStopPolicy = GroupStopPolicy,
            SessionApprovedExtensions = SnapshotSessionApprovedExtensions(),
            IsScheduledRun = IsScheduledRun,
        };
    }

    public int Count => History.Count;

    public ChatMessage this[int index] => History[index];

    /// <summary>
    /// 追加一条消息并落盘
    /// </summary>
    /// <param name="role">角色</param>
    /// <param name="message">文本</param>
    /// <param name="imageBytes">可选图片</param>
    /// <param name="imageMediaType">图片 MIME 类型</param>
    public void AddMessage(ChatRole role, string message, byte[]? imageBytes = null,
        string imageMediaType = "image/jpeg")
    {
        History.Add(CreateMessage(role, message, imageBytes, imageMediaType));
        Save();
    }

    /// <summary>
    /// 追加开场白。它是一条<b>货真价实的 assistant 消息</b>——落盘、也供给模型，
    /// 只是带上旁白标记，界面据此居中展示而不是画成角色气泡。
    ///
    /// 判据是显式标记而非「历史里的第一条」：位置是会变的（删条目、分叉、裁剪），
    /// 而「这句是开场白」是写下它的那一刻就定死的事实。
    ///
    /// <b>public</b>：懒建路径（<c>ConversationSessionBinder.CreateAsync</c>）也要补——
    /// 否则选角色后首轮发送建出的会话没有开场白，模型第一轮会自我重介绍。
    /// </summary>
    /// <param name="characterData">开场白所属角色（参数替换要用它）</param>
    /// <param name="greeting">显式开场白正文；null 回落 <see cref="CharacterData.FirstGreeting"/></param>
    public void AddNarration(CharacterData characterData, string? greeting = null)
    {
        ChatMessage data = CreateMessage(ChatRole.Assistant, characterData.TryRender(greeting ?? characterData.FirstGreeting));
        data.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        data.AdditionalProperties[ChatMessageAnnotations.Narration] = true;

        History.Add(data);
        Save();
    }

    /// <summary>
    /// 构造一条消息（不入历史）
    /// </summary>
    /// <param name="role">角色</param>
    /// <param name="message">文本</param>
    /// <param name="imageBytes">可选图片</param>
    /// <param name="imageMediaType">图片 MIME 类型</param>
    /// <param name="createdAt">时间戳，默认当前</param>
    /// <returns>消息</returns>
    public ChatMessage CreateMessage(ChatRole role, string message, byte[]? imageBytes = null,
        string imageMediaType = "image/jpeg", DateTimeOffset? createdAt = null)
    {
        List<DataContent>? images = imageBytes is { Length: > 0 }
            ? [new DataContent(imageBytes, imageMediaType)]
            : null;
        return CreateMessage(role, message, images, createdAt);
    }

    /// <summary>
    /// 构造一条消息（不入历史），可带多张图片。
    /// <b>imageContents 必传</b>（可传 null）：不带默认值是为了不与单图重载在
    /// 两参调用（role, message）上构成二义。
    /// </summary>
    /// <param name="role">角色</param>
    /// <param name="message">文本</param>
    /// <param name="imageContents">多张图片的 DataContent；null 则纯文本</param>
    /// <param name="createdAt">时间戳，默认当前</param>
    /// <returns>消息</returns>
    public ChatMessage CreateMessage(ChatRole role, string message, IReadOnlyList<DataContent>? imageContents,
        DateTimeOffset? createdAt = null)
    {
        List<AIContent> contents = [];
        if (imageContents is { Count: > 0 }) contents.AddRange(imageContents);
        contents.Add(new TextContent(message));

        return new ChatMessage(role, contents)
        {
            AuthorName = AuthorNameOf(role),
            CreatedAt = createdAt ?? DateTimeOffset.Now,
        };
    }

    /// <summary>
    /// 构造一条消息（不入历史），可带任意内容列表（正文、结构化思考等，原样保留）。
    /// 取消/失败收尾把流式缓冲重建为 Contents 时用（见 <c>InterruptedStreamSaver</c>）。
    /// </summary>
    /// <param name="role">角色</param>
    /// <param name="contents">内容列表；为空则消息无内容</param>
    /// <param name="createdAt">时间戳，默认当前</param>
    /// <returns>消息</returns>
    public ChatMessage CreateMessage(ChatRole role, IList<AIContent> contents, DateTimeOffset? createdAt = null)
    {
        return new ChatMessage(role, contents)
        {
            MessageId = ChatMessageIdentity.NewId(),
            AuthorName = AuthorNameOf(role),
            CreatedAt = createdAt ?? DateTimeOffset.Now,
        };
    }

    /// <summary>
    /// 追加一条模型生成的回复；内容为空则忽略
    /// </summary>
    /// <param name="content">回复文本</param>
    public void AddGeneratedAssistantMessage(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        History.Add(CreateMessage(ChatRole.Assistant, content));
        Save();
    }

    /// <summary>
    /// 删除指定位置的消息
    /// </summary>
    /// <param name="index">下标</param>
    public void RemoveMessageAt(int index)
    {
        if (index < 0 || index >= History.Count) return;
        History.RemoveAt(index);
        Save();
    }

    /// <summary>
    /// 本会话的<b>唯一</b>执行者（惰性创建）。页面、快捷技能、调度等一切入口都必须经它运行，
    /// 一个会话绝不允许有第二个执行者——它内部对同会话的并发请求排队。
    /// 普通角色与智能体共用它，由角色的 <see cref="CharacterData.IsAgent"/> 决定装配形态。
    ///
    /// 只读执行者状态（能力、用量估算、待发插话）走这里；<b>要跑一轮走
    /// <see cref="AcquireRunnerAsync"/> 借租约</b>——直接读它再分开 Attach/Run 的话，
    /// 中间的释放会把实例换掉，Run 拿到没挂接的新实例（「尚未挂接会话」）。
    /// </summary>
    [JsonIgnore]
    public ICharacterRunner Runner
    {
        get
        {
            lock (_runnerLock)
            {
                return _runner ??= CharacterRunnerFactory.Instance.CreateRunner();
            }
        }
    }

    /// <summary>
    /// 借出本会话的执行者并挂接好：Attach 与 Run 共用租约里的同一实例，
    /// 轮次中途的释放只记延迟、不换实例——「尚未挂接会话」不再发生。
    /// 租约释放归零时，若有延迟的释放会接着执行。
    ///
    /// 借了一定要释放（using）：枚举器丢弃而不 Dispose 会让计数永久泄漏，
    /// 此后该会话的执行者永远只延迟、不释放。
    /// </summary>
    /// <param name="cancellationToken">挂接阶段的取消</param>
    /// <returns>已挂接的执行者租约，轮次结束时释放</returns>
    public async Task<RunnerLease> AcquireRunnerAsync(CancellationToken cancellationToken = default)
    {
        ICharacterRunner runner;
        lock (_runnerLock)
        {
            runner = _runner ??= CharacterRunnerFactory.Instance.CreateRunner();
            _runnerLeases++;
        }

        try
        {
            await runner.AttachAsync(this, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseRunnerLease();
            throw;
        }

        return new RunnerLease(this, runner);
    }

    /// <summary>
    /// 一轮借出的执行者租约：Attach 与 Run 共用 <see cref="Runner"/> 里的同一实例。
    /// 持有期间 <see cref="DisposeRunnerAsync"/> 只标记延迟释放，不换实例、不释放；
    /// 轮次因此不受冷会话卸载、跨实例替换与删除的干扰。
    /// </summary>
    public sealed class RunnerLease : IDisposable
    {
        private readonly ChatSession _owner;
        private int _released;

        internal RunnerLease(ChatSession owner, ICharacterRunner runner)
        {
            _owner = owner;
            Runner = runner;
        }

        /// <summary>借到的、已挂接的执行者；本轮的 Attach/Run/总结共用它</summary>
        public ICharacterRunner Runner { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _owner.ReleaseRunnerLease();
        }
    }

    /// <summary>
    /// 释放本会话的执行者（若从未创建则无事发生）。会话被删除或从缓存卸载时调用；
    /// 之后再次访问 <see cref="Runner"/> 会重新惰性创建。
    ///
    /// 轮次持有租约时只标记延迟：实例不换、不释放，租约归零时再真正释放——
    /// 进行中的轮次不受影响，它的那次落盘可能把刚删的文件重建出来（删忙拦截盖住界面入口，
    /// 编程式删除需自行确认）。
    /// </summary>
    public async ValueTask DisposeRunnerAsync()
    {
        ICharacterRunner? runner = null;
        int deferredLeases = 0;
        lock (_runnerLock)
        {
            if (_runnerLeases > 0)
            {
                _runnerDisposeRequested = true;
                deferredLeases = _runnerLeases;
            }
            else
            {
                runner = _runner;
                _runner = null;
                _runnerDisposeRequested = false;
            }
        }

        // 延迟分支打计数：枚举器被丢弃而不 Dispose 会让计数永久泄漏，届时这里是唯一痕迹
        if (deferredLeases > 0)
        {
            Log.Debug($"Runner dispose deferred: session={SessionId} leases={deferredLeases}");
            return;
        }

        if (runner != null) await runner.DisposeAsync().ConfigureAwait(false);
    }

    private void ReleaseRunnerLease()
    {
        ICharacterRunner? deferred = null;
        lock (_runnerLock)
        {
            if (_runnerLeases > 0) _runnerLeases--;
            if (_runnerLeases == 0 && _runnerDisposeRequested)
            {
                deferred = _runner;
                _runner = null;
                _runnerDisposeRequested = false;
            }
        }

        if (deferred == null) return;

        // 同 SessionManager.DisposeRunner：同步流程不等待，后台尽力释放
        _ = Task.Run(async () =>
        {
            try
            {
                await deferred.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warning($"Dispose runner failed: {e.GetBaseException().Message}");
            }
        });
    }

    /// <summary>
    /// 测试用：预置执行者，之后 <see cref="Runner"/> 与租约都认它。
    /// </summary>
    /// <param name="runner">预置的执行者</param>
    internal void SetRunnerForTest(ICharacterRunner runner)
    {
        lock (_runnerLock) _runner = runner;
    }

    /// <summary>
    /// 流式生成一条回复，产出<b>完整内容</b>增量（正文、思考等）。
    /// 本轮的输入与输出由历史提供器统一写入历史，调用方不要预先把输入加进 <see cref="History"/>。
    /// 只要正文的调用方自行过滤 <see cref="TextContent"/>——不在这里额外开一条只出正文的口子，
    /// 否则取消补存那段逻辑就要跟着复制一份。
    ///
    /// <b>取消补存只补「正在流的那一发」</b>：历史是一条消息对一次服务调用，前面几发已经由
    /// <c>SessionChatHistoryProvider</c> 逐次落盘；把整轮正文拼成一条再写一遍，会让历史里
    /// 多出一条把几句发言粘在一起的重复假回复（与子代理停止那次是同一个形状）。
    /// </summary>
    /// <param name="input">本轮用户输入；为 null 表示基于现有历史重新生成</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>内容<b>增量</b>流</returns>
    public async IAsyncEnumerable<AIContent> GenerateCompletionStreamingContent(ChatMessage? input = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (input == null && Count == 0)
        {
            yield return new TextContent("Error: No message");
            yield break;
        }

        using RunnerLease lease = await AcquireRunnerAsync(cancellationToken).ConfigureAwait(false);

        List<ChatMessage> turnInput = input == null ? [] : [input];
        // 只攒「这一发还没落盘的正文与思考」；对外透出的仍是增量。
        // 与主轮同一套语义：缓冲只按重发（StreamRestartContent）清，取消时用
        // InterruptedStreamSaver 做内容级去重后补存——思考与正文一起、只补未落盘的那截
        List<AIContent> streaming = new();
        try
        {
            await foreach (AIContent content in lease.Runner.RunAsync(turnInput, cancellationToken)
                               .ConfigureAwait(false))
            {
                // 这一发整段重来：作废的半截内容不能跟着新发的一起落盘
                if (content is StreamRestartContent) streaming.Clear();
                else if (InterruptedStreamSaver.IsPersistableText(content)) streaming.Add(content);
                yield return content;
            }
        }
        finally
        {
            // 取消时框架不会写入响应消息（InvokedAsync 收到异常即跳过存储），
            // 但请求侧它已经补过了（见 SessionChatHistoryProvider.InvokedCoreAsync）：
            // 所以这里只补「正在流的那一段内容」，输入只在确实没进历史时才补
            if (cancellationToken.IsCancellationRequested)
            {
                bool added = false;
                if (input != null && !ContainsMessage(input))
                {
                    History.Add(input);
                    added = true;
                }

                // 与主轮同一套内容级去重（不再按服务调用边界清缓冲——边界信号实测可能
                // 迟到，清了会把下一发刚流出的首段误删）：削掉已落盘前缀，思考与正文一起补
                List<AIContent>? unpersisted =
                    InterruptedStreamSaver.TrimContents(History.Snapshot(), null, streaming);
                if (unpersisted is { Count: > 0 })
                {
                    History.Add(CreateMessage(ChatRole.Assistant, unpersisted.ToList()));
                    added = true;
                }

                if (added) Save();
            }
        }
    }

    /// <summary>
    /// 这条消息是否已经在历史里。先按实例认（我们自己传进去的那一条），
    /// 再按「同角色同正文」在末尾几条里认——历史提供器落盘时用的是重建的副本，实例认不出。
    /// </summary>
    private bool ContainsMessage(ChatMessage message)
    {
        for (int i = Count - 1; i >= 0 && i >= Count - 8; i--)
        {
            ChatMessage existing = this[i];
            if (ReferenceEquals(existing, message)) return true;
            if (existing.Role == message.Role && existing.Text == message.Text) return true;
        }

        return false;
    }

    /// <summary>
    /// 计入一次请求的用量到会话累计。只改内存，随下一次存会话头落盘。
    /// 一次调用即一次模型请求（响应用量），请求次数与 token 累计同源累加
    /// </summary>
    /// <param name="input">输入 token</param>
    /// <param name="output">输出 token</param>
    /// <param name="reasoning">思考 token</param>
    /// <param name="cached">命中前缀缓存的输入 token；与输入成对，缺了它累计命中率就失真</param>
    public void AccumulateUsage(long input, long output, long reasoning, long cached)
    {
        TotalInputTokens += input;
        TotalOutputTokens += output;
        TotalReasoningTokens += reasoning;
        TotalCachedInputTokens += cached;
        TotalRequests++;
    }

    /// <summary>
    /// 计入生图张数到会话累计。只改内存，随下一次存会话头落盘
    /// </summary>
    /// <param name="count">新存下的张数</param>
    public void AccumulateGeneratedImages(int count)
    {
        TotalGeneratedImages += count;
    }

    /// <summary>
    /// 立即全量保存(头文件 + 历史整写)。这是默认路径——历史、编辑等有价值数据
    /// 不能坐在任何延迟窗里等崩溃/强杀,只有低价值高频的偏好类字段才允许用 <see cref="SaveDebounced"/>。
    /// </summary>
    public void Save()
    {
        SessionManager.Instance.Save(this);
    }

    /// <summary>
    /// 只保存会话头(标题/参数/统计等),不动历史文件
    /// </summary>
    /// <param name="touchUpdatedAt">是否刷新 UpdatedAt 并通知列表重排(草稿落盘时传 false)</param>
    public void SaveMeta(bool touchUpdatedAt = true)
    {
        SessionManager.Instance.SaveMeta(this, touchUpdatedAt);
    }

    /// <summary>
    /// 草稿与盘上那份不同才静默落会话头（切走、弃用视图时调）。没动也写的话，
    /// 同一档案的另一个实例会为这次空写白忙一趟（监视、列表对帐），它正跑着这个会话时还会拦下记警告
    /// </summary>
    public void SaveDraft()
    {
        if (ComposerDraft == _savedDraft) return;
        SaveMeta(false);
    }

    /// <summary>会话头刚读入或刚写完：记下此刻的草稿就是盘上那份</summary>
    internal void MarkDraftSaved() => _savedDraft = ComposerDraft;

    /// <summary>
    /// 追加保存:把 History 中自 fromIndex 起的新消息追加进历史文件并刷新会话头。
    /// 轮次结束的常规落盘走这里,成本与会话长度无关。
    /// </summary>
    /// <param name="fromIndex">新消息在 History 中的起始下标</param>
    public void SaveAppended(int fromIndex)
    {
        SessionManager.Instance.Append(this, fromIndex);
        HistoryAppended?.Invoke(fromIndex);
    }


    /// <summary>
    /// 把临时会话提升为正式会话并落盘
    /// </summary>
    public void Persist()
    {
        if (!IsTransient) return;
        IsTransient = false;
        SessionManager.Instance.Add(this);
    }

    /// <summary>
    /// 清空历史。框架附加状态(todos/mode/审批)一并删除——它是围绕这段历史建立的，
    /// 留着会让下次挂接把旧任务清单读回来，出现「历史空了但清单还在」。
    /// </summary>
    public void Clear()
    {
        History.Clear();
        Save();
        SessionManager.Instance.DeleteAgentState(SessionId);
        // 群壳:成员与化身的投递游标指旧流水的下标,历史一清就失效。不归零的话
        // 新发言落在游标之前,BuildDelivery 恒空,整个群再也听不到新话(见 SessionManager.ResetGroupCursors)
        if (IsGroup) SessionManager.Instance.ResetGroupCursors(SessionId);
    }

    private string AuthorNameOf(ChatRole role)
    {
        if (role == ChatRole.User) return CharacterManager.Instance.UserCharacterName;
        if (role == ChatRole.System) return "System";
        return CharacterData.CharacterName;
    }

    /// 缺时间戳时回落到调用方给的会话级时间戳,<b>不能回落"现在"</b>——
    /// 那会让同一条旧消息每次读到不同的时间(旧存档里的消息确实可能没有时间戳)
    private static DateTime LocalTimeOf(ChatMessage? message, DateTimeOffset fallback)
    {
        return (message?.CreatedAt ?? fallback).LocalDateTime;
    }
}
