using Microsoft.Extensions.AI;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Core.AI.Chat.Group;
using UiharuMind.Core.AI.Chat.Group.Away;
using UiharuMind.Core.AI.Execution.Assembly;
using UiharuMind.Core.AI.Execution.Tools;
using UiharuMind.Core.AI.Execution.Tools.BackgroundTasks;

namespace UiharuMind.Core.Tests.Execution;

/// <summary>
/// chatsession.list 的三条不变量：脑会话不列条目、冷会话读索引占用快照且<b>不 Load 本体</b>、
/// 热会话读已驻留本体。用自建的 <see cref="SessionManager"/>（不碰全局单例）跑，
/// AppPaths 已由测试基建 <c>AppDataDirectoryInitializer</c> 指向临时目录，落盘安全
/// </summary>
[Collection("ChatSessionState")] //私有管理器 SaveIndex 会把共享索引并进来，见 ChatSessionStateCollection
public sealed class ChatSessionToolsTests : IDisposable
{
    private readonly SessionManager _manager = new();
    private readonly List<string> _created = [];

    public void Dispose()
    {
        foreach (string id in _created) _manager.Delete(id);
    }

    private ChatSession CreateSub(string parentId, string title, ESubAgentType type = ESubAgentType.General,
        long tokens = 0, int permissionModeIndex = 1)
    {
        ChatSession session = new()
        {
            Title = title,
            ParentSessionId = parentId,
            SubAgentType = type,
            PermissionModeIndex = permissionModeIndex,
            IsAgentForm = true,
            LastInputTokens = tokens,
        };
        _manager.Add(session);
        _created.Add(session.SessionId);
        return session;
    }

    [Fact]
    public void List_ExcludesBrainSessions()
    {
        ChatSession sub = CreateSub("parent", "评审草案");
        CreateSub("parent", "整理脑", ESubAgentType.Brain);

        string text = ChatSessionTools.ListSubSessions("parent", _manager);

        Assert.Contains(SubSessionIdAlias.Short(sub.SessionId), text);
        Assert.DoesNotContain("整理脑", text); // 脑不列条目，与右栏「只报数量」同口径
    }

    [Fact]
    public void List_WithOnlyBrain_ReturnsEmptyNotice()
    {
        CreateSub("parent", "整理脑", ESubAgentType.Brain);

        string text = ChatSessionTools.ListSubSessions("parent", _manager);

        Assert.Contains("还没有派出过子代理", text);
    }

    /// <summary>
    /// 「只读」标记看的是<b>会话自己的权限档</b>，不是档位（ADR 0112 修订：委派档工具集一样，
    /// 边界只由权限档回答）。主代理续用前要知道这位改不了东西，才好决定让不让他动手
    /// </summary>
    [Fact]
    public void List_MarksReadOnlyByPermissionMode_NotByTier()
    {
        ChatSession readOnlyExplorer = CreateSub("parent", "调研代码库", ESubAgentType.Explorer, permissionModeIndex: 0);
        ChatSession fullAutoReviewer = CreateSub("parent", "评审这次改动", ESubAgentType.Reviewer, permissionModeIndex: 2);

        string text = ChatSessionTools.ListSubSessions("parent", _manager);

        string readOnlyLine = text.Split('\n')
            .First(x => x.Contains(SubSessionIdAlias.Short(readOnlyExplorer.SessionId)));
        string fullAutoLine = text.Split('\n')
            .First(x => x.Contains(SubSessionIdAlias.Short(fullAutoReviewer.SessionId)));
        Assert.Contains("只读", readOnlyLine);
        Assert.DoesNotContain("只读", fullAutoLine);
    }

    [Fact]
    public void List_ColdSession_ReadsIndexSnapshot_WithoutLoading()
    {
        ChatSession sub = CreateSub("parent", "评审草案", tokens: 1234);

        // 第二个实例从同一档案重新初始化：本体从未加载过（GetLoaded 为 null），是冷会话
        SessionManager fresh = new();
        fresh.OnInitialize();

        string text = ChatSessionTools.ListSubSessions("parent", fresh);

        Assert.Contains(SubSessionIdAlias.Short(sub.SessionId), text);
        Assert.Contains("1.2k", text); // 占用来自索引快照（1234 → Format 简写）
        Assert.Null(fresh.GetLoaded(sub.SessionId)); // 调用之后仍是冷：list 没有 Load 本体
    }

    [Fact]
    public void List_WarmSession_ShowsOccupancyFromBody()
    {
        ChatSession sub = CreateSub("parent", "评审草案", tokens: 4321);

        // 本实例 Add 过即热：GetLoaded 非空，占用从本体读
        string text = ChatSessionTools.ListSubSessions("parent", _manager);

        Assert.Contains("4.3k", text);
    }

    /// <summary>列最近的群聊，不按发起会话过滤（群不记发起会话）；末尾提示发群写法</summary>
    [Fact]
    public void ListGroups_ListsRecentGroups_AndHintsSendMessage()
    {
        string parent = NewParent();
        ChatSession mine = CreateGroup("list-评审群");
        CreateGroup("list-别人的群");
        CreateGroup("list-用户手建的群");

        string text = ChatSessionTools.ListGroups(parent, _manager);

        Assert.Contains(mine.Title, text);
        Assert.Contains("list-别人的群", text);
        Assert.Contains("list-用户手建的群", text);
        Assert.Contains("SendMessage", text); //提示：往群里说话走到哪个工具
    }

    [Fact]
    public void ListGroups_WithNone_SaysHowToCreateOne()
    {
        // 不往管理器里 Add 任何东西：一写索引就会把共享盘上的别的群并进来，"空"就测不了了
        string text = ChatSessionTools.ListGroups("fake-parent", _manager);

        Assert.Contains("当前没有群聊", text);
        Assert.Contains("chatsession.create-group", text);
    }

    /// <summary>列表里不出现「群壳」这种叫法：群名 + 短号，短号照旧要给（撞名时靠它挑）</summary>
    [Fact]
    public void ListGroups_ShowsNameAndShortId_WithoutTheShellJargon()
    {
        string parent = NewParent();
        ChatSession group = CreateGroup("list-干净群");

        string text = ChatSessionTools.ListGroups(parent, _manager);

        Assert.Contains("《list-干净群》", text);
        Assert.Contains(SubSessionIdAlias.Short(group.SessionId), text);
        Assert.DoesNotContain("群壳", text);
    }

    /// <summary>正在跑的群要把流水写进标准的 <c>群流水.md</c> 并把路径交回来——跑着的时候「谁说到哪了」只能从流水看</summary>
    [Fact]
    public void ListGroups_RunningGroup_WritesLogAndReturnsPath()
    {
        string parent = NewParent();
        ChatSession group = CreateGroup("list-跑着的群");
        group.History.Add(new ChatMessage(ChatRole.User, "开工吧"));

        using (_manager.Running.BeginRun(group.SessionId))
        {
            string text = ChatSessionTools.ListGroups(parent, _manager);

            string path = GroupLogFile.PathOf(group);
            Assert.True(File.Exists(path));
            Assert.Contains("开工吧", File.ReadAllText(path));
            Assert.Contains(path, text);
        }

        // 空闲的群不为它重写流水：查询不该在群里留新痕迹
        string again = GroupLogFile.PathOf(group);
        File.Delete(again);
        Assert.DoesNotContain(again, ChatSessionTools.ListGroups(parent, _manager));
        Assert.False(File.Exists(again));
    }

    /// <summary>
    /// 空闲的群<b>不</b>给流水路径：那份文件停在最后一次写入那一刻（可能只是某一波的中间），
    /// 模型拿它当「刚才说了什么」读会少掉后半截。要定稿走等待任务报告那条路（波末重写）
    /// </summary>
    [Fact]
    public void ListGroups_IdleGroup_DoesNotHandOutAStaleLogPath()
    {
        string parent = NewParent();
        ChatSession group = CreateGroup("list-闲着但有旧流水的群");
        group.History.Add(new ChatMessage(ChatRole.User, "上一波说过的话"));
        string path = GroupLogFile.PathOf(group);
        Assert.True(GroupLogFile.Initialize(group, group.History) > 0);

        string text = ChatSessionTools.ListGroups(parent, _manager);

        Assert.DoesNotContain(path, text);
    }

    /// <summary>显式 dump：空闲的群也按当前历史重写整份流水并给路径——与 list-groups「空闲不落痕」对照，这是主动要的</summary>
    [Fact]
    public void Dump_IdleGroup_WritesFullLogAndReturnsPath()
    {
        string parent = NewParent();
        ChatSession group = CreateGroup("dump-闲着的群");
        group.History.Add(new ChatMessage(ChatRole.User, "上一波说过的话"));

        string text = ChatSessionTools.Dump(parent, group.Title, manager: _manager);

        string path = GroupLogFile.PathOf(group);
        Assert.Contains(path, text);
        Assert.True(File.Exists(path));
        string body = File.ReadAllText(path);
        Assert.Contains("dump-闲着的群", body);
        Assert.Contains("上一波说过的话", body);
    }

    /// <summary>dump 子代理：默认只导正文——思考/工具都是过程内容，别让流水像夹着日志</summary>
    [Fact]
    public void Dump_SubSession_WritesSessionMarkdown()
    {
        string parent = NewParent();
        ChatSession sub = CreateSub(parent, "dump-评审草案");
        sub.History.Add(new ChatMessage(ChatRole.User, "请评审代码"));
        sub.History.Add(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("我先想想怎么查。"),
            new TextContent("我先看看结构。"),
            new FunctionCallContent("call-1", "file.glob", new Dictionary<string, object?> { ["pattern"] = "**/*.cs" }),
        ]));

        string text = ChatSessionTools.Dump(parent, SubSessionIdAlias.Short(sub.SessionId), manager: _manager);

        string path = Path.Combine(AgentBuildProfile.DraftRoomOf(sub),
            SessionLogText.FileNameOf(SubSessionIdAlias.Short(sub.SessionId)));
        Assert.Contains(path, text);
        Assert.True(File.Exists(path));
        string body = File.ReadAllText(path);
        Assert.Contains("dump-评审草案", body);
        Assert.Contains("请评审代码", body);
        Assert.Contains("我先看看结构。", body);
        Assert.DoesNotContain("思考：", body); //默认不收思考
        Assert.DoesNotContain("file.glob", body); //默认不收工具
        Assert.DoesNotContain("注意：本次连思考/工具内容", body); //默认也不给占用提示
    }

    /// <summary>reasoning=true：正文 + 思考，但不收工具——想看推理过程又不想被工具日志淹掉</summary>
    [Fact]
    public void Dump_SubSession_ReasoningOnly_IncludesThinking()
    {
        string parent = NewParent();
        ChatSession sub = CreateSub(parent, "dump-只开思考");
        sub.History.Add(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("我先想想怎么查。"),
            new TextContent("我先看看结构。"),
            new FunctionCallContent("call-1", "file.glob", new Dictionary<string, object?> { ["pattern"] = "**/*.cs" }),
        ]));

        string text = ChatSessionTools.Dump(parent, SubSessionIdAlias.Short(sub.SessionId), withReasoning: true, manager: _manager);

        string path = Path.Combine(AgentBuildProfile.DraftRoomOf(sub),
            SessionLogText.FileNameOf(SubSessionIdAlias.Short(sub.SessionId)));
        string body = File.ReadAllText(path);
        Assert.Contains("思考：我先想想怎么查。", body);
        Assert.DoesNotContain("file.glob", body);
        Assert.Contains("注意：本次连思考/工具内容", text); //导出过程内容就给占用提示
    }

    /// <summary>tools=true：正文 + 思考 + 工具调用原样参数与结果，并提醒先按大纲模式看</summary>
    [Fact]
    public void Dump_SubSession_WithTools_IncludesToolCallsAndHint()
    {
        string parent = NewParent();
        ChatSession sub = CreateSub(parent, "dump-全量");
        sub.History.Add(new ChatMessage(ChatRole.User, "请评审代码"));
        sub.History.Add(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("我先想想怎么查。"),
            new TextContent("我先看看结构。"),
            new FunctionCallContent("call-1", "file.glob", new Dictionary<string, object?> { ["pattern"] = "**/*.cs" }),
        ]));

        string text = ChatSessionTools.Dump(parent, SubSessionIdAlias.Short(sub.SessionId), withReasoning: true,
            withTools: true, manager: _manager);

        string path = Path.Combine(AgentBuildProfile.DraftRoomOf(sub),
            SessionLogText.FileNameOf(SubSessionIdAlias.Short(sub.SessionId)));
        string body = File.ReadAllText(path);
        Assert.Contains("思考：我先想想怎么查。", body);
        Assert.Contains("file.glob", body);
        Assert.Contains("\"pattern\"", body); //工具参数原样导出
        Assert.Contains("注意：本次连思考/工具内容", text);
    }

    /// <summary>查无此群/子代理时报错，并指路去哪看有哪些</summary>
    [Fact]
    public void Dump_Unknown_ReturnsError()
    {
        string text = ChatSessionTools.Dump("fake-parent", "不存在的群", manager: _manager);

        Assert.Contains("没有『不存在的群』", text);
        Assert.Contains("list-groups", text);
    }

    /// <summary>list-tasks 列本会话名下在跑的后台任务（含 SendMessage 自动起的等待任务）</summary>
    [Fact]
    public async Task ListTasks_ListsRunningTasks()
    {
        string owner = "list-tasks-owner";
        NoopSink sink = new();
        InlineBackgroundTask inline = BackgroundTaskRegistry.StartInline(owner, "等《评审群》这一波跑完",
            TimeSpan.FromMinutes(1), async ct => { await Task.Delay(TimeSpan.FromMinutes(5), ct); return string.Empty; }, sink);

        try
        {
            string text = ChatSessionTools.ListTasks(owner);

            Assert.Contains("等《评审群》这一波跑完", text);
            Assert.Contains(inline.Id, text);
            Assert.DoesNotContain(".log", text); //inline 任务没有日志路径
        }
        finally
        {
            BackgroundTaskRegistry.StopAllOf(owner);
        }
    }

    /// <summary>名下没有任务时如实说没有；列的是别的会话的任务不串</summary>
    [Fact]
    public void ListTasks_WithNone_SaysSo()
    {
        string text = ChatSessionTools.ListTasks("list-tasks-never");

        Assert.Contains("没有在跑的后台任务", text);
    }

    /// <summary>usage 不传 id：看自己，占用取自己本体的 LastInputTokens（热会话，精确）</summary>
    [Fact]
    public void Usage_NoId_ShowsOwnOccupancyFromBody()
    {
        string self = NewParent();
        _manager.GetLoaded(self)!.LastInputTokens = 4321;

        string text = ChatSessionTools.Usage(self, manager: _manager);

        Assert.Contains("本会话", text);
        Assert.Contains("4.3k", text); //4321 → Format 简写，来自本体而非索引快照
    }

    /// <summary>usage 没跑过时如实说没有用量，不把 0 报成「占用 0」</summary>
    [Fact]
    public void Usage_NoId_NeverRun_SaysNoRecord()
    {
        string self = NewParent();

        string text = ChatSessionTools.Usage(self, manager: _manager);

        Assert.Contains("还没跑过", text);
    }

    /// <summary>usage 传子代理短号：冷会话读索引快照、不加载本体（与 list 同一口径）</summary>
    [Fact]
    public void Usage_BySubId_ReadsIndexSnapshot_WithoutLoading()
    {
        string parent = NewParent();
        ChatSession sub = CreateSub(parent, "usage-评审草案", tokens: 1234);

        SessionManager fresh = new();
        fresh.OnInitialize();

        string text = ChatSessionTools.Usage(parent, SubSessionIdAlias.Short(sub.SessionId), fresh);

        Assert.Contains("评审草案", text);
        Assert.Contains("1.2k", text);
        Assert.Null(fresh.GetLoaded(sub.SessionId)); //查询之后仍是冷的
    }

    /// <summary>usage 传群名/短号：看群的占用快照</summary>
    [Fact]
    public void Usage_ByGroup_ShowsGroupOccupancy()
    {
        string parent = NewParent();
        ChatSession group = CreateGroup("usage-群");
        group.LastInputTokens = 8192;
        _manager.SaveMeta(group, touchUpdatedAt: false);

        string text = ChatSessionTools.Usage(parent, group.Title, _manager);

        Assert.Contains("usage-群", text);
        Assert.Contains("8.2k", text);
    }

    /// <summary>usage 传完整标识：精确命中对方</summary>
    [Fact]
    public void Usage_ByFullId_MatchesExactly()
    {
        string parent = NewParent();
        ChatSession sub = CreateSub(parent, "usage-完整标识", tokens: 2048);

        string text = ChatSessionTools.Usage(parent, sub.SessionId, _manager);

        Assert.Contains("usage-完整标识", text);
        Assert.Contains("2k", text);
    }

    /// <summary>usage 短号同时撞群和子代理：报歧义，不改猜一个</summary>
    [Fact]
    public void Usage_AmbiguousShortId_ReportsBoth()
    {
        string parent = NewParent();
        ChatSession group = new() { SessionId = "abcdef01000000000000000000000001", Title = "usage-撞号群", IsGroup = true };
        _manager.Add(group);
        _created.Add(group.SessionId);
        ChatSession sub = CreateSub(parent, "usage-撞号子代理");
        sub.SessionId = "abcdef02000000000000000000000002";
        // SessionId 改了要重新登记到管理器索引（Add 时用的是旧 id）
        _manager.SaveMeta(sub, touchUpdatedAt: false);

        string text = ChatSessionTools.Usage(parent, "abcdef0", _manager);

        Assert.Contains("匹配了", text);
        Assert.Contains("个群", text);
    }

    /// <summary>usage 查无此会话：报错并指路</summary>
    [Fact]
    public void Usage_Unknown_ReturnsError()
    {
        string parent = NewParent();

        string text = ChatSessionTools.Usage(parent, "不存在的会话", _manager);

        Assert.Contains("没有『不存在的会话』", text);
    }

    /// <summary>compact 回执：只压自己，回执写明排到本轮结束后</summary>
    [Fact]
    public void Compact_ReportsDeferredOnSelf()
    {
        string self = NewParent();

        string text = ChatSessionTools.Compact(self, manager: _manager);

        Assert.Contains("已预约", text);
        Assert.Contains("本轮结束后", text);
    }

    /// <summary>压缩预约带轮次身份：只有登记的那一轮能取走，另一轮重叠时不会误取</summary>
    [Fact]
    public void CompactionRequest_OnlyOwnerTurnCanConsume()
    {
        string self = NewParent();
        ChatSession body = _manager.GetLoaded(self)!;

        body.RequestCompaction(turnId: 7, note: "重点保留决定");

        Assert.False(body.TryTakeCompactionRequest(8, out _)); //另一轮的 id 取不到
        Assert.True(body.TryTakeCompactionRequest(7, out string? note)); //本轮取到
        Assert.Equal("重点保留决定", note);
        Assert.False(body.TryTakeCompactionRequest(7, out _)); //一次消费
    }

    /// <summary>同一轮重复预约且这次没带指示：保留上次的 note，不清空</summary>
    [Fact]
    public void CompactionRequest_SecondCallWithoutNote_KeepsFirstNote()
    {
        string self = NewParent();
        ChatSession body = _manager.GetLoaded(self)!;

        body.RequestCompaction(7, "守住上次的决定");
        body.RequestCompaction(7, null);

        Assert.True(body.TryTakeCompactionRequest(7, out string? note));
        Assert.Equal("守住上次的决定", note);
    }

    /// <summary>轮外（turnId=0）不登记预约，不会留下没人消费的幽灵预约</summary>
    [Fact]
    public void CompactionRequest_OutsideTurn_NotRegistered()
    {
        string self = NewParent();
        ChatSession body = _manager.GetLoaded(self)!;

        body.RequestCompaction(0, "轮外");

        Assert.False(body.TryTakeCompactionRequest(0, out _));
    }

    /// <summary>compact 对不在索引里的会话报错，不会凭空造一个预约</summary>
    [Fact]
    public void Compact_UnknownSession_ReturnsError()
    {
        string text = ChatSessionTools.Compact("never-loaded-session", manager: _manager);

        Assert.Contains("Error", text);
    }

    private sealed class NoopSink : IBackgroundTaskReportSink
    {
        public Task DeliverAsync(BackgroundTaskOutcome outcome) => Task.CompletedTask;

        public void DeliverOnShutdown(BackgroundTaskOutcome outcome)
        {
        }
    }

    private string NewParent()
    {
        ChatSession session = new() { Title = "主会话" };
        _manager.Add(session);
        _created.Add(session.SessionId);
        return session.SessionId;
    }

    private ChatSession CreateGroup(string title)
    {
        ChatSession group = new()
        {
            Title = title,
            Description = title,
            IsGroup = true,
            IsAgentGroup = true,
        };
        _manager.Add(group);
        // 私有管理器的 SaveIndex 会把共享盘上的群并进自己的索引；把时间戳提到未来，
        // 保证「最近五个」的断言不被并行建群的别的测试挤掉。Add 里的 SaveMeta 已把它覆盖成 now，
        // 这里改回未来再存一次（不刷新时间，只让未来值进索引）
        group.UpdatedAt = DateTimeOffset.Now.AddHours(1);
        _manager.SaveMeta(group, touchUpdatedAt: false);
        _created.Add(group.SessionId);
        return group;
    }
}